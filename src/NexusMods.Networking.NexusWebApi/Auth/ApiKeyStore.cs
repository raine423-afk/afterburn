using System.Runtime.InteropServices;
using System.Text;

namespace NexusMods.Networking.NexusWebApi.Auth;

/// <summary>
/// Afterburn: keeps the personal Nexus Mods API key out of environment variables and out of the database.
/// <para>
/// A user environment variable can be read by every program the user runs, and every program Afterburn starts
/// (the game, mod tools) inherits it. Instead the key is kept in the operating system's credential store (see
/// <see cref="CredentialStore"/>): encrypted for the current Windows user (DPAPI) on Windows, the desktop keyring on
/// Linux. A key still found in NEXUS_API_KEY is imported into that store, and is removed from Afterburn's own
/// environment so programs it starts don't receive it. If the key can't be stored securely, saving fails and says
/// why; it is never written anywhere less safe.
/// </para>
/// </summary>
public static class ApiKeyStore
{
    /// <summary>The environment variable older setups used for the key.</summary>
    public const string EnvironmentVariable = "NEXUS_API_KEY";

    /// <summary>Name of the secret in the credential store (also the old Windows file name, so saved keys keep working).</summary>
    public const string CredentialName = "nexus-api-key";

    private static readonly object Gate = new();
    private static bool _loaded;
    private static string? _cached;

    /// <summary>The last problem reading or saving the key, for messages; null when there was none.</summary>
    public static string? LastError { get; private set; }

    /// <summary>
    /// Returns the API key, or null if none is configured.
    /// </summary>
    public static string? Read()
    {
        lock (Gate)
        {
            if (_loaded) return _cached;
            _loaded = true;

            var fromEnvironment = Clean(Environment.GetEnvironmentVariable(EnvironmentVariable));
            if (fromEnvironment is null && OperatingSystem.IsWindows())
                fromEnvironment = Clean(Environment.GetEnvironmentVariable(EnvironmentVariable, EnvironmentVariableTarget.User));

            var fromStore = TryReadStore() ?? MigrateLegacyUnixFile();

            if (fromEnvironment is not null && !string.Equals(fromEnvironment, fromStore, StringComparison.Ordinal))
                TryWriteStore(fromEnvironment);

            _cached = fromEnvironment ?? fromStore;

            // Programs started by Afterburn inherit its environment; make sure they never see the key.
            try { Environment.SetEnvironmentVariable(EnvironmentVariable, null); } catch { /* best effort */ }

            return _cached;
        }
    }

    /// <summary>
    /// Afterburn: signs out in personal-key mode. Removes the saved key from the credential store and from this
    /// session, so no further request carries it. Returns false with a reason if the saved copy couldn't be removed
    /// (the key is still forgotten for this session).
    /// </summary>
    public static bool Delete(out string? error)
    {
        lock (Gate)
        {
            _loaded = true;
            _cached = null;
            try { Environment.SetEnvironmentVariable(EnvironmentVariable, null); } catch { /* best effort */ }

            var ok = CredentialStore.Default.TryDelete(CredentialName, out error);
            try
            {
                if (File.Exists(LegacyUnixKeyFilePath)) File.Delete(LegacyUnixKeyFilePath);
            }
            catch (Exception e)
            {
                ok = false;
                error ??= e.Message;
            }

            if (OperatingSystem.IsWindows() && Environment.GetEnvironmentVariable(EnvironmentVariable, EnvironmentVariableTarget.User) is not null)
            {
                // A key still set in the user's environment would come straight back on the next start.
                try { Environment.SetEnvironmentVariable(EnvironmentVariable, null, EnvironmentVariableTarget.User); }
                catch (Exception e)
                {
                    ok = false;
                    error ??= "the NEXUS_API_KEY environment variable couldn't be removed: " + e.Message;
                }
            }

            LastError = ok ? null : error;
            return ok;
        }
    }

