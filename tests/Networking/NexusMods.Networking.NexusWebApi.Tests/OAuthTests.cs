using System.Net;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NexusMods.Abstractions.NexusWebApi.DTOs.OAuth;
using NexusMods.Abstractions.NexusWebApi.Types;
using NexusMods.Networking.NexusWebApi.Auth;
using NexusMods.Sdk;
using NexusMods.Sdk.Jobs;
using NSubstitute;

namespace NexusMods.Networking.NexusWebApi.Tests;

/// <summary>
/// A credential store in memory, so tests never touch the real one. Can be told to fail.
/// </summary>
public sealed class MemoryCredentialStore : ICredentialStore
{
    public readonly Dictionary<string, string> Secrets = new();
    public bool FailWrites { get; set; }
    public string Description => "test store";

    public bool TryRead(string name, out string? secret, out string? error)
    {
        lock (Secrets)
        {
            error = null;
            return Secrets.TryGetValue(name, out secret) || true;
        }
    }

    public bool TryWrite(string name, string secret, out string? error)
    {
        lock (Secrets)
        {
            if (FailWrites)
            {
                error = "the test store refused it";
                return false;
            }

            Secrets[name] = secret;
            error = null;
            return true;
        }
    }

    public bool TryDelete(string name, out string? error)
    {
        lock (Secrets)
        {
            Secrets.Remove(name);
            error = null;
            return true;
        }
    }
}

public class OAuthTests
{
    private static readonly OAuthClientOptions Client = new("afterburn-test");

    private readonly ILogger<OAuth> _logger;
    private readonly IJobMonitor _jobMonitor;

    // ReSharper disable once ContextualLoggerProblem
    public OAuthTests(ILogger<OAuth> logger, IJobMonitor jobMonitor)
    {
        _logger = logger;
        _jobMonitor = jobMonitor;
    }

    private static readonly JwtTokenReply ReplyToken =
        new()
        {
            AccessToken = "access_token",
            RefreshToken = "refresh_token",
            Scope = "public",
            Type = "Bearer",
            CreatedAt = 1677143380,
            ExpiresIn = 21600,
        };

