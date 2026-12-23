using System.Collections.Frozen;
using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NexusMods.Abstractions.NexusModsLibrary;
using NexusMods.Abstractions.NexusWebApi;
using NexusMods.Abstractions.NexusWebApi.Types;
using NexusMods.Networking.NexusWebApi.Auth;
using NexusMods.Networking.NexusWebApi.UpdateFilters;
using NexusMods.Networking.NexusWebApi.V1Interop;
using NexusMods.Sdk;
using NexusMods.Sdk.NexusModsApi;
using NexusMods.Sdk.Settings;

namespace NexusMods.Networking.NexusWebApi;

/// <summary>
/// Helps with registration of services for Microsoft DI container.
/// </summary>
public static class Services
{
    /// <summary>The environment variable a developer can set to 1 to sign in with a personal API key instead of OAuth.</summary>
    public const string UsePersonalApiKeyVariable = "AFTERBURN_USE_PERSONAL_API_KEY";

    /// <summary>
    /// Afterburn: true when this copy signs in with a personal API key: when it has no OAuth client ID (testing builds),
    /// or when a developer set <see cref="UsePersonalApiKeyVariable"/> to 1 in a debug build (ignored in release builds).
    /// </summary>
    public static bool UsePersonalApiKey(OAuthClientOptions client) =>
        !client.IsConfigured || (ClientConfig.OverridesAllowed && Environment.GetEnvironmentVariable(UsePersonalApiKeyVariable) == "1");

