using System.Runtime.InteropServices;
using System.Text;

namespace NexusMods.Networking.NexusWebApi.Auth;

/// <summary>
/// Afterburn: keeps the personal Nexus Mods API key out of environment variables.
/// <para>
/// A user environment variable can be read by every program the user runs, and every program Afterburn starts
/// (the game, mod tools) inherits it. Instead the key is stored encrypted for the current Windows user (DPAPI) in
/// %LOCALAPPDATA%\AfterburnData\nexus-api-key.bin. A key still found in NEXUS_API_KEY is imported into that file,
/// and is removed from Afterburn's own environment so programs it starts don't receive it.
/// </para>
/// </summary>
public static class ApiKeyStore
{
    /// <summary>The environment variable older setups used for the key.</summary>
    public const string EnvironmentVariable = "NEXUS_API_KEY";

    // Must match the entropy used by the Afterburn helper scripts that migrate an existing key.
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("Afterburn.NexusApiKey.v1");

    private static readonly object Gate = new();
    private static bool _loaded;
    private static string? _cached;

    /// <summary>Folder that holds the encrypted key (outside the install folder, so updates never remove it).</summary>
    public static string StorageFolder => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AfterburnData");

    /// <summary>Full path of the encrypted key file.</summary>
    public static string KeyFilePath => Path.Combine(StorageFolder, "nexus-api-key.bin");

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

            var fromFile = TryReadFile();

            if (fromEnvironment is not null && !string.Equals(fromEnvironment, fromFile, StringComparison.Ordinal))
                TryWriteFile(fromEnvironment);

            _cached = fromEnvironment ?? fromFile;

            // Programs started by Afterburn inherit its environment; make sure they never see the key.
            try { Environment.SetEnvironmentVariable(EnvironmentVariable, null); } catch { /* best effort */ }

            return _cached;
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

        if (!TryWriteFile(key))
            return (false, OperatingSystem.IsWindows()
                ? "The key is valid, but Afterburn couldn't save it. Check that your Windows user can write to %LOCALAPPDATA%\\AfterburnData."
                : "The key is valid, but Afterburn couldn't save it. Check that you can write to ~/.local/share/Afterburn.");

        lock (Gate)
        {
            _loaded = true;
            _cached = key;
        }

