using System.Diagnostics;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using NexusMods.Sdk.Settings;

namespace NexusMods.SingleProcess;

/// <summary>
/// A shared file that is used to synchronize the main process and client processes.
/// </summary>
public class SyncFile
{
    private readonly MultiProcessSharedArray _sharedArray;
    private readonly ILogger<SyncFile> _logger;
    private readonly string _authKeyPath;

    /// <summary>Length of the secret that clients must send before any command (Afterburn hardening).</summary>
    public const int AuthKeyLength = 32;

    /// <summary>
    /// DI constructor
    /// </summary>
    public SyncFile(ILogger<SyncFile> logger, ISettingsManager settingsManager)
    {
        var settings = settingsManager.Get<CliSettings>();
        _logger = logger;
        _logger.LogDebug("Using Sync File: {SyncFile}", settings.SyncFile);
        _sharedArray = new MultiProcessSharedArray(settings.SyncFile, itemCount: 8);
        _authKeyPath = settings.SyncFile + ".key";
    }

    /// <summary>
    /// Creates a new random secret for this session and saves it in the user's private app folder,
    /// so only programs running as this user can talk to the main process.
    /// </summary>
    public byte[] CreateAuthKey()
    {
        var key = RandomNumberGenerator.GetBytes(AuthKeyLength);
        var tmp = _authKeyPath + ".tmp";
        if (OperatingSystem.IsWindows())
        {
            File.WriteAllBytes(tmp, key);
        }
        else
        {
            // Afterburn: create the file owner-only from the start, so the secret is never readable by others,
            // not even for the moment before permissions would otherwise be changed.
            try { File.Delete(tmp); } catch { /* not there */ }
            using var stream = new FileStream(tmp, new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
            });
            stream.Write(key);
        }
        File.Move(tmp, _authKeyPath, overwrite: true);
        return key;
    }

    /// <summary>Reads the current session secret, or null if there isn't one.</summary>
    public byte[]? ReadAuthKey()
    {
        try
        {
            var key = File.ReadAllBytes(_authKeyPath);
            return key.Length == AuthKeyLength ? key : null;
        }
        catch (Exception)
        {
            return null;
        }
    }
    
    /// <summary>
    /// True if the main process is running
    /// </summary>
    public bool IsMainRunning => GetSyncInfo().Process is not null;
    
    /// <summary>
    /// Returns the current process and port that's stored in the sync file
    /// </summary>
    /// <returns></returns>
    public (Process? Process, int Port) GetSyncInfo()
    {
        var rawValue = _sharedArray.Get(0);
        var processId = (int)(rawValue >> 32);
        var port = (int) rawValue;
        
        
        _logger.LogDebug("Sync file contents: {Port}, {ProcessId}", port, processId);

        if (processId == 0) return (null, port);
        var process = GetProcessById(processId);
        return (process, port);
    }

    /// <summary>
    /// Flags this process as the main process, returns false if another process is already the main process
    /// </summary>
    public bool TrySetMain(int port)
    {
        var newProcessId = Environment.ProcessId;
        var newContents = ((ulong)newProcessId << 32) | (uint) port;


        var currentRawValue = _sharedArray.Get(0);
        var currentProcessId = (int)(currentRawValue >> 32);

        var process = GetProcessById(currentProcessId);
        if (process is not null && process.Id != newProcessId)
            return false;

        return _sharedArray.CompareAndSwap(0, currentRawValue, newContents);
    }
    
    /// <summary>
    /// Returns the process with the given id, or null if it doesn't exist
    /// </summary>
    private static Process? GetProcessById(int pid)
    {
        if (pid <= 0) return null;
        Process? process = null;
        try
        {
            process = Process.GetProcessById(pid);
            if (process.Id == 0 || process.HasExited) return Discard(process);

            // Afterburn security: the sync file keeps the process id of the last main process. If that Afterburn
            // crashed, Windows can reuse the id for any other program (Steam, the game…). Only treat the process as
            // the main Afterburn if it is the same program as us; otherwise Afterburn would refuse to start, or
            // CleanupUnresponsiveProcesses would kill an unrelated program and everything it started.
            using var current = Process.GetCurrentProcess();
            if (!string.Equals(process.ProcessName, current.ProcessName, StringComparison.OrdinalIgnoreCase))
                return Discard(process);

            return process;
        }
        catch (Exception)
        {
            return Discard(process);
        }

        static Process? Discard(Process? p)
        {
            try { p?.Dispose(); } catch { /* ignored */ }
            return null;
        }
    }
}

