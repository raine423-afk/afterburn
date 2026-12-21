using System.Diagnostics;
using Microsoft.Extensions.Logging;
using NexusMods.Abstractions.Loadouts.Exceptions;
using NexusMods.Paths;
using NexusMods.Sdk;

namespace NexusMods.Games.CreationEngine.Xbox;

/// <summary>
/// Afterburn: starts an Xbox / Microsoft Store game the way the Xbox app does
/// (explorer.exe shell:AppsFolder\{family name}!{app id}), then waits until the game closes, so Afterburn knows when it
/// can look at the game folder again. Running an Xbox game's exe directly can skip Xbox sign-in and cloud saves.
/// </summary>
public static class XboxGameLauncher
{
    private static readonly TimeSpan StartTimeout = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(2);

    public static async Task Run(AbsolutePath manifestPath, AbsolutePath gameExe, string displayName, ILogger logger, CancellationToken cancellationToken)
    {
        XboxAppManifest manifest;
        try
        {
            manifest = XboxAppManifest.Parse(await File.ReadAllTextAsync(manifestPath.ToString(), cancellationToken));
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            throw new ToolFailedException(
                $"{displayName} (Xbox)", exitCode: null, output: e.Message,
                advice: $"Afterburn couldn't read {displayName}'s Xbox app details ({manifestPath.FileName}). Start the game from the Xbox app instead; your mods stay applied.",
                logFolder: null, innerException: e);
        }

        var processName = gameExe.GetFileNameWithoutExtension();
        var existing = RunningIds(processName, []);

        // Already running (started from the Xbox app, or an earlier Play): don't start a second copy, just wait for it.
        if (existing.Count > 0)
        {
            logger.LogInformation("{Game} is already running; waiting for it to close", displayName);
            while (!cancellationToken.IsCancellationRequested)
            {
                if (RunningIds(processName, []).Count == 0) break;
                await Task.Delay(PollInterval, cancellationToken);
            }

            logger.LogInformation("{Game} has closed", displayName);
            return;
        }

        BackgroundWorkPriority.RestoreNormal();
        logger.LogInformation("Starting {Game} through the Xbox app: {Target}", displayName, manifest.ShellTarget);

        using (Process.Start(new ProcessStartInfo("explorer.exe", manifest.ShellTarget) { UseShellExecute = false }))
        {
            // explorer.exe hands the request to Windows and closes straight away.
        }

        var started = await WaitForStart(processName, existing, cancellationToken);
        if (!started)
        {
            throw new ToolFailedException(
                $"{displayName} (Xbox)", exitCode: null, output: $"{processName}.exe didn't start within {StartTimeout.TotalMinutes:0} minutes.",
                advice: $"Afterburn asked Windows to start {displayName} through the Xbox app, but the game didn't open. Make sure the Xbox app is installed and you're signed in, then press Play again. You can also start the game from the Xbox app; your mods stay applied.",
                logFolder: null);
        }

        logger.LogInformation("{Game} is running; waiting for it to close", displayName);
        while (!cancellationToken.IsCancellationRequested)
        {
            if (RunningIds(processName, existing).Count == 0) break;
            await Task.Delay(PollInterval, cancellationToken);
        }

        logger.LogInformation("{Game} has closed", displayName);
    }

    /// <summary>
    /// Ids of running processes with this name, leaving out <paramref name="ignore"/>; the handles are released.
    /// </summary>
    private static HashSet<int> RunningIds(string processName, HashSet<int> ignore)
    {
        var result = new HashSet<int>();
        foreach (var process in Process.GetProcessesByName(processName))
        {
            using (process)
            {
                if (!ignore.Contains(process.Id)) result.Add(process.Id);
            }
        }

        return result;
    }

    private static async Task<bool> WaitForStart(string processName, HashSet<int> existing, CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow + StartTimeout;
        while (DateTime.UtcNow < deadline)
        {
            if (RunningIds(processName, existing).Count > 0) return true;
            await Task.Delay(PollInterval, cancellationToken);
        }

        return false;
    }
}
