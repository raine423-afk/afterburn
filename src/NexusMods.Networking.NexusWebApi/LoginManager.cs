using System.Diagnostics;
using DynamicData.Aggregation;
using JetBrains.Annotations;
using Microsoft.Extensions.Logging;
using NexusMods.Abstractions.NexusWebApi;
using NexusMods.Abstractions.NexusWebApi.DTOs.OAuth;
using NexusMods.Abstractions.NexusWebApi.Types;
using NexusMods.MnemonicDB.Abstractions;
using NexusMods.MnemonicDB.Abstractions.Query;
using NexusMods.MnemonicDB.Abstractions.TxFunctions;
using NexusMods.Networking.NexusWebApi.Auth;
using NexusMods.Sdk;
using NexusMods.Sdk.Threading;
using R3;

namespace NexusMods.Networking.NexusWebApi;
using UserInDb = NexusMods.Abstractions.NexusModsLibrary.Models.User;

/// <summary>
/// Component for handling login and logout from the Nexus Mods
/// </summary>
[PublicAPI]
public sealed class LoginManager : IDisposable, ILoginManager
{
    private readonly ILogger<LoginManager> _logger;
    private readonly OAuth _oauth;
    private readonly NexusApiClient _nexusApiClient;
    private readonly IAuthenticatingMessageFactory _msgFactory;

    private readonly BehaviorSubject<UserInfo?> _userInfo = new(initialValue: null);

    /// <inheritdoc/>
    public Observable<UserInfo?> UserInfoObservable => _userInfo;

    /// <inheritdoc/>
    public UserInfo? UserInfo => _cachedUserInfo.Get();

    private readonly IDisposable _sessionSubscription;
    private readonly OAuthTokenStore _tokens;
    private readonly TimeProvider _time;

    // Timing Constants

    /// <summary>
    /// Afterburn: how long account details (name, premium status) are reused before they are fetched again, and only
    /// when something asks for them. There is no timer and no refresh on window focus: account details are fetched
    /// when you sign in, when Afterburn starts, and at most twice a day after that.
    /// </summary>
    private const int CacheExpiryHours = 12;

    /// <summary>How long signing out waits for Nexus Mods to confirm it.</summary>
    private static readonly TimeSpan RevokeTimeout = TimeSpan.FromSeconds(15);

    // Afterburn: the login attempt in progress. A newer attempt, Cancel or signing out cancels it, and a cancelled,
    // expired or replaced attempt can never store a sign-in.
    private readonly object _attemptGate = new();
    private CancellationTokenSource? _attempt;

    /// <summary>
    /// Constructor.
    /// </summary>
    public LoginManager(
        IConnection conn,
        NexusApiClient nexusApiClient,
        IAuthenticatingMessageFactory msgFactory,
        OAuth oauth,
        OAuthTokenStore tokens,
        TimeProvider time,
        ILogger<LoginManager> logger)
    {
        _oauth = oauth;
        _conn = conn;
        _msgFactory = msgFactory;
        _nexusApiClient = nexusApiClient;
        _tokens = tokens;
        _time = time;
        _logger = logger;

        if (_msgFactory is ApiKeyMessageFactory)
        {
            // Afterburn: a personal API key has no OAuth session to watch, so verify it once at startup.
            _sessionSubscription = Disposable.Empty;
            _ = Task.Run(VerifyApiKeyUntilItWorks);
        }
        else
        {
            // Afterburn: account details follow the OAuth session. A token refresh keeps the same session, so it
            // doesn't fetch the account again; a new sign-in or a sign-out does.
            _sessionSubscription = _tokens.Changes
                .Select(session => session?.SessionId)
                .DistinctUntilChanged()
                .SubscribeAwait(async (sessionId, cancellationToken) =>
                {
                    Interlocked.Increment(ref _generation);
                    _cachedUserInfo.Evict();
                    if (sessionId is null)
                    {
                        _userInfo.OnNext(value: null);
                        return;
                    }

                    // If Nexus Mods is busy or unreachable, keep trying with growing pauses (30 s up to 10 min)
                    // instead of showing "signed out"; stop when it answers or the sign-in changes.
                    var pause = TimeSpan.FromSeconds(30);
                    for (var attempt = 1; !cancellationToken.IsCancellationRequested; attempt++)
                    {
                        try
                        {
                            var userInfo = await Verify(cancellationToken);
                            // Signed out (or in again) while that was running: don't show the old account.
                            if (_tokens.Current?.SessionId != sessionId) return;
                            _userInfo.OnNext(userInfo);
                            return;
                        }
                        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                        {
                            return;
                        }
                        catch (Exception e)
                        {
                            _logger.LogWarning("Couldn't fetch the Nexus Mods account details yet (attempt {Attempt}: {Reason}); trying again in {Seconds} s",
                                attempt, e.GetType().Name, (int)pause.TotalSeconds);
                        }

                        await Task.Delay(pause, cancellationToken);
                        pause = TimeSpan.FromTicks(Math.Min(pause.Ticks * 2, TimeSpan.FromMinutes(10).Ticks));
                    }
                }, awaitOperation: AwaitOperation.Switch, configureAwait: false);
        }
    }