    /// <summary>
    /// Afterburn: the connection used for the token, refresh and revoke requests.
    /// </summary>
    internal static HttpClient CreateSignInHttpClient()
    {
        var http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(30) };
        http.DefaultRequestHeaders.UserAgent.Add(ApplicationConstants.UserAgent);
        http.DefaultRequestHeaders.Add(BaseHttpMessageFactory.HeaderApplicationName, ApplicationConstants.UserAgent.ApplicationName);
        http.DefaultRequestHeaders.Add(BaseHttpMessageFactory.HeaderApplicationVersion, ApplicationConstants.UserAgent.ApplicationVersion);
        return http;
    }

    /// <summary>
    /// Afterburn: true when this copy of Afterburn signs in with a personal API key rather than with Nexus Mods (OAuth).
    /// </summary>
    public static bool SignsInWithPersonalApiKey => UsePersonalApiKey(OAuthClientOptions.Afterburn);

    /// <summary>
    /// Adds the Nexus Web API to your DI Container's service collection.
    /// </summary>
    public static IServiceCollection AddNexusWebApi(this IServiceCollection collection, bool? apiKeyAuth = null)
    {
        collection.AddLoginVerbs();

        // Afterburn: with an OAuth client ID, signing in with Nexus Mods (OAuth) is the login method. A personal API key
        // is used only by builds that have no client ID yet (testing builds), or when a developer explicitly asks for
        // it with AFTERBURN_USE_PERSONAL_API_KEY=1 in a debug build. A saved key never takes priority over OAuth.
        apiKeyAuth ??= UsePersonalApiKey(OAuthClientOptions.Afterburn);

        if (apiKeyAuth!.Value)
        {
            collection
                .AddSingleton<ApiKeyMessageFactory>()
                .AddSingleton<IHttpMessageFactory>(s => s.GetRequiredService<ApiKeyMessageFactory>())
                .AddSingleton<IAuthenticatingMessageFactory>(s => s.GetRequiredService<ApiKeyMessageFactory>());
        }
        else
        {
            // Registered on its own too, so the nexus-api-key command can say that keys aren't used in this build.
            collection.AddSingleton<ApiKeyMessageFactory>();
            collection
                .AddSingleton<OAuth2MessageFactory>()
                .AddSingleton<IHttpMessageFactory>(s => s.GetRequiredService<OAuth2MessageFactory>())
                .AddSingleton<IAuthenticatingMessageFactory>(s => s.GetRequiredService<OAuth2MessageFactory>());
        }
        collection.AddSingleton(OAuthClientOptions.Afterburn);
        collection.AddSingleton<ICredentialStore>(_ => CredentialStore.Default);
        collection.AddSingleton<OAuthTokenStore>(s => new OAuthTokenStore(
            s.GetRequiredService<OAuthClientOptions>(),
            s.GetRequiredService<ILogger<OAuthTokenStore>>(),
            s.GetRequiredService<ICredentialStore>()));
        collection.AddHostedService<LegacyCredentialCleanup>();
        collection.AddSettings<NxmLinkSettings>();
        collection.AddTransient<NexusAuthenticationHandler>();
        collection.AddSingleton<OAuth>(s => new OAuth(
            s.GetRequiredService<NexusMods.Sdk.Jobs.IJobMonitor>(),
            s.GetRequiredService<ILogger<OAuth>>(),
            // Afterburn: sign-in requests get their own connection: no automatic retries (a retried token request
            // could spend a one-time code or refresh token twice and sign the user out) and no redirects.
            CreateSignInHttpClient(),
            s.GetRequiredService<IIDGenerator>(),
            s.GetRequiredService<IOSInterop>(),
            s.GetRequiredService<OAuthClientOptions>()));
        collection.AddSingleton<IIDGenerator, IDGenerator>();

        // Old sign-in records in the database are only kept registered so LegacyCredentialCleanup can delete them.
        collection.AddJWTTokenModel();
        collection.AddApiKeyModel();
        collection.AddSingleton(TimeProvider.System);
        collection.AddIgnoreFileUpdateModel();

        collection.AddGameDomainToGameIdMappingModel();
        collection.AddSingleton<GameDomainToGameIdMappingCache>();
        collection.AddSingleton<IGameDomainToGameIdMappingCache>(serviceProvider =>
        {
            var logger = serviceProvider.GetRequiredService<ILogger<LocalMappingCache>>();

            var didParse = LocalMappingCache.TryParseJsonFile(logger, out var gameIdToDomain, out var gameDomainToId);
            Debug.Assert(didParse);

            if (!didParse) logger.LogWarning("Failed to parse local mapping cache data, all mapping requests will be handled by the fallback cache");
            else
            {
                Debug.Assert(gameIdToDomain is not null && gameDomainToId is not null);
                logger.LogInformation("Loaded local mapping cache data with {Count} entries", gameDomainToId?.Count ?? 0);
            }

            var fallbackCache = serviceProvider.GetRequiredService<GameDomainToGameIdMappingCache>();
            return new LocalMappingCache(logger, gameIdToDomain ?? FrozenDictionary<NexusModsGameId, GameDomain>.Empty, gameDomainToId ?? FrozenDictionary<GameDomain, NexusModsGameId>.Empty, fallbackCache);
        });

        collection
            .AddNexusModsLibraryModels()
            .AddSingleton<IGraphQlClient, GraphQlClient>()
            .AddSingleton<NexusApiRateLimitTracker>()
            .AddSingleton<NexusModsLibrary>()
            .AddAllSingleton<ILoginManager, LoginManager>()
            .AddAllSingleton<INexusApiClient, NexusApiClient>()
            .AddSingleton<IModUpdateFilterService, ModUpdateFilterService>()
            .AddAllSingleton<IModUpdateService, ModUpdateService>()
            .AddHostedService<HandlerRegistration>()
            .AddNexusApiVerbs();

        collection
            .AddNexusGraphQLClient()
            .ConfigureHttpClient((_, httpClient) =>
            {
                httpClient.BaseAddress = ClientConfig.GraphQlEndpoint;
                httpClient.DefaultRequestHeaders.UserAgent.Add(ApplicationConstants.UserAgent);

                httpClient.DefaultRequestHeaders.Add(BaseHttpMessageFactory.HeaderApplicationName, ApplicationConstants.UserAgent.ApplicationName);
                httpClient.DefaultRequestHeaders.Add(BaseHttpMessageFactory.HeaderApplicationVersion, ApplicationConstants.UserAgent.ApplicationVersion);
                // Afterburn: no sign-in here. NexusAuthenticationHandler adds the current one to each request.
            }, builder => builder
                // The sign-in is added per request, and is never sent on to another site by a redirect.
                .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false })
                .AddHttpMessageHandler<NexusAuthenticationHandler>());

        return collection;
    }
}
