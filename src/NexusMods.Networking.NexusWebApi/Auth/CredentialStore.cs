using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace NexusMods.Networking.NexusWebApi.Auth;

/// <summary>
/// Afterburn: where sign-in secrets (the OAuth login, a personal API key) are kept. Secrets are never stored in the
/// application database or in a plain file. If the operating system's store can't be used, the call fails and says
/// why; it never falls back to something less safe.
/// </summary>
public interface ICredentialStore
{
    /// <summary>A short description of where secrets are kept, for messages.</summary>
    string Description { get; }

    /// <summary>Reads a secret. Returns false with an error only when reading failed; a missing secret is a success with a null value.</summary>
    bool TryRead(string name, out string? secret, out string? error);

    /// <summary>Saves a secret, replacing any previous one with the same name.</summary>
    bool TryWrite(string name, string secret, out string? error);

    /// <summary>Removes a secret. Removing one that doesn't exist is a success.</summary>
    bool TryDelete(string name, out string? error);
}

/// <summary>
/// Picks the right store for this operating system.
/// </summary>
public static class CredentialStore
{
    private static ICredentialStore? _default;

    /// <summary>
    /// The store used by Afterburn: Windows' per-user encryption (DPAPI) on Windows, the Secret Service keyring
    /// (GNOME Keyring, KWallet) on Linux. Tests can replace it.
    /// </summary>
    public static ICredentialStore Default
    {
        get => _default ??= Create();
        set => _default = value;
    }

    private static ICredentialStore Create()
    {
        if (OperatingSystem.IsWindows()) return new DpapiCredentialStore();
        if (OperatingSystem.IsLinux()) return new SecretServiceCredentialStore();
        return new UnavailableCredentialStore("this operating system has no supported credential store");
    }
}

/// <summary>
/// Windows: each secret is encrypted with DPAPI for the current Windows user (only that user, on this PC, can
/// decrypt it) and kept in %LOCALAPPDATA%\AfterburnData.
/// </summary>
public sealed class DpapiCredentialStore : ICredentialStore
{
    private readonly string _folder;

    /// <summary>Constructor; <paramref name="folder"/> is for tests.</summary>
    public DpapiCredentialStore(string? folder = null)
    {
        _folder = folder ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AfterburnData");
    }

    /// <inheritdoc />
    public string Description => "Windows' encrypted storage for your user (DPAPI)";

    /// <summary>The file that holds a secret.</summary>
    public string PathOf(string name) => Path.Combine(_folder, name + ".bin");

    // The personal API key file keeps the name and entropy earlier versions used, so saved keys keep working.
    private static byte[] EntropyOf(string name) => Encoding.UTF8.GetBytes(
        name == ApiKeyStore.CredentialName ? "Afterburn.NexusApiKey.v1" : "Afterburn." + name + ".v1");

    /// <inheritdoc />
    public bool TryRead(string name, out string? secret, out string? error)
    {
        secret = null;
        error = null;
        try
        {
            var path = PathOf(name);
            if (!File.Exists(path)) return true;
            var plain = Dpapi.Unprotect(File.ReadAllBytes(path), EntropyOf(name));
            if (plain is null)
            {
                error = "the saved sign-in couldn't be decrypted for this Windows user";
                return false;
            }

            secret = Encoding.UTF8.GetString(plain);
            Array.Clear(plain);
            return true;
        }
        catch (Exception e)
        {
            error = e.Message;
            return false;
        }
    }

    /// <inheritdoc />
    public bool TryWrite(string name, string secret, out string? error)
    {
        error = null;
        try
        {
            var plain = Encoding.UTF8.GetBytes(secret);
            var encrypted = Dpapi.Protect(plain, EntropyOf(name));
            Array.Clear(plain);
            if (encrypted is null)
            {
                error = "Windows couldn't encrypt it (DPAPI)";
                return false;
            }

            Directory.CreateDirectory(_folder);
            var path = PathOf(name);
            var tmp = path + ".tmp";
            File.WriteAllBytes(tmp, encrypted);
            File.Move(tmp, path, overwrite: true);
            return true;
        }
        catch (Exception e)
        {
            error = e.Message;
            return false;
        }
    }

    /// <inheritdoc />
    public bool TryDelete(string name, out string? error)
    {
        error = null;
        try
        {
            var path = PathOf(name);
            if (File.Exists(path)) File.Delete(path);
            if (File.Exists(path + ".tmp")) File.Delete(path + ".tmp");
            return true;
        }
        catch (Exception e)
        {
            error = e.Message;
            return false;
        }
    }
}

/// <summary>
/// Linux: secrets go into the desktop's Secret Service keyring (GNOME Keyring, KWallet) through the standard
/// secret-tool program. Without a keyring, saving fails and says so.
/// </summary>
public sealed class SecretServiceCredentialStore : ICredentialStore
{
    private const string Tool = "secret-tool";