    private static HttpClient Respond(Func<HttpRequestMessage, HttpResponseMessage> respond, List<HttpRequestMessage>? seen = null)
    {
        var messageHandler = Substitute.ForPartsOf<MockHttpMessageHandler>();
        messageHandler
            .SendMock(Arg.Any<HttpRequestMessage>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var request = call.Arg<HttpRequestMessage>();
                if (request.Content is not null) Forms.AddOrUpdate(request, request.Content.ReadAsStringAsync().Result);
                lock (seen ?? new List<HttpRequestMessage>()) seen?.Add(request);
                return Task.FromResult(respond(request));
            });
        return new HttpClient(messageHandler);
    }

    private static HttpResponseMessage Json(HttpStatusCode status, object body) => new()
    {
        StatusCode = status,
        Content = new StringContent(JsonSerializer.Serialize(body)),
    };

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<HttpRequestMessage, string> Forms = new();

    private static string FormOf(HttpRequestMessage request) => Forms.TryGetValue(request, out var form) ? form : "";

    // ------------------------------------------------------------------ PKCE (item 5)

    [Fact]
    public void CodeVerifierIs32RandomBytesAsUnpaddedBase64Url()
    {
        var verifiers = Enumerable.Range(0, 200).Select(_ => OAuthJob.CreateCodeVerifier()).ToArray();
        verifiers.Should().OnlyHaveUniqueItems();
        foreach (var verifier in verifiers)
        {
            // RFC 7636 §4.1: 43-128 characters from [A-Z a-z 0-9 - . _ ~]; 32 bytes as base64url is exactly 43.
            verifier.Should().HaveLength(43);
            verifier.Should().MatchRegex("^[A-Za-z0-9._~-]+$");
            verifier.Should().NotContain("=").And.NotContain("+").And.NotContain("/");
            WebEncoders.Base64UrlDecode(verifier).Should().HaveCount(32);
        }
    }

    [Fact]
    public void CodeChallengeIsTheRfc7636Example()
    {
        // RFC 7636 appendix B.
        OAuthJob.CreateCodeChallenge("dBjftJeZ4CVP-mB92K27uhbUJU1p1r_wW1gFWFOEjXk")
            .Should().Be("E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM");
    }

    [Fact]
    public void StateIsRandomAndUnguessable()
    {
        var states = Enumerable.Range(0, 200).Select(_ => OAuthJob.CreateState()).ToArray();
        states.Should().OnlyHaveUniqueItems();
        states.Should().AllSatisfy(s => s.Should().HaveLength(43).And.MatchRegex("^[A-Za-z0-9_-]+$"));
    }

    [Fact]
    public void AuthorizeUrlUsesAfterburnsClientId()
    {
        var res = OAuth.GenerateAuthorizeUrl("challenge", "state", Client);
        res.Should().Be(new Uri("https://users.nexusmods.com/oauth/authorize?response_type=code&scope=openid profile email&code_challenge_method=S256&client_id=afterburn-test&redirect_uri=nxm%3A%2F%2Foauth%2Fcallback&code_challenge=challenge&state=state"));
    }

    // ------------------------------------------------------------------ the sign-in flow

    [Fact]
    public async Task SignInSendsTheVerifierThatMatchesTheChallenge()
    {
        var seen = new List<HttpRequestMessage>();
        var http = Respond(_ => Json(HttpStatusCode.OK, ReplyToken), seen);
        var os = Substitute.For<IOSInterop>();
        Uri? opened = null;
        os.When(x => x.OpenUri(Arg.Any<Uri>())).Do(call => opened = call.Arg<Uri>());

        var oauth = new OAuth(_jobMonitor, _logger, http, Substitute.For<IIDGenerator>(), os, Client);
        var tokenTask = oauth.AuthorizeRequest(CancellationToken.None);

        // Wait until the browser was "opened", then answer with the state from that link.
        for (var i = 0; i < 200 && opened is null; i++) await Task.Delay(10);
        opened.Should().NotBeNull();
        var query = QueryHelpers.ParseQuery(opened!.Query);
        var state = query["state"].ToString();
        var challenge = query["code_challenge"].ToString();

        // A callback with the wrong state is ignored.
        oauth.AddUrl(NXMUrl.Parse("nxm://oauth/callback?state=someone-else&code=wrong").OAuth);
        oauth.AddUrl(NXMUrl.Parse($"nxm://oauth/callback?state={state}&code=code").OAuth);
        var result = await tokenTask;

        result.Should().BeEquivalentTo(ReplyToken);
        seen.Should().ContainSingle();
        var form = QueryHelpers.ParseQuery(FormOf(seen[0]));
        form["code"].ToString().Should().Be("code");
        form["client_id"].ToString().Should().Be("afterburn-test");
        OAuthJob.CreateCodeChallenge(form["code_verifier"].ToString()).Should().Be(challenge);
    }

    [Fact]
    public async Task SignInIsUnavailableWithoutAClientId()
    {
        var os = Substitute.For<IOSInterop>();
        var oauth = new OAuth(_jobMonitor, _logger, Respond(_ => throw new InvalidOperationException()), Substitute.For<IIDGenerator>(), os, new OAuthClientOptions(""));
        (await oauth.AuthorizeRequest(CancellationToken.None)).Should().BeNull();
        os.DidNotReceive().OpenUri(Arg.Any<Uri>());
    }

    [Fact]
    public async Task CancellingASignInCancelsTheJob()
    {
        var os = Substitute.For<IOSInterop>();
        var oauth = new OAuth(_jobMonitor, _logger, Respond(_ => Json(HttpStatusCode.OK, ReplyToken)), Substitute.For<IIDGenerator>(), os, Client);
        using var cts = new CancellationTokenSource();
        var tokenTask = oauth.AuthorizeRequest(cts.Token);
        await Task.Delay(100);
        cts.Cancel();

        var act = async () => await tokenTask;
        await act.Should().ThrowAsync<OperationCanceledException>();

        // A callback that arrives afterwards can't complete anything.
        oauth.AddUrl(NXMUrl.Parse("nxm://oauth/callback?state=any&code=code").OAuth);
    }

    // ------------------------------------------------------------------ token answers (item 8)

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, "invalid_grant", OAuthOutcome.Rejected)]
    [InlineData(HttpStatusCode.Unauthorized, "invalid_client", OAuthOutcome.Rejected)]
    [InlineData(HttpStatusCode.Unauthorized, null, OAuthOutcome.Rejected)]
    [InlineData(HttpStatusCode.TooManyRequests, null, OAuthOutcome.TemporaryFailure)]
    [InlineData(HttpStatusCode.ServiceUnavailable, "temporarily_unavailable", OAuthOutcome.TemporaryFailure)]
    [InlineData(HttpStatusCode.InternalServerError, null, OAuthOutcome.TemporaryFailure)]
    [InlineData(HttpStatusCode.BadRequest, "invalid_request", OAuthOutcome.TemporaryFailure)]
    public async Task TokenErrorsAreSortedIntoSignInAgainOrTryLater(HttpStatusCode status, string? error, OAuthOutcome expected)
    {
        var http = Respond(_ => error is null ? new HttpResponseMessage(status) { Content = new StringContent("<html>busy</html>") } : Json(status, new { error }));
        var oauth = new OAuth(_jobMonitor, _logger, http, Substitute.For<IIDGenerator>(), Substitute.For<IOSInterop>(), Client);
        var result = await oauth.RefreshToken("refresh", CancellationToken.None);
        result.Outcome.Should().Be(expected);
        result.Reply.Should().BeNull();
    }

    [Fact]
    public async Task NoConnectionIsATemporaryFailure()
    {
        var http = Respond(_ => throw new HttpRequestException("no network"));
        var oauth = new OAuth(_jobMonitor, _logger, http, Substitute.For<IIDGenerator>(), Substitute.For<IOSInterop>(), Client);
        (await oauth.RefreshToken("refresh", CancellationToken.None)).Outcome.Should().Be(OAuthOutcome.TemporaryFailure);
    }

    [Fact]
    public async Task AnUnreadableAnswerIsATemporaryFailure()
    {
        var http = Respond(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("foo") });
        var oauth = new OAuth(_jobMonitor, _logger, http, Substitute.For<IIDGenerator>(), Substitute.For<IOSInterop>(), Client);
        (await oauth.RefreshToken("refresh", CancellationToken.None)).Outcome.Should().Be(OAuthOutcome.TemporaryFailure);
    }

    [Fact]
    public async Task RefreshSendsAfterburnsClientId()
    {
        var seen = new List<HttpRequestMessage>();
        var http = Respond(_ => Json(HttpStatusCode.OK, ReplyToken), seen);
        var oauth = new OAuth(_jobMonitor, _logger, http, Substitute.For<IIDGenerator>(), Substitute.For<IOSInterop>(), Client);
        var result = await oauth.RefreshToken("refresh_token", CancellationToken.None);
        result.Outcome.Should().Be(OAuthOutcome.Success);
        result.Reply.Should().BeEquivalentTo(ReplyToken);
        var form = QueryHelpers.ParseQuery(FormOf(seen.Single()));
        form["grant_type"].ToString().Should().Be("refresh_token");
        form["client_id"].ToString().Should().Be("afterburn-test");
    }

    // ------------------------------------------------------------------ sign-out (item 10)

    [Fact]
    public async Task RevokeUsesTheRevokeEndpoint()
    {
        var seen = new List<HttpRequestMessage>();
        var http = Respond(_ => new HttpResponseMessage(HttpStatusCode.OK), seen);
        var oauth = new OAuth(_jobMonitor, _logger, http, Substitute.For<IIDGenerator>(), Substitute.For<IOSInterop>(), Client);
        (await oauth.RevokeAsync("the-refresh-token", "refresh_token", CancellationToken.None)).Should().BeTrue();

        var request = seen.Single();
        request.RequestUri.Should().Be(new Uri("https://users.nexusmods.com/oauth/revoke"));
        var form = QueryHelpers.ParseQuery(FormOf(request));
        form["token"].ToString().Should().Be("the-refresh-token");
        form["token_type_hint"].ToString().Should().Be("refresh_token");
        form["client_id"].ToString().Should().Be("afterburn-test");
    }

    [Fact]
    public async Task RevokeFailureIsReportedNotThrown()
    {
        var oauth = new OAuth(_jobMonitor, _logger, Respond(_ => throw new HttpRequestException()), Substitute.For<IIDGenerator>(), Substitute.For<IOSInterop>(), Client);
        (await oauth.RevokeAsync("t", "refresh_token", CancellationToken.None)).Should().BeFalse();
    }

    internal static string Jwt(object payload) =>
        "eyJhbGciOiJSUzI1NiJ9." + WebEncoders.Base64UrlEncode(JsonSerializer.SerializeToUtf8Bytes(payload)) + ".c2lnbmF0dXJl";

    internal static OAuthTokenStore Store(MemoryCredentialStore? backing = null, OAuthClientOptions? client = null) =>
        new(client ?? Client, NullLogger<OAuthTokenStore>.Instance, backing ?? new MemoryCredentialStore());

    internal static OAuthSession Session(string? accessToken = null, string clientId = "afterburn-test", DateTimeOffset? expires = null) =>
        new(Guid.NewGuid(), clientId, accessToken ?? "access", "refresh", expires ?? DateTimeOffset.UtcNow.AddHours(6));
}
