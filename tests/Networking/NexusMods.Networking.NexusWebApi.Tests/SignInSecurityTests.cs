using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NexusMods.Abstractions.NexusWebApi;
using NexusMods.Abstractions.NexusWebApi.DTOs.OAuth;
using NexusMods.MnemonicDB.Abstractions;
using NexusMods.Networking.NexusWebApi.Auth;
using NexusMods.Sdk;
using NexusMods.Sdk.Jobs;
using NSubstitute;

namespace NexusMods.Networking.NexusWebApi.Tests;

/// <summary>
/// Afterburn: the sign-in security fixes Nexus Mods asked for.
/// </summary>
public class SignInSecurityTests(IJobMonitor jobMonitor, IConnection connection, NexusApiClient nexusApiClient)
{
    private static readonly OAuthClientOptions Client = new("afterburn-test");

    // ------------------------------------------------------------------ item 1: only Afterburn's own sign-ins

    [Fact]
    public void ASessionIssuedToAnotherClientIsNeverUsed()
    {
        var store = OAuthTests.Store();
        store.TryStart(OAuthTests.Session(clientId: "nma"), out var error).Should().BeFalse();
        error.Should().Contain("wasn't issued to Afterburn");
        store.Current.Should().BeNull();
    }

    [Fact]
    public void AnAccessTokenThatNamesAnotherClientIsNeverUsed()
    {
        var store = OAuthTests.Store();
        store.TryStart(OAuthTests.Session(accessToken: OAuthTests.Jwt(new { sub = "1", client_id = "nma" })), out _).Should().BeFalse();
        store.TryStart(OAuthTests.Session(accessToken: OAuthTests.Jwt(new { sub = "1", azp = "nma" })), out _).Should().BeFalse();
        // "aud" names the API, so it doesn't decide anything.
        store.TryStart(OAuthTests.Session(accessToken: OAuthTests.Jwt(new { sub = "1", aud = "https://api.nexusmods.com" })), out _).Should().BeTrue();
        store.Clear();
        store.Current.Should().BeNull();

        store.TryStart(OAuthTests.Session(accessToken: OAuthTests.Jwt(new { sub = "1", client_id = "afterburn-test" })), out _).Should().BeTrue();
        store.Current.Should().NotBeNull();
    }

    [Fact]
    public void ASavedSessionFromAnotherClientIsDeletedWhenLoaded()
    {
        var backing = new MemoryCredentialStore();
        backing.Secrets[OAuthTokenStore.CredentialName] = JsonSerializer.Serialize(OAuthTests.Session(clientId: "nma"));
        var store = OAuthTests.Store(backing);
        store.Current.Should().BeNull();
        backing.Secrets.Should().NotContainKey(OAuthTokenStore.CredentialName);
    }

    [Fact]
    public void WithoutAClientIdNothingIsEverAccepted()
    {
        var backing = new MemoryCredentialStore();
        backing.Secrets[OAuthTokenStore.CredentialName] = JsonSerializer.Serialize(OAuthTests.Session(clientId: ""));
        var store = OAuthTests.Store(backing, new OAuthClientOptions(""));
        store.Current.Should().BeNull();
        store.TryStart(OAuthTests.Session(clientId: ""), out _).Should().BeFalse();
    }

    [Fact]
    public void AfterburnsOwnSessionIsKeptAcrossRestarts()
    {
        var backing = new MemoryCredentialStore();
        var session = OAuthTests.Session();
        OAuthTests.Store(backing).TryStart(session, out _).Should().BeTrue();
        OAuthTests.Store(backing).Current.Should().Be(session);
    }

    // ------------------------------------------------------------------ items 3 and 4: secure storage, no fallback

    [Fact]
    public void TokensAreNeverPutInTheDatabase()
    {
        var store = OAuthTests.Store();
        store.TryStart(OAuthTests.Session(accessToken: "secret-access-token"), out _).Should().BeTrue();
        JWTToken.All(connection.Db).Should().BeEmpty();
    }

    [Fact]
    public void ASaveFailureIsReportedAndNothingLessSafeIsUsed()
    {
        var backing = new MemoryCredentialStore { FailWrites = true };
        var store = OAuthTests.Store(backing);
        store.TryStart(OAuthTests.Session(), out var error).Should().BeFalse();
        error.Should().Contain("refused");
        backing.Secrets.Should().BeEmpty();
        JWTToken.All(connection.Db).Should().BeEmpty();
        // Signed in for this run only.
        store.Current.Should().NotBeNull();
    }

