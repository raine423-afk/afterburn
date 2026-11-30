using NexusMods.Abstractions.NexusWebApi;
using NexusMods.Abstractions.NexusWebApi.Types;
using NexusMods.MnemonicDB.Abstractions;

namespace NexusMods.Networking.NexusWebApi.Auth;

/// <summary>
/// Injects Nexus API keys into HTTP messages.
/// </summary>
public class ApiKeyMessageFactory(IConnection conn) : BaseHttpMessageFactory, IAuthenticatingMessageFactory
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

    private string ApiKey
    {
        get
        {
            // Afterburn: the key saved from the login dialog (encrypted) comes first; an old key left in the database
            // by earlier versions is only a fallback, so it can never override a newer key.
            var stored = EnvironmentApiKey;
            if (!string.IsNullOrWhiteSpace(stored)) return stored;

            var value = NexusMods.Networking.NexusWebApi.Auth.ApiKey.Get(conn.Db);
            if (!string.IsNullOrWhiteSpace(value)) return value;

            throw new Exception("No API key set");
        }
    }

    /// <inheritdoc />
    public override async ValueTask<HttpRequestMessage> Create(HttpMethod method, Uri uri)
    {
        var requestMessage = await base.Create(method, uri);
        requestMessage.Headers.Add("apikey", ApiKey);
        return requestMessage;
    }

    /// <inheritdoc />
    public override ValueTask<bool> IsAuthenticated()
    {
        var dataStoreResult = !string.IsNullOrWhiteSpace(Auth.ApiKey.Get(conn.Db));
        return ValueTask.FromResult(dataStoreResult || EnvironmentApiKey != null);
    }

    /// <summary>
    /// Sets the API key used for future requests.
    /// </summary>
    /// <param name="apiKey">The new API key set.</param>
    public async ValueTask SetApiKey(string apiKey)
    {
        // Afterburn security: keep the key encrypted outside the database. Only fall back to the database (as the
        // original app did) if the encrypted store can't be written.
        if (ApiKeyStore.Save(apiKey)) return;
        await Auth.ApiKey.Set(conn, apiKey);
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