    /// <inheritdoc />
    public string Description => "your desktop's keyring (Secret Service)";

    private static string[] Attributes(string name) => ["application", "afterburn", "credential", name];

    /// <inheritdoc />
    public bool TryRead(string name, out string? secret, out string? error)
    {
        secret = null;
        var (exit, output, err) = Run(["lookup", .. Attributes(name)], stdin: null);
        if (exit == 0)
        {
            secret = output.Length == 0 ? null : output;
            error = null;
            return true;
        }

        // secret-tool lookup exits with 1 and prints nothing when there is no such secret.
        if (exit == 1 && string.IsNullOrWhiteSpace(err))
        {
            error = null;
            return true;
        }

        error = Explain(exit, err);
        return false;
    }

    /// <inheritdoc />
    public bool TryWrite(string name, string secret, out string? error)
    {
        var (exit, _, err) = Run(["store", "--label", "Afterburn: " + name, .. Attributes(name)], stdin: secret);
        error = exit == 0 ? null : Explain(exit, err);
        return exit == 0;
    }

    /// <inheritdoc />
    public bool TryDelete(string name, out string? error)
    {
        var (exit, _, err) = Run(["clear", .. Attributes(name)], stdin: null);
        // Clearing something that isn't there is fine.
        error = exit is 0 or 1 && string.IsNullOrWhiteSpace(err) ? null : Explain(exit, err);
        return error is null;
    }

    private static string Explain(int exit, string err) => exit == -1
        ? "no desktop keyring is available (install libsecret-tools and GNOME Keyring or KWallet)"
        : "the desktop keyring refused it" + (string.IsNullOrWhiteSpace(err) ? "" : ": " + err.Trim());

    private static (int Exit, string Output, string Error) Run(string[] arguments, string? stdin)
    {
        try
        {
            var start = new ProcessStartInfo(Tool)
            {
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            foreach (var argument in arguments) start.ArgumentList.Add(argument);

            using var process = Process.Start(start);
            if (process is null) return (-1, "", "");

            // Read both outputs while it runs (so neither can fill up and stall it), and give up after 30 seconds
            // (a locked keyring can sit waiting for a password prompt).
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            if (stdin is not null) process.StandardInput.Write(stdin);
            process.StandardInput.Close();

            if (!process.WaitForExit(TimeSpan.FromSeconds(30)))
            {
                try { process.Kill(entireProcessTree: true); } catch { /* already gone */ }
                return (-1, "", "the keyring didn't answer within 30 seconds (is it locked?)");
            }

            process.WaitForExit();
            return (process.ExitCode, output.Result.TrimEnd('\n'), error.Result);
        }
        catch
        {
            return (-1, "", "");
        }
    }
}

/// <summary>
/// Used where no supported credential store exists: every save fails with a clear reason.
/// </summary>
public sealed class UnavailableCredentialStore(string reason) : ICredentialStore
{
    /// <inheritdoc />
    public string Description => "no credential store (" + reason + ")";

    /// <inheritdoc />
    public bool TryRead(string name, out string? secret, out string? error)
    {
        secret = null;
        error = null;
        return true;
    }

    /// <inheritdoc />
    public bool TryWrite(string name, string secret, out string? error)
    {
        error = reason;
        return false;
    }

    /// <inheritdoc />
    public bool TryDelete(string name, out string? error)
    {
        error = null;
        return true;
    }
}

/// <summary>
/// Windows DPAPI for the current user.
/// </summary>
internal static class Dpapi
{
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

    public static byte[]? Protect(byte[] data, byte[] entropy) => Transform(data, entropy, protect: true);

    public static byte[]? Unprotect(byte[] data, byte[] entropy) => Transform(data, entropy, protect: false);

    private static byte[]? Transform(byte[] data, byte[] entropyBytes, bool protect)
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

            entropy.Size = entropyBytes.Length;
            entropy.Data = Marshal.AllocHGlobal(Math.Max(1, entropyBytes.Length));
            Marshal.Copy(entropyBytes, 0, entropy.Data, entropyBytes.Length);

            var ok = protect
                ? CryptProtectData(ref input, "Afterburn sign-in", ref entropy, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, ref output)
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
                // Don't leave the plain secret lying around in freed memory.
                Marshal.Copy(new byte[input.Size], 0, input.Data, input.Size);
                Marshal.FreeHGlobal(input.Data);
            }
            if (entropy.Data != IntPtr.Zero) Marshal.FreeHGlobal(entropy.Data);
            if (output.Data != IntPtr.Zero)
            {
                Marshal.Copy(new byte[output.Size], 0, output.Data, output.Size);
                LocalFree(output.Data);
            }
        }
    }
}
