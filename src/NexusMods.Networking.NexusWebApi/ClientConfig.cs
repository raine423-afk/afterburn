using NexusMods.Sdk;

namespace NexusMods.Networking.NexusWebApi;

internal static class ClientConfig
{
    internal const string DefaultBaseDomain = "nexusmods.com";
    internal const string DefaultApiSubdomain = "api";
    internal const string DefaultUsersSubdomain = "users";

    static ClientConfig()
    {
        // Afterburn: the address overrides are for developers testing against a Nexus Mods staging site. In normal
        // (release) builds they are ignored, so a stray environment variable can never send sign-ins anywhere but
        // nexusmods.com.
        var (baseDomain, apiSubdomain, usersSubdomain) = Resolve(
            static name => EnvironmentVariables.TryGetString(name, out var value) ? value : null,
            allowOverrides: OverridesAllowed);

        BaseUrl = new Uri($"https://{baseDomain}");
        ApiUrl = new Uri($"https://{apiSubdomain}.{baseDomain}");
        UsersUrl = new Uri($"https://{usersSubdomain}.{baseDomain}");
        LegacyApiEndpoint = new Uri($"https://{apiSubdomain}.{baseDomain}/v1");
        GraphQlEndpoint = new Uri($"https://{apiSubdomain}.{baseDomain}/v2/graphql");
        OAuthUrl = new Uri($"{UsersUrl}oauth");
    }

    /// <summary>
    /// True only in builds compiled for debugging. (Not ApplicationConstants.IsDebug: that can be switched on with an
    /// environment variable, which would defeat the point.)
    /// </summary>
    internal const bool OverridesAllowed =
#if DEBUG
        true;
#else
        false;
#endif

    /// <summary>
    /// Afterburn: works out the Nexus Mods addresses. Overrides are only used when <paramref name="allowOverrides"/>
    /// (debug builds), and even then only plain host names (letters, digits, dots and dashes), so a value can't add a
    /// path, a port or another scheme.
    /// </summary>
    internal static (string BaseDomain, string ApiSubdomain, string UsersSubdomain) Resolve(Func<string, string?> read, bool allowOverrides)
    {
        if (!allowOverrides) return (DefaultBaseDomain, DefaultApiSubdomain, DefaultUsersSubdomain);

        return (
            Pick(read(EnvironmentVariableNames.NexusModsBaseDomain), DefaultBaseDomain),
            Pick(read(EnvironmentVariableNames.NexusModsApiSubdomain), DefaultApiSubdomain),
            Pick(read(EnvironmentVariableNames.NexusModsUsersSubdomain), DefaultUsersSubdomain));
    }

    private static string Pick(string? value, string fallback)
    {
        if (string.IsNullOrWhiteSpace(value)) return fallback;
        var trimmed = value.Trim();
        var valid = trimmed.Length <= 253
                    && trimmed.All(static c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-')
                    && !trimmed.StartsWith('.') && !trimmed.EndsWith('.') && !trimmed.StartsWith('-');
        return valid ? trimmed : fallback;
    }

    public static readonly Uri BaseUrl;
    public static readonly Uri ApiUrl;
    public static readonly Uri UsersUrl;
    public static readonly Uri LegacyApiEndpoint;
    public static readonly Uri GraphQlEndpoint;
    public static readonly Uri OAuthUrl;
}