    /// <summary>Forgets the cached key, so the next <see cref="Read"/> reads the store again. For tests.</summary>
    internal static void ResetForTests()
    {
        lock (Gate)
        {
            _loaded = false;
            _cached = null;
            LastError = null;
        }
    }

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    /// <summary>
    /// Checks a personal API key with Nexus Mods and, if it is accepted, saves it (encrypted for this Windows user).
    /// Returns whether it worked and a message for the user. The key only takes effect the next time Afterburn starts.
    /// </summary>
    public static async Task<(bool Success, string Message)> ValidateAndSaveAsync(string? candidate, CancellationToken cancellationToken = default)
    {
        var key = Clean(candidate);
        if (key is null || key.Length < 20 || key.Length > 400 || !key.All(static c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '=' or '+' or '/' or '.'))
            return (false, "Copy your Personal API Key from nexusmods.com/users/myaccount?tab=api first, then click this button again.");

        try
        {
            // Afterburn security: the key travels in a custom header, which .NET keeps when following a redirect, even to
            // another site. Never follow redirects here; Nexus answers this endpoint directly.
            using var handler = new HttpClientHandler { AllowAutoRedirect = false };
            using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(20) };
            using var request = new HttpRequestMessage(HttpMethod.Get, ClientConfig.LegacyApiEndpoint + "/users/validate.json");
            request.Headers.Add("apikey", key);
            request.Headers.Add(BaseHttpMessageFactory.HeaderApplicationName, NexusMods.Sdk.ApplicationConstants.UserAgent.ApplicationName);
            request.Headers.Add(BaseHttpMessageFactory.HeaderApplicationVersion, NexusMods.Sdk.ApplicationConstants.UserAgent.ApplicationVersion);
            using var response = await http.SendAsync(request, cancellationToken);

            if (response.StatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden)
                return (false, "Nexus Mods didn't accept that key. Copy it again from your API page and try again.");
            if ((int)response.StatusCode is >= 300 and < 400)
                return (false, $"Nexus Mods answered with an unexpected redirect (error {(int)response.StatusCode}), so the key wasn't sent anywhere else. Try again in a few minutes.");
            if (!response.IsSuccessStatusCode)
            {
                // Afterburn: Nexus is busy (e.g. 429 after a big collection download) and can't say whether the
                // key is right. Save it anyway; Afterburn checks it again by itself until Nexus answers, and says
                // so if the key turns out to be wrong.
                if ((int)response.StatusCode == 429 || (int)response.StatusCode >= 500)
                    return SaveUnchecked(key, $"Nexus Mods is busy right now (error {(int)response.StatusCode}), so the key couldn't be checked yet. It has been saved: close Afterburn and open it again, and it will log in by itself as soon as Nexus Mods answers (this can take a few minutes).");
                return (false, $"Nexus Mods couldn't check the key right now (error {(int)response.StatusCode}). Try again in a few minutes.");
            }
        }
        catch (Exception e) when (e is TaskCanceledException or HttpRequestException)
        {
            // Timed out or no answer: same as busy.
            return SaveUnchecked(key, "Nexus Mods didn't answer in time, so the key couldn't be checked yet. It has been saved: close Afterburn and open it again, and it will log in by itself as soon as Nexus Mods answers.");
        }
        catch (Exception)
        {
            return (false, "Couldn't reach Nexus Mods to check the key. Check your internet connection and try again.");
        }

        if (!TryWriteStore(key))
            return (false, $"The key is valid, but Afterburn couldn't save it securely in {CredentialStore.Default.Description} ({LastError}). It was not saved anywhere else.");

        lock (Gate)
        {
            _loaded = true;
            _cached = key;
        }

        return (true, "API key saved. Close Afterburn completely (check the tray icon too) and open it again to finish logging in.");
    }

    /// <summary>
    /// Afterburn: saves a key in the credential store without checking it with Nexus Mods (the set-api-key command).
    /// Returns false with a reason if it couldn't be stored securely; it is then not stored anywhere.
    /// </summary>
    public static bool Save(string key, out string? error)
    {
        var clean = Clean(key);
        if (clean is null)
        {
            error = "the key is empty";
            return false;
        }

        if (!TryWriteStore(clean))
        {
            error = LastError;
            return false;
        }

        lock (Gate)
        {
            _loaded = true;
            _cached = clean;
        }

        error = null;
        return true;
    }

    private static (bool Success, string Message) SaveUnchecked(string key, string message)
    {
        if (!TryWriteStore(key))
            return (false, $"Nexus Mods is busy right now, and Afterburn couldn't save the key securely in {CredentialStore.Default.Description} either ({LastError}). It was not saved anywhere else. Try again in a few minutes.");
        lock (Gate)
        {
            _loaded = true;
            _cached = key;
        }
        return (true, message);
    }

    private static string? TryReadStore()
    {
        if (CredentialStore.Default.TryRead(CredentialName, out var secret, out var error)) return Clean(secret);
        LastError = error;
        return null;
    }

    private static bool TryWriteStore(string key)
    {
        if (CredentialStore.Default.TryWrite(CredentialName, key, out var error))
        {
            LastError = null;
            return true;
        }

        LastError = error;
        return false;
    }

    // Afterburn 1.4 and older kept the key on Linux in a file only the user could read. Move it into the desktop
    // keyring; if there is no keyring, it keeps working from that file (it is not copied anywhere else) and a
    // warning says so.
    private static string LegacyUnixKeyFilePath => Path.Combine(
        Environment.GetEnvironmentVariable("XDG_DATA_HOME") is { Length: > 0 } xdg ? xdg : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share"),
        "Afterburn", "nexus-api-key");

    private static string? MigrateLegacyUnixFile()
    {
        if (OperatingSystem.IsWindows()) return null;
        try
        {
            if (!File.Exists(LegacyUnixKeyFilePath)) return null;
            var key = Clean(File.ReadAllText(LegacyUnixKeyFilePath));
            if (key is null) return null;
            if (TryWriteStore(key)) File.Delete(LegacyUnixKeyFilePath);
            return key;
        }
        catch
        {
            return null;
        }
    }
}
