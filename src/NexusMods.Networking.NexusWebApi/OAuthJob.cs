using System.Security.Cryptography;
using System.Text;
using DynamicData.Kernel;
using Microsoft.AspNetCore.WebUtilities;
using NexusMods.Abstractions.NexusWebApi;
using NexusMods.Abstractions.NexusWebApi.DTOs.OAuth;
using NexusMods.Abstractions.NexusWebApi.Types;
using NexusMods.Networking.NexusWebApi.Auth;
using NexusMods.Sdk;
using NexusMods.Sdk.Jobs;
using R3;

namespace NexusMods.Networking.NexusWebApi;

internal sealed class OAuthJob : IOAuthJob, IJobDefinitionWithStart<OAuthJob, Optional<JwtTokenReply>>
{
    /// <summary>How long the user has to finish signing in in the browser.</summary>
    internal static readonly TimeSpan LoginTimeout = TimeSpan.FromMinutes(3);

    private readonly IOSInterop _os;
    private readonly HttpClient _httpClient;
    private readonly OAuthClientOptions _client;
    private readonly Observable<NXMOAuthUrl> _nxmUrlMessages;

    public BehaviorSubject<Uri?> LoginUriSubject { get; } = new(initialValue: null);

    private OAuthJob(
        IOSInterop os,
        HttpClient httpClient,
        OAuthClientOptions client,
        Observable<NXMOAuthUrl> nxmUrlMessages)
    {
        _os = os;
        _httpClient = httpClient;
        _client = client;
        _nxmUrlMessages = nxmUrlMessages;
    }

    public static IJobTask<OAuthJob, Optional<JwtTokenReply>> Create(
        IJobMonitor jobMonitor,
        IIDGenerator idGenerator,
        IOSInterop os,
        HttpClient httpClient,
        OAuthClientOptions client,
        Observable<NXMOAuthUrl> nxmUrlMessages)
    {
        var job = new OAuthJob(os, httpClient, client, nxmUrlMessages);
        return jobMonitor.Begin<OAuthJob, Optional<JwtTokenReply>>(job);
    }

    /// <summary>
    /// Afterburn: a PKCE code verifier (RFC 7636 §4.1): 32 cryptographically random bytes as unpadded base64url,
    /// which gives 43 characters from the allowed set [A-Za-z0-9-._~].
    /// </summary>
    internal static string CreateCodeVerifier() => WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));

    /// <summary>The S256 code challenge for a verifier (RFC 7636 §4.2).</summary>
    internal static string CreateCodeChallenge(string codeVerifier) =>
        WebEncoders.Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(codeVerifier)));

    /// <summary>
    /// Afterburn: the OAuth state: 32 cryptographically random bytes, so a callback can't be guessed or replayed into
    /// another login attempt.
    /// </summary>
    internal static string CreateState() => WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));

    public async ValueTask<Optional<JwtTokenReply>> StartAsync(IJobContext<OAuthJob> context)
    {
        var codeVerifier = CreateCodeVerifier();
        var codeChallenge = CreateCodeChallenge(codeVerifier);
        var state = CreateState();

        var uri = OAuth.GenerateAuthorizeUrl(codeChallenge, state, _client);
        LoginUriSubject.OnNext(uri);

        // Afterburn: one token covers the whole attempt: cancelling the job (Cancel, sign-out, a newer login) or the
        // 3-minute limit stops both the wait for the browser and the token exchange.
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken);
        cts.CancelAfter(LoginTimeout);

        // Start listening first, otherwise we might miss the message
        var codeTask = _nxmUrlMessages
            .Where(state, static (oauth, state) => CryptographicOperations.FixedTimeEquals(
                Encoding.UTF8.GetBytes(oauth.State ?? string.Empty), Encoding.UTF8.GetBytes(state)))
            .Select(url => url.OAuth.Code)
            .WhereNotNull()
            .FirstAsync(cts.Token);

        // see https://www.rfc-editor.org/rfc/rfc7636#section-4.3
        _os.OpenUri(uri);

        string code;
        try
        {
            code = await codeTask;
        }
        catch (OperationCanceledException) when (!context.CancellationToken.IsCancellationRequested)
        {
            // Timed out: the attempt is over and can never sign in.
            return Optional<JwtTokenReply>.None;
        }

        var result = await OAuth.AuthorizeToken(codeVerifier, code, _httpClient, _client, cts.Token);
        cts.Token.ThrowIfCancellationRequested();
        return result.Outcome == OAuthOutcome.Success ? result.Reply! : Optional<JwtTokenReply>.None;
    }

    public void Dispose()
    {
        LoginUriSubject.Dispose();
    }
}
