using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using DynamicData.Kernel;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Logging;
using NexusMods.Abstractions.NexusWebApi.DTOs.OAuth;
using NexusMods.Abstractions.NexusWebApi.Types;
using NexusMods.Sdk;
using NexusMods.Sdk.Jobs;
using R3;

namespace NexusMods.Networking.NexusWebApi.Auth;

/// <summary>
/// Afterburn: what happened when asking Nexus Mods for tokens.
/// </summary>
public enum OAuthOutcome
{
    /// <summary>Tokens were issued.</summary>
    Success,

    /// <summary>
    /// Nexus Mods said the grant is no longer valid (revoked, expired, issued to another client): sign in again.
    /// </summary>
    Rejected,

    /// <summary>Nexus Mods couldn't be reached or is having problems; try again later. The sign-in is kept.</summary>
    TemporaryFailure,
}

/// <summary>
/// Afterburn: the result of a token request. <see cref="ErrorCode"/> is the OAuth error code only (never a token).
/// </summary>
public sealed record OAuthTokenResult(OAuthOutcome Outcome, JwtTokenReply? Reply, string? ErrorCode)
{
    internal static OAuthTokenResult Ok(JwtTokenReply reply) => new(OAuthOutcome.Success, reply, null);
    internal static OAuthTokenResult Rejected(string? code) => new(OAuthOutcome.Rejected, null, code);
    internal static OAuthTokenResult Temporary(string? code) => new(OAuthOutcome.TemporaryFailure, null, code);
}

/// <summary>
/// helper class to deal with OAuth2 authentication messages
/// </summary>
public class OAuth
{
    // NOTE(erri120): The backend has a list of valid redirect URLs and client IDs.
    // We can't change these on our own.
    internal const string OAuthRedirectUrl = NexusMods.Sdk.AfterburnBrand.NexusOAuthRedirectUri;

    private readonly IJobMonitor _jobMonitor;
    private readonly ILogger<OAuth> _logger;
    private readonly HttpClient _http;
    private readonly IOSInterop _os;
    private readonly IIDGenerator _idGenerator;
    private readonly OAuthClientOptions _client;
    private readonly BehaviorSubject<NXMOAuthUrl?> _nxmUrlMessages = new(initialValue: null);

    /// <summary>
    /// constructor
    /// </summary>
    public OAuth(
        IJobMonitor jobMonitor,
        ILogger<OAuth> logger,
        HttpClient http,
        IIDGenerator idGenerator,
        IOSInterop os,
        OAuthClientOptions? client = null)
    {
        _jobMonitor = jobMonitor;
        _logger = logger;
        _http = http;
        _os = os;
        _idGenerator = idGenerator;
        _client = client ?? OAuthClientOptions.Afterburn;
    }

    /// <summary>The client Afterburn signs in as.</summary>
    public OAuthClientOptions Client => _client;

    /// <summary>
    /// Make an authorization request: opens the browser and waits (up to 3 minutes) for Nexus Mods to send the
    /// user back. Cancelling <paramref name="cancellationToken"/> cancels the login job too. Returns null if the login
    /// was cancelled, timed out or failed.
    /// </summary>
    public async Task<JwtTokenReply?> AuthorizeRequest(CancellationToken cancellationToken)
    {
        if (!_client.IsConfigured)
        {
            _logger.LogWarning("Signing in with Nexus Mods isn't available in this build: Afterburn has no OAuth client ID yet");
            return null;
        }

        cancellationToken.ThrowIfCancellationRequested();

        // Afterburn: Nexus Mods sends the user back with an nxm:// link, so Afterburn must open those links for the
        // sign-in to finish. The user asked to sign in here, so take them now (another mod manager may have them).
        try
        {
            await _os.RegisterUriSchemeHandler("nxm", cancellationToken: cancellationToken);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            _logger.LogWarning(e, "Couldn't make Afterburn open nxm:// links; signing in may not finish");
        }

        var job = OAuthJob.Create(
            jobMonitor: _jobMonitor,
            idGenerator: _idGenerator,
            os: _os,
            httpClient: _http,
            client: _client,
            nxmUrlMessages: _nxmUrlMessages.WhereNotNull()
        );

        // Afterburn: cancelling the caller (the overlay's Cancel button, signing out, a newer login) cancels the job.
        await using var registration = cancellationToken.Register(static state =>
        {
            var (monitor, task) = ((IJobMonitor, IJobTask))state!;
            monitor.Cancel(task);
        }, (_jobMonitor, (IJobTask)job));

        var res = await job;
        cancellationToken.ThrowIfCancellationRequested();
        return res.ValueOrDefault();
    }

    /// <summary>
    /// Add a new url as a response to an OAuth request
    /// </summary>
    public void AddUrl(NXMOAuthUrl url)
    {
        // A callback is only accepted by the login whose random state it carries; an old one can't complete a new login.
        _nxmUrlMessages.OnNext(url);
    }

