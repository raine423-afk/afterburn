using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Logging;
using NexusMods.Abstractions.NexusWebApi.DTOs.OAuth;
using R3;

namespace NexusMods.Networking.NexusWebApi.Auth;

/// <summary>
/// Afterburn: the OAuth client Afterburn signs in as. Registered in DI so tests can use their own.
/// </summary>
public sealed record OAuthClientOptions(string ClientId)
{
    /// <summary>Afterburn's own client ID (empty until Nexus Mods issues one).</summary>
    public static OAuthClientOptions Afterburn { get; } = new(NexusMods.Sdk.AfterburnBrand.NexusOAuthClientId);

    /// <summary>True when Afterburn has a client ID, so it can sign in with OAuth.</summary>
    public bool IsConfigured => !string.IsNullOrWhiteSpace(ClientId);
}

/// <summary>
/// Afterburn: one signed-in OAuth session. <see cref="SessionId"/> stays the same across token refreshes and changes
/// with every new sign-in, so a refresh that finishes after a sign-out or a new sign-in can't overwrite it.
/// </summary>
public sealed record OAuthSession(
    [property: JsonPropertyName("session")] Guid SessionId,
    [property: JsonPropertyName("client_id")] string ClientId,
    [property: JsonPropertyName("access_token")] string AccessToken,
    [property: JsonPropertyName("refresh_token")] string RefreshToken,
    [property: JsonPropertyName("expires_at")] DateTimeOffset ExpiresAt)
{
    /// <summary>True when the access token has expired, or will within five minutes.</summary>
    public bool HasExpired(TimeProvider time) => ExpiresAt - TimeSpan.FromMinutes(5) <= time.GetUtcNow();

    /// <summary>Never print the tokens.</summary>
    public override string ToString() => $"OAuthSession {{ Session = {SessionId}, ClientId = {ClientId}, ExpiresAt = {ExpiresAt:O} }}";

    /// <summary>
    /// Builds a session from a token reply. Returns null if the reply is missing a token.
    /// </summary>
    public static OAuthSession? FromReply(JwtTokenReply reply, Guid sessionId, string clientId, TimeProvider time, string? previousRefreshToken = null)
    {
        if (string.IsNullOrEmpty(reply.AccessToken)) return null;
        var refresh = string.IsNullOrEmpty(reply.RefreshToken) ? previousRefreshToken : reply.RefreshToken;
        if (string.IsNullOrEmpty(refresh)) return null;

        var issued = reply.CreatedAt > 0 ? DateTimeOffset.FromUnixTimeSeconds(reply.CreatedAt) : time.GetUtcNow();
        // A reply without a lifetime is treated as already expiring, so it is refreshed before use.
        var expires = issued + TimeSpan.FromSeconds(Math.Min(reply.ExpiresIn, (ulong)TimeSpan.FromDays(365).TotalSeconds));
        return new OAuthSession(sessionId, clientId, reply.AccessToken, refresh, expires);
    }
}

/// <summary>
/// Afterburn: keeps the OAuth session in the operating system's credential store (never in the database), and only
/// ever hands out a session that was issued to Afterburn's own client ID.
/// </summary>
public sealed class OAuthTokenStore : IDisposable
{
    /// <summary>Name of the secret in the credential store.</summary>
    public const string CredentialName = "nexus-oauth";

    private readonly ICredentialStore _store;
    private readonly OAuthClientOptions _client;
    private readonly ILogger<OAuthTokenStore> _logger;
    // _gate guards the current session and is only ever held briefly, so reading the sign-in (every request) never
    // waits for the credential store. _writeGate makes each change (check, save, update) happen one at a time.
    private readonly object _gate = new();
    private readonly object _writeGate = new();
    private readonly object _announceGate = new();
    private readonly BehaviorSubject<OAuthSession?> _session;
    private OAuthSession? _current;

    /// <summary>Constructor.</summary>
    public OAuthTokenStore(OAuthClientOptions client, ILogger<OAuthTokenStore> logger, ICredentialStore? store = null)
    {
        _client = client;
        _logger = logger;
        _store = store ?? CredentialStore.Default;
        _current = Load();
        _session = new BehaviorSubject<OAuthSession?>(_current);
    }

    /// <summary>The current session, or null when signed out.</summary>
    public OAuthSession? Current
    {
        get
        {
            lock (_gate) return _current;
        }
    }

    /// <summary>Fires with the new session (or null) whenever it changes.</summary>
    public Observable<OAuthSession?> Changes => _session;

    private OAuthSession? Load()
    {
        // No client ID: nothing can have been issued to Afterburn, so nothing is read (or used).
        if (!_client.IsConfigured) return null;

        if (!_store.TryRead(CredentialName, out var json, out var error))
        {
            _logger.LogWarning("Couldn't read the saved Nexus Mods sign-in from {Store}: {Error}. Sign in again", _store.Description, error);
            return null;
        }

        if (json is null) return null;

        OAuthSession? session;
        try
        {
            session = JsonSerializer.Deserialize<OAuthSession>(json);
        }
        catch (JsonException)
        {
            session = null;
        }

        if (session is null || !IsIssuedToAfterburn(session))
        {
            _logger.LogInformation("Removed a saved Nexus Mods sign-in that wasn't issued to Afterburn");
            _store.TryDelete(CredentialName, out _);
            return null;
        }

        return session;
    }

