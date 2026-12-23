using System.Net.Http.Headers;
using Microsoft.Extensions.Logging;
using NexusMods.Abstractions.NexusWebApi;
using NexusMods.Abstractions.NexusWebApi.DTOs.OAuth;
using NexusMods.Abstractions.NexusWebApi.Types;

namespace NexusMods.Networking.NexusWebApi.Auth;

/// <summary>
/// Afterburn: a request couldn't be signed because Nexus Mods couldn't refresh the sign-in right now (no connection,
/// rate limit, server problem). The sign-in is kept; try again later.
/// </summary>
public sealed class NexusSignInTemporarilyUnavailableException(string reason)
    : Exception($"Nexus Mods couldn't refresh your sign-in right now ({reason}). Try again in a few minutes.");

/// <summary>
/// OAuth2 based authentication
/// </summary>
public class OAuth2MessageFactory : BaseHttpMessageFactory, IAuthenticatingMessageFactory, IDisposable
{
    private readonly ILogger<OAuth2MessageFactory> _logger;
    private readonly OAuth _auth;
    private readonly OAuthTokenStore _tokens;
    private readonly TimeProvider _time;

    // Afterburn: only one refresh at a time. Requests that find the token expired wait for the refresh in progress
    // and then use its result, instead of each spending the same refresh token.
    private readonly SemaphoreSlim _refreshLock = new(initialCount: 1, maxCount: 1);

    /// <summary>
    /// Constructor.
    /// </summary>
    public OAuth2MessageFactory(
        OAuth auth,
        OAuthTokenStore tokens,
        TimeProvider time,
        ILogger<OAuth2MessageFactory> logger)
    {
        _auth = auth;
        _tokens = tokens;
        _time = time;
        _logger = logger;
    }

    /// <inheritdoc/>
    public override AuthenticationHeaderValue? GetAuthenticationHeaderValue()
    {
        var session = _tokens.Current;
        if (session is null || session.HasExpired(_time)) return null;
        return new AuthenticationHeaderValue("Bearer", session.AccessToken);
    }

    /// <summary>
    /// Afterburn: the current access token, refreshed first if it has expired. Null when signed out, or when Nexus
    /// Mods said the sign-in is no longer valid (the user is then signed out).
    /// Throws <see cref="NexusSignInTemporarilyUnavailableException"/> when a refresh failed for a temporary reason.
    /// </summary>
    internal async ValueTask<string?> GetOrRefreshToken(CancellationToken cancellationToken)
    {
        var session = _tokens.Current;
        if (session is null) return null;
        if (!session.HasExpired(_time)) return session.AccessToken;

        await _refreshLock.WaitAsync(cancellationToken);
        try
        {
            // Someone else may have refreshed (or signed out, or signed in again) while we waited.
            session = _tokens.Current;
            if (session is null) return null;
            if (!session.HasExpired(_time)) return session.AccessToken;

            _logger.LogDebug("Refreshing the expired Nexus Mods sign-in");
            var result = await _auth.RefreshToken(session.RefreshToken, cancellationToken);
            switch (result.Outcome)
            {
                case OAuthOutcome.Success:
                {
                    var refreshed = OAuthSession.FromReply(result.Reply!, session.SessionId, session.ClientId, _time, session.RefreshToken);
                    if (refreshed is null)
                    {
                        _logger.LogWarning("Nexus Mods answered the refresh without a usable token; trying again later");
                        throw new NexusSignInTemporarilyUnavailableException("invalid_response");
                    }

                    // Only if it is still the same sign-in: a sign-out or new sign-in meanwhile wins.
                    if (_tokens.TryReplace(session.SessionId, refreshed)) return refreshed.AccessToken;

                    // Afterburn: the new tokens belong to a sign-in that has ended; end them at Nexus Mods too.
                    _ = RevokeDiscardedAsync(refreshed);
                    return _tokens.Current?.AccessToken;
                }
                case OAuthOutcome.Rejected:
                    _logger.LogWarning("Nexus Mods no longer accepts this sign-in ({Error}); signed out", result.ErrorCode);
                    _tokens.Clear(onlySessionId: session.SessionId);
                    return null;
                default:
                    _logger.LogWarning("Couldn't refresh the Nexus Mods sign-in right now ({Error}); it is kept and tried again later", result.ErrorCode);
                    throw new NexusSignInTemporarilyUnavailableException(result.ErrorCode ?? "unknown");
            }
        }
        finally
        {
            _refreshLock.Release();
        }
    }

    private async Task RevokeDiscardedAsync(OAuthSession discarded)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await _auth.RevokeAsync(discarded.RefreshToken, "refresh_token", timeout.Token);
            await _auth.RevokeAsync(discarded.AccessToken, "access_token", timeout.Token);
        }
        catch (Exception e)
        {
            _logger.LogDebug("Couldn't revoke tokens from a refresh that finished after sign-out ({Reason})", e.GetType().Name);
        }
    }

    /// <inheritdoc/>
    public override async ValueTask<HttpRequestMessage> Create(HttpMethod method, Uri uri)
    {
        var token = await GetOrRefreshToken(CancellationToken.None);
        if (token is null) throw new UnauthorizedAccessException("Not signed in to Nexus Mods");

        var requestMessage = await base.Create(method, uri);
        requestMessage.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return requestMessage;
    }

    /// <inheritdoc/>
    public override async ValueTask AuthenticateAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        request.Headers.Authorization = null;
        var token = await GetOrRefreshToken(cancellationToken);
        if (token is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
    }

    /// <inheritdoc/>
    public override async ValueTask<bool> IsAuthenticated()
    {
        try
        {
            var token = await GetOrRefreshToken(CancellationToken.None);
            return token is not null;
        }
        catch (NexusSignInTemporarilyUnavailableException)
        {
            // Still signed in; Nexus Mods just couldn't be reached.
            return _tokens.Current is not null;
        }
    }

    /// <inheritdoc/>
    public async ValueTask<UserInfo?> Verify(INexusApiClient nexusApiNexusApiClient, CancellationToken cancel)
    {
        OAuthUserInfo oAuthUserInfo;
        try
        {
            var res = await nexusApiNexusApiClient.GetOAuthUserInfo(cancellationToken: cancel);
            oAuthUserInfo = res.Data;
        }
        catch (Exception e) when (IsTemporary(e))
        {
            // Afterburn: Nexus Mods is busy or unreachable. Still signed in; the caller tries again later.
            throw;
        }
        catch (Exception e)
        {
            _logger.LogError("Nexus Mods didn't return the account details ({Reason})", e.GetType().Name);
            return null;
        }

        return new UserInfo
        {
            UserId = UserId.From(ulong.Parse(oAuthUserInfo.Sub)),
            Name = oAuthUserInfo.Name,
            UserRole =  oAuthUserInfo.MembershipRoles.Contains(MembershipRole.Premium) ? UserRole.Premium : oAuthUserInfo.MembershipRoles.Contains(MembershipRole.Supporter) ? UserRole.Supporter : UserRole.Free,
            AvatarUrl = oAuthUserInfo.Avatar,
        };
    }

    // No connection, a timeout, a rate limit or a server problem.
    private static bool IsTemporary(Exception e) => e switch
    {
        NexusSignInTemporarilyUnavailableException => true,
        TaskCanceledException => true,
        HttpRequestException { StatusCode: null } => true,
        HttpRequestException { StatusCode: { } status } => (int)status == 429 || (int)status >= 500,
        _ => false,
    };

    /// <inheritdoc />
    public void Dispose() => _refreshLock.Dispose();
}