        return (true, "API key saved. Close Afterburn completely (check the tray icon too) and open it again to finish logging in.");
    }

    /// <summary>
    /// Afterburn: saves a key (encrypted for this Windows user) without checking it with Nexus Mods. Used by the
    /// set-api-key command, so the key is never written to the database in plain text.
    /// </summary>
    public static bool Save(string key)
    {
        var clean = Clean(key);
        if (clean is null || !TryWriteFile(clean)) return false;
        lock (Gate)
        {
            _loaded = true;
            _cached = clean;
        }
        return true;
    }

    private static (bool Success, string Message) SaveUnchecked(string key, string message)
    {
        if (!TryWriteFile(key))
            return (false, "Nexus Mods is busy right now and Afterburn couldn't save the key either. Try again in a few minutes.");
        lock (Gate)
        {
            _loaded = true;
            _cached = key;
        }
        return (true, message);
    }

    // Afterburn: on Linux / Steam Deck there is no DPAPI. The key is kept in a file only the current user can read
    // (mode 600, in a mode 700 folder), the same way other Linux apps keep tokens.
    private static string UnixKeyFolder => Path.Combine(
        Environment.GetEnvironmentVariable("XDG_DATA_HOME") is { Length: > 0 } xdg ? xdg : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share"),
        "Afterburn");

    private static string UnixKeyFilePath => Path.Combine(UnixKeyFolder, "nexus-api-key");

    private static string? TryReadFile()
    {
        if (!OperatingSystem.IsWindows())
        {
            try
            {
                if (!File.Exists(UnixKeyFilePath)) return null;
                return Clean(File.ReadAllText(UnixKeyFilePath));
            }
            catch
            {
                return null;
            }
        }

        try
        {
            if (!File.Exists(KeyFilePath)) return null;
            var plain = Unprotect(File.ReadAllBytes(KeyFilePath));
            return plain is null ? null : Clean(Encoding.UTF8.GetString(plain));
        }
        catch
        {
            return null;
        }
    }

    private static bool TryWriteFile(string key)
    {
        if (!OperatingSystem.IsWindows())
        {
            try
            {
                Directory.CreateDirectory(UnixKeyFolder);
                File.SetUnixFileMode(UnixKeyFolder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                var tmp = UnixKeyFilePath + ".tmp";
                // Create the file with owner-only permissions before any secret is written to it.
                using (var stream = new FileStream(tmp, new FileStreamOptions
                       {
                           Mode = FileMode.Create,
                           Access = FileAccess.Write,
                           UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
                       }))
                using (var writer = new StreamWriter(stream))
                {
                    writer.Write(key);
                }
                File.Move(tmp, UnixKeyFilePath, overwrite: true);
                return true;
            }
            catch
            {
                return false;
            }
        }

        try
        {
            var encrypted = Protect(Encoding.UTF8.GetBytes(key));
            if (encrypted is null) return false;
            Directory.CreateDirectory(StorageFolder);
            var tmp = KeyFilePath + ".tmp";
            File.WriteAllBytes(tmp, encrypted);
            File.Move(tmp, KeyFilePath, overwrite: true);
            return true;
        }
        catch
        {
            // Not fatal: the key is still used for this session.
            return false;
        }
    }

    // ------------------------------------------------------------------ DPAPI (current user)

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int Size;
        public IntPtr Data;
    }

    private const int CryptProtectUiForbidden = 0x1;

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptProtectData(ref DataBlob dataIn, string? description, ref DataBlob entropy,
        IntPtr reserved, IntPtr prompt, int flags, ref DataBlob dataOut);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptUnprotectData(ref DataBlob dataIn, IntPtr description, ref DataBlob entropy,
        IntPtr reserved, IntPtr prompt, int flags, ref DataBlob dataOut);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);

    private static byte[]? Protect(byte[] data) => Transform(data, protect: true);

    private static byte[]? Unprotect(byte[] data) => Transform(data, protect: false);

    private static byte[]? Transform(byte[] data, bool protect)
    {
        if (!OperatingSystem.IsWindows()) return null;

        var input = new DataBlob();
        var entropy = new DataBlob();
        var output = new DataBlob();
        try
        {
            input.Size = data.Length;
            input.Data = Marshal.AllocHGlobal(Math.Max(1, data.Length));
            Marshal.Copy(data, 0, input.Data, data.Length);

            entropy.Size = Entropy.Length;
            entropy.Data = Marshal.AllocHGlobal(Entropy.Length);
            Marshal.Copy(Entropy, 0, entropy.Data, Entropy.Length);

            var ok = protect
                ? CryptProtectData(ref input, "Afterburn Nexus Mods API key", ref entropy, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, ref output)
                : CryptUnprotectData(ref input, IntPtr.Zero, ref entropy, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, ref output);
            if (!ok || output.Data == IntPtr.Zero) return null;

            var result = new byte[output.Size];
            Marshal.Copy(output.Data, result, 0, output.Size);
            return result;
        }
        finally
        {
            if (input.Data != IntPtr.Zero)
            {
                // Don't leave the plain key lying around in freed memory.
                Marshal.Copy(new byte[input.Size], 0, input.Data, input.Size);
                Marshal.FreeHGlobal(input.Data);
            }
            if (entropy.Data != IntPtr.Zero) Marshal.FreeHGlobal(entropy.Data);
            if (output.Data != IntPtr.Zero)
            {
                // Don't leave the decrypted key lying around in memory Windows allocated for us.
                Marshal.Copy(new byte[output.Size], 0, output.Data, output.Size);
                LocalFree(output.Data);
            }
        }
    }
}