    /// <summary>
    /// request a new access token
    /// </summary>
    /// <param name="refreshToken">the refresh token</param>
    /// <param name="cancel"></param>
    public Task<OAuthTokenResult> RefreshToken(string refreshToken, CancellationToken cancel)
    {
        var request = new Dictionary<string, string>
        {
            { "grant_type", "refresh_token" },
            { "client_id", _client.ClientId },
            { "refresh_token", refreshToken },
        };

        return RequestTokens(_http, request, cancel);
    }

    /// <summary>
    /// Afterburn: tells Nexus Mods to end this sign-in (RFC 7009). Returns false if Nexus Mods couldn't be reached
    /// or refused; the sign-in is removed from this PC either way.
    /// </summary>
    public async Task<bool> RevokeAsync(string token, string tokenTypeHint, CancellationToken cancel)
    {
        if (!_client.IsConfigured) return false;
        try
        {
            using var content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                { "token", token },
                { "token_type_hint", tokenTypeHint },
                { "client_id", _client.ClientId },
            });
            using var response = await _http.PostAsync($"{ClientConfig.OAuthUrl}/revoke", content, cancel);
            if (response.IsSuccessStatusCode) return true;
            _logger.LogWarning("Nexus Mods didn't confirm the sign-out (error {Status})", (int)response.StatusCode);
            return false;
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or OperationCanceledException)
        {
            _logger.LogWarning("Couldn't reach Nexus Mods to end the sign-in ({Reason})", e.GetType().Name);
            return false;
        }
    }

    internal static Task<OAuthTokenResult> AuthorizeToken(
        string verifier,
        string code,
        HttpClient httpClient,
        OAuthClientOptions client,
        CancellationToken cancel)
    {
        var request = new Dictionary<string, string> {
            { "grant_type", "authorization_code" },
            { "client_id", client.ClientId },
            { "redirect_uri", OAuthRedirectUrl },
            { "code", code },
            { "code_verifier", verifier },
        };

        return RequestTokens(httpClient, request, cancel);
    }

    private sealed class OAuthErrorReply
    {
        [JsonPropertyName("error")] public string? Error { get; set; }
    }

    /// <summary>
    /// Afterburn: posts to the token endpoint and sorts the answer into success, "sign in again" (an OAuth error
    /// such as invalid_grant) and "try again later" (no connection, rate limit, server error, unreadable answer).
    /// </summary>
    internal static async Task<OAuthTokenResult> RequestTokens(HttpClient httpClient, Dictionary<string, string> form, CancellationToken cancel)
    {
        HttpResponseMessage response;
        try
        {
            using var content = new FormUrlEncodedContent(form);
            response = await httpClient.PostAsync($"{ClientConfig.OAuthUrl}/token", content, cancel);
        }
        catch (HttpRequestException)
        {
            return OAuthTokenResult.Temporary("network_error");
        }
        catch (TaskCanceledException) when (!cancel.IsCancellationRequested)
        {
            return OAuthTokenResult.Temporary("timeout");
        }

        using (response)
        {
            string body;
            try
            {
                body = await response.Content.ReadAsStringAsync(cancel);
            }
            catch (HttpRequestException)
            {
                return OAuthTokenResult.Temporary("network_error");
            }

            if (response.IsSuccessStatusCode)
            {
                JwtTokenReply? reply;
                try
                {
                    reply = JsonSerializer.Deserialize<JwtTokenReply>(body);
                }
                catch (JsonException)
                {
                    return OAuthTokenResult.Temporary("invalid_response");
                }

                return reply is { AccessToken.Length: > 0 }
                    ? OAuthTokenResult.Ok(reply)
                    : OAuthTokenResult.Temporary("invalid_response");
            }

            var status = (int)response.StatusCode;
            if (response.StatusCode == HttpStatusCode.TooManyRequests || status >= 500)
                return OAuthTokenResult.Temporary($"http_{status}");

            string? error = null;
            try
            {
                error = JsonSerializer.Deserialize<OAuthErrorReply>(body)?.Error;
            }
            catch (JsonException)
            {
                // Not an OAuth error answer.
            }

            // RFC 6749 §5.2: these mean the grant or the client is no longer accepted.
            if (error is "invalid_grant" or "invalid_client" or "unauthorized_client" or "invalid_scope" or "unsupported_grant_type")
                return OAuthTokenResult.Rejected(error);

            // 400/401 without a readable OAuth error: treat as rejected only for 401.
            return response.StatusCode == HttpStatusCode.Unauthorized
                ? OAuthTokenResult.Rejected(error ?? "unauthorized")
                : OAuthTokenResult.Temporary(error ?? $"http_{status}");
        }
    }

    internal static Uri GenerateAuthorizeUrl(string challenge, string state, OAuthClientOptions client)
    {
        var request = new Dictionary<string, string?>
        {
            { "response_type", "code" },
            { "scope", "openid profile email" },
            { "code_challenge_method", "S256" },
            { "client_id", client.ClientId },
            { "redirect_uri",  OAuthRedirectUrl },
            { "code_challenge", challenge },
            { "state", state },
        };

        return new Uri(QueryHelpers.AddQueryString($"{ClientConfig.OAuthUrl}/authorize", request));
    }
}