    /// <summary>
    /// Afterburn: checks the saved personal API key at startup. If Nexus is busy (429, a timeout, a server error or
    /// no internet), it keeps retrying with growing pauses instead of giving up, which used to leave Afterburn
    /// logged out (and Update doing nothing) for the whole session. It stops when the key works, or when Nexus
    /// says the key itself is wrong.
    /// </summary>
    private async Task VerifyApiKeyUntilItWorks()
    {
        _ = ApiKeyStore.Read();
        if (ApiKeyStore.LastError is { } storeProblem)
            _logger.LogWarning("The personal API key's secure storage reported a problem: {Problem}", storeProblem);

        var pause = TimeSpan.FromSeconds(30);
        var maxPause = TimeSpan.FromMinutes(10);
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                _cachedUserInfo.Evict();
                var userInfo = await Verify(CancellationToken.None);
                if (userInfo is not null)
                {
                    _cachedUserInfo.Store(userInfo);
                    _userInfo.OnNext(userInfo);
                    if (attempt > 1) _logger.LogInformation("Logged in to Nexus Mods with the personal API key on attempt {Attempt}", attempt);
                    return;
                }
                return; // no key saved
            }
            catch (HttpRequestException e) when (e.StatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden)
            {
                _logger.LogWarning("Nexus Mods didn't accept the saved personal API key ({Status}); log in again with a new key", e.StatusCode);
                return;
            }
            catch (Exception e)
            {
                _logger.LogWarning("Couldn't check the personal API key with Nexus Mods yet (attempt {Attempt}: {Reason}); trying again in {Seconds} s",
                    attempt, e is HttpRequestException { StatusCode: not null } h ? $"error {(int)h.StatusCode.Value}" : e.GetType().Name, (int)pause.TotalSeconds);
            }