    [Fact]
    public async Task OldSignInsInTheDatabaseAreRemovedForGood()
    {
        using (var tx = connection.BeginTransaction())
        {
            JWTToken.Create(connection.Db, tx, new JwtTokenReply { AccessToken = "old-access", RefreshToken = "old-refresh", ExpiresIn = 100, CreatedAt = 1 });
            await tx.Commit();
        }
        await ApiKey.Set(connection, "old-database-key");

        (await LegacyCredentialCleanup.RemoveAsync(connection)).Should().Be(2);
        JWTToken.All(connection.Db).Should().BeEmpty();
        ApiKey.All(connection.Db).Should().BeEmpty();
        (await LegacyCredentialCleanup.RemoveAsync(connection)).Should().Be(0);
    }

    [Fact]
    public void ApiKeyIsNeverSavedAnywhereLessSafe()
    {
        var previous = CredentialStore.Default;
        try
        {
            var backing = new MemoryCredentialStore { FailWrites = true };
            CredentialStore.Default = backing;
            ApiKeyStore.ResetForTests();

            ApiKeyStore.Save("abcdefghijklmnopqrstuvwxyz0123456789", out var error).Should().BeFalse();
            error.Should().Contain("refused");
            backing.Secrets.Should().BeEmpty();
            ApiKey.All(connection.Db).Should().BeEmpty();

            var factory = new ApiKeyMessageFactory();
            var act = async () => await factory.SetApiKey("abcdefghijklmnopqrstuvwxyz0123456789");
            act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*couldn't be saved securely*").Wait();
        }
        finally
        {
            CredentialStore.Default = previous;
            ApiKeyStore.ResetForTests();
        }
    }

    // ------------------------------------------------------------------ item 10: signing out in personal-key mode

    [Fact]
    public async Task SigningOutDeletesThePersonalApiKey()
    {
        var previous = CredentialStore.Default;
        try
        {
            var backing = new MemoryCredentialStore();
            CredentialStore.Default = backing;
            ApiKeyStore.ResetForTests();
            ApiKeyStore.Save("abcdefghijklmnopqrstuvwxyz0123456789", out _).Should().BeTrue();

            var factory = new ApiKeyMessageFactory();
            (await factory.IsAuthenticated()).Should().BeTrue();

            ApiKeyStore.Delete(out _).Should().BeTrue();
            backing.Secrets.Should().BeEmpty();
            (await factory.IsAuthenticated()).Should().BeFalse();
            var act = async () => await factory.Create(HttpMethod.Get, new Uri("https://api.nexusmods.com/v1/users/validate.json"));
            await act.Should().ThrowAsync<UnauthorizedAccessException>();

            using var request = new HttpRequestMessage(HttpMethod.Post, "https://api.nexusmods.com/v2/graphql");
            request.Headers.Add("apikey", "left-over");
            await factory.AuthenticateAsync(request, CancellationToken.None);
            request.Headers.Contains("apikey").Should().BeFalse();
        }
        finally
        {
            CredentialStore.Default = previous;
            ApiKeyStore.ResetForTests();
        }
    }

    // ------------------------------------------------------------------ item 8: refreshing

    private sealed class CountingHandler(Func<int, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        private int _count;
        public int Count => _count;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => respond(Interlocked.Increment(ref _count));
    }