    /// <summary>
    /// True only for a session issued to Afterburn's own client ID: the client ID recorded with it must match, and if
    /// the access token says which client it was issued to, that must match too.
    /// </summary>
    public bool IsIssuedToAfterburn(OAuthSession session)
    {
        if (!_client.IsConfigured) return false;
        if (!string.Equals(session.ClientId, _client.ClientId, StringComparison.Ordinal)) return false;
        if (string.IsNullOrEmpty(session.AccessToken) || string.IsNullOrEmpty(session.RefreshToken)) return false;

        var issuedTo = ReadClientClaims(session.AccessToken);
        return issuedTo.Count == 0 || issuedTo.Contains(_client.ClientId);
    }

    /// <summary>
    /// The client IDs an access token names (its client_id and azp claims), if it is a JWT. ("aud" isn't used: it
    /// usually names the API, not the client.) The signature isn't
    /// checked here (Nexus Mods checks it on every request); this only stops a token issued to another app from being
    /// used.
    /// </summary>
    internal static HashSet<string> ReadClientClaims(string accessToken)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        var parts = accessToken.Split('.');
        if (parts.Length != 3) return result;

        try
        {
            var payload = WebEncoders.Base64UrlDecode(parts[1]);
            using var document = JsonDocument.Parse(payload);
            foreach (var claim in new[] { "client_id", "azp" })
            {
                if (!document.RootElement.TryGetProperty(claim, out var value)) continue;
                if (value.ValueKind == JsonValueKind.String) result.Add(value.GetString()!);
                else if (value.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in value.EnumerateArray())
                        if (item.ValueKind == JsonValueKind.String) result.Add(item.GetString()!);
                }
            }
        }
        catch
        {
            // Not a JWT we can read; the recorded client ID still has to match.
        }

        return result;
    }

    /// <summary>
    /// Starts a new session (a new sign-in), replacing any old one. Returns false with an error if it couldn't be
    /// saved; the session is then used for this run only and isn't kept.
    /// </summary>
    public bool TryStart(OAuthSession session, out string? error)
    {
        if (!IsIssuedToAfterburn(session))
        {
            error = "the sign-in wasn't issued to Afterburn";
            return false;
        }

        bool saved;
        lock (_writeGate)
        {
            saved = Save(session, out error);
            lock (_gate) _current = session;
        }

        Announce();
        return saved;
    }

    /// <summary>
    /// Replaces the session after a token refresh, but only if it is still the session the refresh started from
    /// (not signed out, and no new sign-in meanwhile). Returns false when it was not replaced.
    /// </summary>
    public bool TryReplace(Guid expectedSessionId, OAuthSession refreshed)
    {
        lock (_writeGate)
        {
            var current = Current;
            if (current is null || current.SessionId != expectedSessionId || refreshed.SessionId != expectedSessionId) return false;
            if (!IsIssuedToAfterburn(refreshed)) return false;

            if (!Save(refreshed, out var error))
                _logger.LogWarning("The refreshed Nexus Mods sign-in couldn't be saved to {Store}: {Error}. You'll need to sign in again next time", _store.Description, error);
            lock (_gate) _current = refreshed;
        }

        Announce();
        return true;
    }

    /// <summary>
    /// Signs out: forgets the session, here and in the credential store. With <paramref name="onlySessionId"/>, only
    /// if that is still the current session. Returns the session that was removed.
    /// </summary>
    public OAuthSession? Clear(Guid? onlySessionId = null)
    {
        OAuthSession? removed;
        lock (_writeGate)
        {
            lock (_gate)
            {
                removed = _current;
                if (onlySessionId is not null && removed?.SessionId != onlySessionId) return null;
                // Forgotten here first, so no request uses it while the saved copy is being removed.
                _current = null;
            }

            if (!_store.TryDelete(CredentialName, out var error))
                _logger.LogWarning("Couldn't remove the saved Nexus Mods sign-in from {Store}: {Error}", _store.Description, error);
        }

        Announce();
        return removed;
    }

    // Tells listeners about the change outside the state lock (so a listener can never deadlock with a sign-in or
    // refresh), one at a time, and always with the newest session, so they can't see changes out of order.
    private void Announce()
    {
        lock (_announceGate)
        {
            _session.OnNext(Current);
        }
    }

    private bool Save(OAuthSession session, out string? error)
    {
        if (_store.TryWrite(CredentialName, JsonSerializer.Serialize(session), out error)) return true;
        _logger.LogWarning("The Nexus Mods sign-in couldn't be saved to {Store}: {Error}", _store.Description, error);
        return false;
    }

    /// <inheritdoc />
    public void Dispose() => _session.Dispose();
}