            await Task.Delay(pause);
            pause = TimeSpan.FromTicks(Math.Min(pause.Ticks * 2, maxPause.Ticks));
        }
    }

    // Not readonly: CachedObject is a mutable struct, and a readonly field would update a hidden copy (nothing cached).
    private CachedObject<UserInfo> _cachedUserInfo = new(TimeSpan.FromHours(CacheExpiryHours));

    // Afterburn: changes on every sign-in and sign-out. Account details fetched for an older sign-in are thrown away
    // instead of being cached for the new one.
    private int _generation;
    private readonly SemaphoreSlim _verifySemaphore = new(initialCount: 1, maxCount: 1);
    private readonly IConnection _conn;

    private async ValueTask<UserInfo?> Verify(CancellationToken cancellationToken)
    {
        var cachedValue = _cachedUserInfo.Get();
        if (cachedValue is not null) return cachedValue;

        using var _ = await _verifySemaphore.WaitAsyncDisposable(cancellationToken);
        cachedValue = _cachedUserInfo.Get();
        if (cachedValue is not null) return cachedValue;

        var generation = Volatile.Read(ref _generation);
        var isAuthenticated = await _msgFactory.IsAuthenticated();
        if (!isAuthenticated) return null;

        var userInfo = await _msgFactory.Verify(_nexusApiClient, cancellationToken);
        // Signed out, or signed in as someone else, while that was running: don't keep it.
        if (generation != Volatile.Read(ref _generation)) return null;
        _cachedUserInfo.Store(userInfo);

        if (userInfo is not null) await AddUserToDb(userInfo);
        return userInfo;
    }

    private async ValueTask AddUserToDb(UserInfo userInfo)
    {
        using var tx = _conn.BeginTransaction();

        var existingDatoms = _conn.Db.Datoms(UserInDb.NexusId, userInfo.UserId.Value);
        Debug.Assert(existingDatoms.Count <= 1, "ID should be unique");

        EntityId entityId;
        if (existingDatoms.TryGetFirst(out var existingDatom))
        {
            entityId = existingDatom.E;
        }
        else
        {
            entityId = tx.TempId();
            tx.Add(entityId, UserInDb.NexusId, userInfo.UserId.Value);
        }

        tx.Add(entityId, UserInDb.Name, userInfo.Name);

        if (userInfo.AvatarUrl is not null)
            tx.Add(entityId, UserInDb.AvatarUri, userInfo.AvatarUrl);

        await tx.Commit();
    }

    /// <inheritdoc />
    public ValueTask<UserInfo?> GetUserInfoAsync(CancellationToken token) => Verify(token);

    /// <inheritdoc />
    public async Task<bool> GetIsUserLoggedInAsync(CancellationToken token = default)
    {
        return await GetUserInfoAsync(token) is not null;
    }

    /// <summary>
    /// Afterburn: account details are no longer refreshed when the window gains focus (it sent a request every time
    /// you switched back to Afterburn). Kept so callers still build; it does nothing.
    /// </summary>
    public IDisposable RefreshOnObservable(Observable<bool> triggerObservable) => Disposable.Empty;

    /// <summary>
    /// Show a browser and log into Nexus Mods
    /// </summary>
    /// <param name="token"></param>
    public async Task LoginAsync(CancellationToken token = default)
    {
        if (_msgFactory is ApiKeyMessageFactory)
        {
            _logger.LogWarning("This copy of Afterburn signs in with a personal API key; Nexus Mods sign-in isn't used");
            return;
        }

        LastSignInProblem = null;

        // A new attempt replaces any attempt still waiting.
        CancellationTokenSource attempt;
        lock (_attemptGate)
        {
            _attempt?.Cancel();
            _attempt = attempt = CancellationTokenSource.CreateLinkedTokenSource(token);
        }

        try
        {
            JwtTokenReply? jwtToken;
            try
            {
                jwtToken = await _oauth.AuthorizeRequest(attempt.Token);
            }
            catch (OperationCanceledException)
            {
                _logger.LogInformation("Signing in to Nexus Mods was cancelled");
                return;
            }
            catch (Exception e)
            {
                _logger.LogError("Signing in to Nexus Mods failed ({Reason})", e.GetType().Name);
                return;
            }

            if (jwtToken is null)
            {
                _logger.LogWarning("Signing in to Nexus Mods didn't finish (cancelled, timed out after 3 minutes, or refused)");
                return;
            }

            lock (_attemptGate)
            {
                // Cancelled, signed out or replaced while the token was being fetched: this attempt doesn't count.
                if (attempt.IsCancellationRequested || !ReferenceEquals(_attempt, attempt))
                {
                    _logger.LogInformation("Ignored a Nexus Mods sign-in that finished after it was cancelled or replaced");
                    _ = RevokeAsync(jwtToken.RefreshToken, jwtToken.AccessToken);
                    return;
                }

                // From here this attempt is finishing: a Cancel now has nothing left to stop.
                _attempt = null;
            }

            var session = OAuthSession.FromReply(jwtToken, Guid.NewGuid(), _oauth.Client.ClientId, _time);
            if (session is null)
            {
                _logger.LogError("Nexus Mods sent an incomplete sign-in; not signed in");
                LastSignInProblem = "Nexus Mods sent an incomplete sign-in. Try again.";
                return;
            }

            // Saved outside the lock: the credential store can be slow (a keyring prompt) and must not block Cancel.
            if (!_tokens.TryStart(session, out var error))
            {
                _logger.LogWarning("Signed in to Nexus Mods for this session only: the sign-in couldn't be saved securely ({Error})", error);
                LastSignInProblem = $"You're signed in, but the sign-in couldn't be saved securely ({error}), so you'll need to sign in again next time Afterburn starts. It was not saved anywhere else.";
            }
        }
        finally
        {
            lock (_attemptGate)
            {
                if (ReferenceEquals(_attempt, attempt)) _attempt = null;
            }
            attempt.Dispose();
        }
    }

    /// <inheritdoc />
    public string? LastSignInProblem { get; private set; }

    /// <summary>
    /// Afterburn: stops a login that is waiting for the browser, if there is one.
    /// </summary>
    public void CancelLogin()
    {
        lock (_attemptGate)
        {
            _attempt?.Cancel();
            _attempt = null;
        }
    }

    /// <summary>
    ///  Log out of Nexus Mods
    /// </summary>
    public async Task Logout()
    {
        CancelLogin();
        Interlocked.Increment(ref _generation);
        _cachedUserInfo.Evict();

        if (_msgFactory is ApiKeyMessageFactory)
        {
            // Afterburn: personal-key mode: delete the saved key so no further request carries it.
            if (!ApiKeyStore.Delete(out var error))
                _logger.LogWarning("Signed out, but the saved API key couldn't be fully removed: {Error}", error);
            _userInfo.OnNext(value: null);
            return;
        }

        // Afterburn: forget the sign-in first, so nothing else can use it, then tell Nexus Mods to end it.
        var session = _tokens.Clear();
        _userInfo.OnNext(value: null);
        if (session is not null) await RevokeAsync(session.RefreshToken, session.AccessToken);
    }

    private async Task RevokeAsync(string? refreshToken, string? accessToken)
    {
        using var timeout = new CancellationTokenSource(RevokeTimeout);
        var revoked = true;
        // Revoking the refresh token ends the whole grant; the access token is revoked too in case it is separate.
        if (!string.IsNullOrEmpty(refreshToken)) revoked &= await _oauth.RevokeAsync(refreshToken, "refresh_token", timeout.Token);
        if (!string.IsNullOrEmpty(accessToken)) revoked &= await _oauth.RevokeAsync(accessToken, "access_token", timeout.Token);
        if (revoked) _logger.LogInformation("Signed out of Nexus Mods");
        else _logger.LogWarning("Signed out of Nexus Mods on this PC; Nexus Mods couldn't be told right now, so you can also remove Afterburn's access on your Nexus Mods account page");
    }

    /// <inheritdoc />
    public async Task<bool> EnsureLoggedIn(string message, CancellationToken token = default)
    {
        if (await GetIsUserLoggedInAsync(token)) return true;
        
        // TODO: Improve this to show a special dialog to inform the user they need to log in to perform the operation
        // https://github.com/Nexus-Mods/NexusMods.App/issues/2562
        _logger.LogWarning("This operation requires login: {Message}", message);
        await LoginAsync(token);
        return await GetIsUserLoggedInAsync(token);
    }
    
    
    /// <inheritdoc/>
    public void Dispose()
    {
        CancelLogin();
        _verifySemaphore.Dispose();
        _sessionSubscription.Dispose();
    }
}
