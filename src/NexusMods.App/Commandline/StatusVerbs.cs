using System.Globalization;
using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using NexusMods.Abstractions.Cli;
using NexusMods.Sdk.ProxyConsole;

namespace NexusMods.App.Commandline;


/// <summary>
/// These verbs are used for checking the status of the Nexus Mods App.
/// </summary>
public static class StatusVerbs
{
    // ReSharper disable once UnusedMethodReturnValue.Global
    internal static IServiceCollection AddStatusVerbs(this IServiceCollection services) =>
        services.AddVerb(() => Heartbeat)
            .AddVerb(() => ShowWindow);

    public const string ShowWindowCommand = "show-window";

    /// <summary>
    /// Afterburn: asks the running Afterburn to show its window. Used when Afterburn is started a second time.
    /// </summary>
    [Verb(ShowWindowCommand, "Shows the window of the running Afterburn.")]
    private static Task<int> ShowWindow([Injected] NexusMods.Sdk.EventBus.IEventBus eventBus)
    {
        eventBus.Send(new NexusMods.CLI.CliMessages.ShowMainWindow());
        return Task.FromResult(0);
    }

    public const string HeartbeatCommand = "heartbeat";
    /// <summary>
    /// Returns the processId and the uptime of the Nexus Mods app process.
    /// </summary>
    /// <param name="renderer"></param>
    /// <returns></returns>
    [Verb(HeartbeatCommand, "Returns process uptime for Afterburn.")]
    private static async Task<int> Heartbeat([Injected] IRenderer renderer)
    {
        using var process = Process.GetCurrentProcess();

        // Afterburn: this is the "are you alive?" check another Afterburn sends before showing the window. It must
        // never fail, so it no longer uses Humanizer (whose text lookup failed here and popped up an error dialog);
        // the uptime is written in a fixed, language-independent form instead.
        var uptimeText = "unknown";
        try
        {
            var uptime = DateTime.Now - process.StartTime;
            uptimeText = FormatUptime(uptime < TimeSpan.Zero ? TimeSpan.Zero : uptime);
        }
        catch (Exception)
        {
            // StartTime can be unavailable; the process id is what matters.
        }

        await renderer.TextLine(string.Create(CultureInfo.InvariantCulture, $"ProcessId: {process.Id} Uptime: {uptimeText}"));

        return 0;
    }

    internal static string FormatUptime(TimeSpan uptime)
    {
        var days = (long)uptime.TotalDays;
        return days > 0
            ? string.Create(CultureInfo.InvariantCulture, $"{days}d {uptime.Hours}h {uptime.Minutes}m")
            : uptime.Hours > 0
                ? string.Create(CultureInfo.InvariantCulture, $"{uptime.Hours}h {uptime.Minutes}m")
                : string.Create(CultureInfo.InvariantCulture, $"{uptime.Minutes}m {uptime.Seconds}s");
    }
}
