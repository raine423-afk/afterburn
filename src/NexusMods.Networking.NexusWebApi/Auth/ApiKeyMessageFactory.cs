using NexusMods.Abstractions.NexusWebApi;
using NexusMods.Abstractions.NexusWebApi.Types;

namespace NexusMods.Networking.NexusWebApi.Auth;

/// <summary>
/// Injects Nexus API keys into HTTP messages.
/// </summary>
public class ApiKeyMessageFactory : BaseHttpMessageFactory, IAuthenticatingMessageFactory
{
    /// <summary>
    /// The name of the environment variable that contains the API key.
    /// </summary>
    public const string NexusApiKeyEnvironmentVariable = "NEXUS_API_KEY";
    
    private string? EnvironmentApiKey => ReadEnvironmentApiKey();

    /// <summary>
    /// Afterburn: returns the personal API key. It is kept encrypted for the current Windows user; a key still set in
    /// the NEXUS_API_KEY environment variable is imported once and hidden from programs Afterburn starts.
    /// See <see cref="ApiKeyStore"/>.
    /// </summary>
    public static string? ReadEnvironmentApiKey() => ApiKeyStore.Read();

    // Afterburn: the key comes only from the credential store (see ApiKeyStore). Keys earlier versions left in the
    // database are never used; LegacyCredentialCleanup deletes them.
    private string ApiKey => EnvironmentApiKey ?? throw new UnauthorizedAccessException("Not signed in to Nexus Mods (no personal API key is saved)");

    /// <inheritdoc />
    public override async ValueTask<HttpRequestMessage> Create(HttpMethod method, Uri uri)
    {
        var requestMessage = await base.Create(method, uri);
        requestMessage.Headers.Add("apikey", ApiKey);
        return requestMessage;
    }

    /// <inheritdoc />
    public override ValueTask<bool> IsAuthenticated() => ValueTask.FromResult(EnvironmentApiKey is not null);

    /// <summary>
    /// Afterburn: adds the key to a request that is about to be sent (GraphQL), or nothing when signed out.
    /// </summary>
    public override ValueTask AuthenticateAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        request.Headers.Remove("apikey");
        var key = EnvironmentApiKey;
        if (key is not null) request.Headers.Add("apikey", key);
        return ValueTask.CompletedTask;
    }

    /// <summary>
    /// Sets the API key used for future requests. Throws if it can't be stored securely (it is then not stored at all).
    /// </summary>
    /// <param name="apiKey">The new API key set.</param>
    public ValueTask SetApiKey(string apiKey)
    {
        if (!Services.SignsInWithPersonalApiKey)
            throw new InvalidOperationException("This copy of Afterburn signs in with Nexus Mods (use Log in); personal API keys aren't used.");

        if (!ApiKeyStore.Save(apiKey, out var error))
            throw new InvalidOperationException($"The API key couldn't be saved securely in {CredentialStore.Default.Description}: {error}. It was not saved anywhere else.");
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc/>
    public async ValueTask<UserInfo?> Verify(INexusApiClient nexusApiNexusApiClient, CancellationToken token)
    {
        var result = await nexusApiNexusApiClient.Validate(token);
        return new UserInfo
        {
            UserId = result.Data.UserId,
            Name = result.Data.Name,
            UserRole = result.Data.IsPremium ? UserRole.Premium : result.Data.IsSupporter ? UserRole.Supporter : UserRole.Free,
            AvatarUrl = result.Data.ProfileUrl,
        };
    }
}
