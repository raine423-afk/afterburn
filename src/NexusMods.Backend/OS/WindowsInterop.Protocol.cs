using System.Runtime.Versioning;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;

namespace NexusMods.Backend.OS;

internal partial class WindowsInterop
{
    [SupportedOSPlatformGuard("windows")]
    private bool IsWindows() => _os.IsWindows;

    public ValueTask RegisterUriSchemeHandler(string scheme, bool setAsDefaultHandler = true, CancellationToken cancellationToken = default)
    {
        if (!IsWindows()) return ValueTask.CompletedTask;

        // NOTE(erri120): See this comment for an in-depth guide on protocol handlers:
        // https://github.com/Nexus-Mods/NexusMods.App/pull/1691#issuecomment-2194418849
        // We've decided use the same method that Vortex and MO2 use, which is using a
        // generic ProgID. This means we're always overwriting the existing values.

        try
        {
            SetAsDefaultHandler(scheme);
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Exception while updating registry to register protocol handler for `{Scheme}`", scheme);
        }

        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask<string?> GetOtherUriSchemeHandler(string scheme, CancellationToken cancellationToken = default)
    {
        if (!IsWindows()) return ValueTask.FromResult<string?>(null);
        try
        {
            // The merged view (per-user over machine-wide), as Windows uses it when a link is opened.
            using var key = Registry.ClassesRoot.OpenSubKey($@"{scheme}\shell\open\command");
            if (key?.GetValue("") is not string command || string.IsNullOrWhiteSpace(command)) return ValueTask.FromResult<string?>(null);

            var executable = GetRunningExecutablePath(out _).ToNativeSeparators(_fileSystem.OS);
            if (command.Contains(executable, StringComparison.OrdinalIgnoreCase)) return ValueTask.FromResult<string?>(null);

            // Show just the program, not the whole command line.
            var program = command.TrimStart().StartsWith('"')
                ? command.TrimStart()[1..].Split('"')[0]
                : command.Trim().Split(' ')[0];
            return ValueTask.FromResult<string?>(program);
        }
        catch (Exception e)
        {
            _logger.LogDebug(e, "Couldn't check which program opens `{Scheme}` links", scheme);
            return ValueTask.FromResult<string?>(null);
        }
    }

    private static string CreateProgId(string uriScheme) => $"Afterburn.{uriScheme}";

    [SupportedOSPlatform("windows")]
    private void RegisterApplication(string uriScheme)
    {
        // https://learn.microsoft.com/en-us/windows/win32/shell/default-programs

        const string capabilitiesPath = @"SOFTWARE\Afterburn\Capabilities";

        using var key = Registry.CurrentUser.CreateSubKey(capabilitiesPath);
        key.SetValue("ApplicationName", "Afterburn");
        key.SetValue("ApplicationDescription", "Mod Manager for your games");

        using var urlAssociationsKey = key.CreateSubKey("UrlAssociations");
        urlAssociationsKey.SetValue(uriScheme, CreateProgId(uriScheme));

        using var registeredApplicationsKey = Registry.CurrentUser.CreateSubKey(@"SOFTWARE\RegisteredApplications");
        registeredApplicationsKey.SetValue("Afterburn", capabilitiesPath);

        CreateProgIdClass(CreateProgId(uriScheme), $"Afterburn {uriScheme.ToUpperInvariant()} Handler", isProtocolHandler: false);
    }

    [SupportedOSPlatform("windows")]
    private void CreateProgIdClass(string progId, string name, bool isProtocolHandler)
    {
        // https://learn.microsoft.com/en-us/previous-versions/windows/internet-explorer/ie-developer/platform-apis/aa767914(v=vs.85)

        using var key = Registry.CurrentUser.CreateSubKey(@$"SOFTWARE\Classes\{progId}");
        key.SetValue("", name);
        if (isProtocolHandler) key.SetValue("URL Protocol", "");

        using var commandKey = key.CreateSubKey(@"shell\open\command");

        var executable = GetRunningExecutablePath(out _);
        commandKey.SetValue("", $"\"{executable.ToNativeSeparators(_fileSystem.OS)}\" \"%1\"");

        // NOTE(erri120): can't set the working directory for generic protocol handlers
        // due to possible issues with Vortex/MO2.
        if (!isProtocolHandler) commandKey.SetValue("WorkingDirectory", $"\"{executable.Parent.ToNativeSeparators(_fileSystem.OS)}\"");
    }

    [SupportedOSPlatform("windows")]
    private void SetAsDefaultHandler(string uriScheme)
    {
        CreateProgIdClass(uriScheme, $"Afterburn {uriScheme.ToUpperInvariant()} Handler", isProtocolHandler: true);
    }
}