    private static HttpResponseMessage TokenReply(string access, string refresh) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(JsonSerializer.Serialize(new JwtTokenReply
        {
            AccessToken = access, RefreshToken = refresh, ExpiresIn = 21600, CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
        })),
    };

    private (OAuth2MessageFactory Factory, OAuthTokenStore Store, CountingHandler Handler, FakeTimeProvider Time) Factory(Func<int, Task<HttpResponseMessage>> respond)
    {
        var handler = new CountingHandler(respond);
        var oauth = new OAuth(jobMonitor, NullLogger<OAuth>.Instance, new HttpClient(handler), Substitute.For<IIDGenerator>(), Substitute.For<IOSInterop>(), Client);
        var store = OAuthTests.Store();
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        return (new OAuth2MessageFactory(oauth, store, time, NullLogger<OAuth2MessageFactory>.Instance), store, handler, time);
    }

    [Fact]
    public async Task ManyRequestsWithAnExpiredTokenRefreshItOnce()
    {
        var (factory, store, handler, _) = Factory(async n =>
        {
            await Task.Delay(200);
            return TokenReply("new-access-" + n, "new-refresh");
        });
        store.TryStart(OAuthTests.Session(expires: DateTimeOffset.UtcNow.AddMinutes(-1)), out _);

        var tokens = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => Task.Run(async () => await factory.GetOrRefreshToken(CancellationToken.None))));
        handler.Count.Should().Be(1);
        tokens.Should().AllBe("new-access-1");
        store.Current!.RefreshToken.Should().Be("new-refresh");
    }

    [Fact]
    public async Task ARevokedSignInSignsOut()
    {
        var (factory, store, _, _) = Factory(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest)
        {
            Content = new StringContent("{\"error\":\"invalid_grant\"}"),
        }));
        store.TryStart(OAuthTests.Session(expires: DateTimeOffset.UtcNow.AddMinutes(-1)), out _);

        (await factory.GetOrRefreshToken(CancellationToken.None)).Should().BeNull();
        store.Current.Should().BeNull();
        (await factory.IsAuthenticated()).Should().BeFalse();
    }

    [Fact]
    public async Task ATemporaryProblemKeepsTheSignIn()
    {
        var (factory, store, _, _) = Factory(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)));
        var session = OAuthTests.Session(expires: DateTimeOffset.UtcNow.AddMinutes(-1));
        store.TryStart(session, out _);

        var act = async () => await factory.GetOrRefreshToken(CancellationToken.None);
        await act.Should().ThrowAsync<NexusSignInTemporarilyUnavailableException>();
        store.Current.Should().Be(session);
        (await factory.IsAuthenticated()).Should().BeTrue("still signed in, Nexus Mods was just busy");
    }

    [Fact]
    public async Task ARefreshThatFinishesAfterSignOutDoesntSignBackIn()
    {
        var release = new TaskCompletionSource();
        var (factory, store, handler, _) = Factory(async _ =>
        {
            await release.Task;
            return TokenReply("late-access", "late-refresh");
        });
        store.TryStart(OAuthTests.Session(expires: DateTimeOffset.UtcNow.AddMinutes(-1)), out _);

        var refresh = factory.GetOrRefreshToken(CancellationToken.None).AsTask();
        await Task.Delay(100);
        store.Clear();
        release.SetResult();

        (await refresh).Should().BeNull();
        store.Current.Should().BeNull();

        // The tokens issued for the ended sign-in are revoked (refresh + access): 1 refresh call + 2 revokes.
        for (var i = 0; i < 300 && handler.Count < 3; i++) await Task.Delay(10);
        handler.Count.Should().Be(3);
    }

    [Fact]
    public async Task ARefreshThatFinishesAfterANewSignInDoesntReplaceIt()
    {
        var release = new TaskCompletionSource();
        var (factory, store, _, _) = Factory(async _ =>
        {
            await release.Task;
            return TokenReply("late-access", "late-refresh");
        });
        store.TryStart(OAuthTests.Session(expires: DateTimeOffset.UtcNow.AddMinutes(-1)), out _);

        var refresh = factory.GetOrRefreshToken(CancellationToken.None).AsTask();
        await Task.Delay(100);
        var newSession = OAuthTests.Session(accessToken: "new-sign-in");
        store.TryStart(newSession, out _);
        release.SetResult();

        (await refresh).Should().Be("new-sign-in");
        store.Current.Should().Be(newSession);
    }

    [Fact]
    public async Task ARefreshKeepsTheSameSession()
    {
        var (factory, store, _, _) = Factory(_ => Task.FromResult(TokenReply("new-access", "")));
        var session = OAuthTests.Session(expires: DateTimeOffset.UtcNow.AddMinutes(-1));
        store.TryStart(session, out _);

        (await factory.GetOrRefreshToken(CancellationToken.None)).Should().Be("new-access");
        store.Current!.SessionId.Should().Be(session.SessionId);
        store.Current.RefreshToken.Should().Be("refresh", "Nexus Mods didn't send a new one, so the old one is kept");
    }

    // ------------------------------------------------------------------ item 9: GraphQL uses the current sign-in

    [Fact]
    public async Task EachGraphQlRequestCarriesTheCurrentSignIn()
    {
        var (factory, store, _, _) = Factory(_ => throw new InvalidOperationException("no refresh expected"));
        var services = new ServiceCollection().AddSingleton<IHttpMessageFactory>(factory).BuildServiceProvider();
        var seen = new List<AuthenticationHeaderValue?>();
        var inner = Substitute.ForPartsOf<MockHttpMessageHandler>();
        inner.SendMock(Arg.Any<HttpRequestMessage>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            seen.Add(call.Arg<HttpRequestMessage>().Headers.Authorization);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        });
        using var http = new HttpClient(new NexusAuthenticationHandler(services) { InnerHandler = inner });
        // A header set when the client was made must never be used.
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "cached-at-startup");

        store.TryStart(OAuthTests.Session(accessToken: "first"), out _);
        await http.PostAsync("https://api.nexusmods.com/v2/graphql", new StringContent("{}"));
        store.TryStart(OAuthTests.Session(accessToken: "second"), out _);
        await http.PostAsync("https://api.nexusmods.com/v2/graphql", new StringContent("{}"));
        store.Clear();
        await http.PostAsync("https://api.nexusmods.com/v2/graphql", new StringContent("{}"));

        seen.Select(h => h?.Parameter).Should().Equal("first", "second", null);
    }


    // ------------------------------------------------------------------ items 7 and 10: the login manager

    private sealed class Endpoints
    {
        public readonly List<(string Path, string Form)> Calls = new();
        public TaskCompletionSource? HoldTokenExchange;

        public HttpMessageHandler Handler() => new Fake(this);

        private sealed class Fake(Endpoints owner) : HttpMessageHandler
        {
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                var form = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
                lock (owner.Calls) owner.Calls.Add((request.RequestUri!.AbsolutePath, form));
                if (request.RequestUri!.AbsolutePath.EndsWith("/token") && owner.HoldTokenExchange is { } hold)
                    await hold.Task.WaitAsync(cancellationToken);
                return request.RequestUri.AbsolutePath.EndsWith("/token")
                    ? TokenReply("access-" + Guid.NewGuid().ToString("N"), "refresh-" + Guid.NewGuid().ToString("N"))
                    : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };
            }
        }
    }

    private (LoginManager Manager, OAuth OAuth, OAuthTokenStore Store, Endpoints Endpoints, Func<Uri?> LastOpened) LoginManagerUnderTest()
    {
        var endpoints = new Endpoints();
        Uri? opened = null;
        var os = Substitute.For<IOSInterop>();
        os.When(x => x.OpenUri(Arg.Any<Uri>())).Do(call => Volatile.Write(ref opened, call.Arg<Uri>()));
        var oauth = new OAuth(jobMonitor, NullLogger<OAuth>.Instance, new HttpClient(endpoints.Handler()), Substitute.For<IIDGenerator>(), os, Client);
        var store = OAuthTests.Store();
        var factory = new OAuth2MessageFactory(oauth, store, TimeProvider.System, NullLogger<OAuth2MessageFactory>.Instance);
        var manager = new LoginManager(connection, nexusApiClient, factory, oauth, store, TimeProvider.System, NullLogger<LoginManager>.Instance);
        return (manager, oauth, store, endpoints, () => Volatile.Read(ref opened));
    }

    private static async Task<string> WaitForState(Func<Uri?> lastOpened, Uri? notThis = null)
    {
        for (var i = 0; i < 300; i++)
        {
            var uri = lastOpened();
            if (uri is not null && uri != notThis) return Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(uri.Query)["state"].ToString();
            await Task.Delay(10);
        }

        throw new TimeoutException("the browser was never opened");
    }

    [Fact]
    public async Task ASignInCompletesWhenTheBrowserSendsTheRightState()
    {
        var (manager, oauth, store, _, opened) = LoginManagerUnderTest();
        var login = manager.LoginAsync();
        var state = await WaitForState(opened);
        oauth.AddUrl(NexusMods.Abstractions.NexusWebApi.Types.NXMUrl.Parse($"nxm://oauth/callback?state={state}&code=code").OAuth);
        await login;
        store.Current.Should().NotBeNull();
        store.Current!.ClientId.Should().Be("afterburn-test");
    }

    [Fact]
    public async Task ACancelledSignInCanNeverSignIn()
    {
        var (manager, oauth, store, endpoints, opened) = LoginManagerUnderTest();
        var login = manager.LoginAsync();
        var state = await WaitForState(opened);
        manager.CancelLogin();
        await login;

        oauth.AddUrl(NexusMods.Abstractions.NexusWebApi.Types.NXMUrl.Parse($"nxm://oauth/callback?state={state}&code=code").OAuth);
        await Task.Delay(200);
        store.Current.Should().BeNull();
        endpoints.Calls.Should().NotContain(c => c.Path.EndsWith("/token"));
    }

    [Fact]
    public async Task CancellingDuringTheTokenExchangeStopsIt()
    {
        var (manager, oauth, store, endpoints, opened) = LoginManagerUnderTest();
        endpoints.HoldTokenExchange = new TaskCompletionSource();
        var login = manager.LoginAsync();
        var state = await WaitForState(opened);
        oauth.AddUrl(NexusMods.Abstractions.NexusWebApi.Types.NXMUrl.Parse($"nxm://oauth/callback?state={state}&code=code").OAuth);
        for (var i = 0; i < 300 && !endpoints.Calls.Any(c => c.Path.EndsWith("/token")); i++) await Task.Delay(10);

        manager.CancelLogin();
        endpoints.HoldTokenExchange.SetResult();
        await login;
        store.Current.Should().BeNull();
    }

    [Fact]
    public async Task ANewerSignInReplacesAnOlderOne()
    {
        var (manager, oauth, store, _, opened) = LoginManagerUnderTest();
        var first = manager.LoginAsync();
        var firstState = await WaitForState(opened);
        var firstUri = opened();

        var second = manager.LoginAsync();
        var secondState = await WaitForState(opened, notThis: firstUri);
        await first; // replaced: finished without signing in

        // The old attempt's callback does nothing; the new one signs in.
        oauth.AddUrl(NexusMods.Abstractions.NexusWebApi.Types.NXMUrl.Parse($"nxm://oauth/callback?state={firstState}&code=old").OAuth);
        await Task.Delay(100);
        store.Current.Should().BeNull();
        oauth.AddUrl(NexusMods.Abstractions.NexusWebApi.Types.NXMUrl.Parse($"nxm://oauth/callback?state={secondState}&code=new").OAuth);
        await second;
        store.Current.Should().NotBeNull();
    }

    [Fact]
    public async Task SigningOutClearsTheSignInAndRevokesItWithNexusMods()
    {
        var (manager, _, store, endpoints, _) = LoginManagerUnderTest();
        var session = OAuthTests.Session(accessToken: "the-access", expires: DateTimeOffset.UtcNow.AddHours(1)) with { RefreshToken = "the-refresh" };
        store.TryStart(session, out _).Should().BeTrue();

        await manager.Logout();

        store.Current.Should().BeNull();
        var revokes = endpoints.Calls.Where(c => c.Path.EndsWith("/revoke")).Select(c => c.Form).ToArray();
        revokes.Should().HaveCount(2);
        revokes.Should().Contain(f => f.Contains("token=the-refresh") && f.Contains("token_type_hint=refresh_token") && f.Contains("client_id=afterburn-test"));
        revokes.Should().Contain(f => f.Contains("token=the-access") && f.Contains("token_type_hint=access_token"));
        (await manager.GetIsUserLoggedInAsync()).Should().BeFalse();
    }

    // ------------------------------------------------------------------ item 11: addresses are locked

    [Fact]
    public void AddressOverridesAreIgnoredInReleaseBuilds()
    {
        var env = new Dictionary<string, string>
        {
            [EnvironmentVariableNames.NexusModsBaseDomain] = "evil.example",
            [EnvironmentVariableNames.NexusModsUsersSubdomain] = "login",
        };
        ClientConfig.Resolve(name => env.GetValueOrDefault(name), allowOverrides: false)
            .Should().Be(("nexusmods.com", "api", "users"));

        // Even where allowed (debug builds), only plain host names.
        env[EnvironmentVariableNames.NexusModsBaseDomain] = "evil.example/steal?x=";
        ClientConfig.Resolve(name => env.GetValueOrDefault(name), allowOverrides: true).BaseDomain.Should().Be("nexusmods.com");
        env[EnvironmentVariableNames.NexusModsBaseDomain] = "staging.nexusmods.com";
        ClientConfig.Resolve(name => env.GetValueOrDefault(name), allowOverrides: true).BaseDomain.Should().Be("staging.nexusmods.com");
    }

    [Fact]
    public void ThisBuildTalksOnlyToNexusMods()
    {
        ClientConfig.OverridesAllowed.Should().BeFalse("tests run on release builds");
        ClientConfig.OAuthUrl.Should().Be(new Uri("https://users.nexusmods.com/oauth"));
        ClientConfig.GraphQlEndpoint.Should().Be(new Uri("https://api.nexusmods.com/v2/graphql"));
    }

    // ------------------------------------------------------------------ item 6: OAuth is the login method

    [Fact]
    public void WithAClientIdOAuthIsTheLoginMethod()
    {
        try
        {
            Environment.SetEnvironmentVariable(Services.UsePersonalApiKeyVariable, null);
            Services.UsePersonalApiKey(new OAuthClientOptions("afterburn")).Should().BeFalse();
            Services.UsePersonalApiKey(new OAuthClientOptions("")).Should().BeTrue("a testing build with no client ID");

            // The developer switch does nothing in release builds.
            Environment.SetEnvironmentVariable(Services.UsePersonalApiKeyVariable, "1");
            Services.UsePersonalApiKey(new OAuthClientOptions("afterburn")).Should().BeFalse();
        }
        finally
        {
            Environment.SetEnvironmentVariable(Services.UsePersonalApiKeyVariable, null);
        }
    }

    // ------------------------------------------------------------------ item 12: account details are reused

    private LoginManager ManagerWithAccount(IAuthenticatingMessageFactory factory, OAuthTokenStore? store = null) =>
        new(connection, nexusApiClient, factory, new OAuth(jobMonitor, NullLogger<OAuth>.Instance, new HttpClient(), Substitute.For<IIDGenerator>(), Substitute.For<IOSInterop>(), Client),
            store ?? OAuthTests.Store(), TimeProvider.System, NullLogger<LoginManager>.Instance);

    private static NexusMods.Abstractions.NexusWebApi.Types.UserInfo Account(string name) => new()
    {
        UserId = NexusMods.Abstractions.NexusWebApi.Types.UserId.From(1),
        Name = name,
        UserRole = NexusMods.Abstractions.NexusWebApi.Types.UserRole.Premium,
        AvatarUrl = null,
    };

    [Fact]
    public async Task AccountDetailsAreFetchedOnceNotOnEveryCheck()
    {
        var factory = Substitute.For<IAuthenticatingMessageFactory>();
        factory.IsAuthenticated().Returns(ValueTask.FromResult(true));
        factory.Verify(Arg.Any<INexusApiClient>(), Arg.Any<CancellationToken>()).Returns(_ => ValueTask.FromResult<NexusMods.Abstractions.NexusWebApi.Types.UserInfo?>(Account("Daniel")));
        using var manager = ManagerWithAccount(factory);

        for (var i = 0; i < 10; i++) (await manager.GetIsUserLoggedInAsync()).Should().BeTrue();
        manager.UserInfo!.Name.Should().Be("Daniel");
        ((ILoginManager)manager).IsPremium.Should().BeTrue();
        await factory.Received(1).Verify(Arg.Any<INexusApiClient>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AnAccountLookupThatFinishesAfterSignOutIsNotKept()
    {
        var release = new TaskCompletionSource();
        var factory = Substitute.For<IAuthenticatingMessageFactory>();
        factory.IsAuthenticated().Returns(ValueTask.FromResult(true));
        factory.Verify(Arg.Any<INexusApiClient>(), Arg.Any<CancellationToken>()).Returns(_ => new ValueTask<NexusMods.Abstractions.NexusWebApi.Types.UserInfo?>(
            release.Task.ContinueWith(_ => (NexusMods.Abstractions.NexusWebApi.Types.UserInfo?)Account("Old"))));
        using var manager = ManagerWithAccount(factory);

        var lookup = manager.GetUserInfoAsync(CancellationToken.None).AsTask();
        await Task.Delay(100);
        await manager.Logout();
        release.SetResult();

        (await lookup).Should().BeNull();
        manager.UserInfo.Should().BeNull();
    }
}
