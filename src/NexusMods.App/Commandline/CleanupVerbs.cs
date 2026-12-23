using CliWrap;
using Microsoft.Extensions.DependencyInjection;
using NexusMods.Abstractions.Cli;
using NexusMods.Abstractions.FileExtractor;
using NexusMods.Abstractions.Games;
using NexusMods.Abstractions.Loadouts;
using NexusMods.Sdk.Settings;
using NexusMods.CrossPlatform;
using NexusMods.DataModel;
using NexusMods.MnemonicDB.Abstractions;
using NexusMods.Paths;
using NexusMods.Sdk.FileExtractor;
using NexusMods.Sdk.Loadouts;
using NexusMods.Sdk.ProxyConsole;

namespace NexusMods.App.Commandline;

/// <summary>
///     These verbs are used in cleaning up unneeded data related to the application.
///     Namely, Garbage Collection tasks.
/// </summary>
internal static class CleanupVerbs
{
    // ReSharper disable once UnusedMethodReturnValue.Global
    internal static IServiceCollection AddCleanupVerbs(this IServiceCollection services) =>
        services.AddVerb(() => UninstallApp);
    
    [Verb("uninstall-app", "Uninstall the application and revert games to their original state")]
    private static async Task<int> UninstallApp(
        [Injected] IRenderer renderer,
        [Injected] IConnection conn,
        [Injected] ISettingsManager settingsManager,
        [Injected] IFileSystem fileSystem,
        [Injected] ISynchronizerService syncService)
    {

        // Step 1: Revert the managed games to their original state
        var db = conn.Db;
        var managedInstallations = Loadout.All(db)
            .Select(loadout => loadout.InstallationInstance)
            .Distinct();

        foreach (var installation in managedInstallations)
        {
            try
            {
                await syncService.UnManage(installation, false);
                await renderer.Text($"Reverted {installation.Game.DisplayName} to its original state");
            }
            catch (Exception ex)
            {
                await renderer.Error(ex, "Error reverting {0}: {1}", installation.Game.DisplayName, ex.Message);
            }
        }

        // Step 2: Delete application-specific directories
        try
        {
            /*
                Note (Sewer): There's a possibility some data may be left behind if
                the user manually modified the logging configuration to point
                their logs outside of the regular 'Logs' folder.

                Specifically, the historical logs may use Layout Renderers
                https://nlog-project.org/config/?tab=layout-renderers that
                are other than {##}. Resolving these on our end would be hard.
            */
            var dataModelSettings = settingsManager.Get<DataModelSettings>();
            var fileExtractorSettings = settingsManager.Get<FileExtractorSettings>();
            var loggingSettings = settingsManager.Get<LoggingSettings>();
            var appFiles = (AbsolutePath[])
            [
                loggingSettings.MainProcessLogFilePath.ToPath(fileSystem),
                loggingSettings.SlimProcessLogFilePath.ToPath(fileSystem),
            ];

            var appDirectories = new[]
            {
                dataModelSettings.MnemonicDBPath.ToPath(fileSystem),
                fileExtractorSettings.TempFolderLocation.ToPath(fileSystem),
                LoggingSettings.GetLogBaseFolder(OSInformation.Shared, fileSystem),

                // The DataModel folder.
                DataModelSettings.GetStandardDataModelFolder(fileSystem),

                // Local Application Data (where all app files default to).
                DataModelSettings.GetLocalApplicationDataDirectory(fileSystem),

                // Afterburn: the saved Nexus Mods API key, so no secret is left behind after uninstalling.
                fileSystem.FromUnsanitizedFullPath(System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AfterburnData")),
            }.Concat(dataModelSettings.ArchiveLocations.Select(path => path.ToPath(fileSystem)));

            // Afterburn: sign-ins kept in the system's credential store (the Linux keyring isn't a folder).
            NexusMods.Networking.NexusWebApi.Auth.CredentialStore.Default.TryDelete(NexusMods.Networking.NexusWebApi.Auth.OAuthTokenStore.CredentialName, out _);
            NexusMods.Networking.NexusWebApi.Auth.CredentialStore.Default.TryDelete(NexusMods.Networking.NexusWebApi.Auth.ApiKeyStore.CredentialName, out _);

            // Afterburn: these folders can be changed in Settings. Never delete a drive, the user's home or any of
            // its standard folders (Documents, Downloads, AppData…), only folders that are plainly Afterburn's own.
            var allDirectories = appDirectories.ToArray();
            appDirectories = allDirectories.Where(dir => IsSafeToDeleteRecursively(dir.ToString())).ToArray();
            foreach (var skipped in allDirectories.Where(dir => !IsSafeToDeleteRecursively(dir.ToString())))
                await renderer.Text($"Skipping `{skipped}`: it isn't an Afterburn-only folder, so it was left alone.");

            if (fileSystem.OS.IsUnix())
                await DeleteRemainingFilesUnix(renderer, appFiles, appDirectories);
            else
                await DeleteRemainingFilesWindows(appFiles, appDirectories);

            await renderer.Text("Application uninstalled successfully");
            return 0;
        }
        catch (Exception ex)
        {
            await renderer.Error(ex, $"Error deleting application directories: {ex.Message}");
            return -1;
        }
        finally
        {
            Environment.Exit(0);
        }
    }

    internal static bool IsSafeToDeleteRecursively(string path)
    {
        try
        {
            var full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (string.IsNullOrEmpty(full)) return false;

            // A drive or filesystem root.
            var root = Path.GetPathRoot(full)?.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) ?? string.Empty;
            if (string.Equals(full, root, StringComparison.OrdinalIgnoreCase)) return false;

            // The user's home, standard folders, and anything above them.
            var protectedFolders = new[]
            {
                Environment.SpecialFolder.UserProfile, Environment.SpecialFolder.Desktop, Environment.SpecialFolder.MyDocuments,
                Environment.SpecialFolder.MyPictures, Environment.SpecialFolder.MyMusic, Environment.SpecialFolder.MyVideos,
                Environment.SpecialFolder.ApplicationData, Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolder.CommonApplicationData,
                Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86, Environment.SpecialFolder.Windows,
                Environment.SpecialFolder.System,
            }
            .Select(Environment.GetFolderPath)
            .Append(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads"))
            .Append(Path.GetTempPath())
            .Where(static f => !string.IsNullOrEmpty(f))
            .Select(static f => Path.GetFullPath(f).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));

            foreach (var folder in protectedFolders)
            {
                if (string.Equals(full, folder, StringComparison.OrdinalIgnoreCase)) return false;
                if (folder.StartsWith(full + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) return false;
            }

            // Only folders that are, or sit inside, an Afterburn (or old NexusMods.App) folder.
            var parts = full.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return parts.Any(static part => part.Contains("Afterburn", StringComparison.OrdinalIgnoreCase)
                                            || part.Equals("NexusMods.App", StringComparison.OrdinalIgnoreCase)
                                            || part.Equals("NexusMods_App", StringComparison.OrdinalIgnoreCase));
        }
        catch
        {
            return false;
        }
    }

    private static async Task DeleteRemainingFilesUnix(IRenderer renderer, AbsolutePath[] appFiles, IEnumerable<AbsolutePath> appDirectories)
    {
        await DeleteFilesUnix(renderer, appFiles);
        await DeleteDirectoriesUnix(renderer, appDirectories);
    }
    
    private static async Task DeleteRemainingFilesWindows(AbsolutePath[] appFiles, IEnumerable<AbsolutePath> appDirectories)
    {
        // Afterburn: unpredictable names, so nothing else can prepare or swap these lists.
        var listId = Guid.NewGuid().ToString("N");
        var filesToDeletePath = Path.Combine(Path.GetTempPath(), $"afterburn-files-to-delete-{listId}.txt");
        await File.WriteAllLinesAsync(filesToDeletePath, appFiles.Select(f => f.ToString()));

        var directoriesToDeletePath = Path.Combine(Path.GetTempPath(), $"afterburn-folders-to-delete-{listId}.txt");
        await File.WriteAllLinesAsync(directoriesToDeletePath, appDirectories.Select(d => d.ToString()));

        // uninstall-helper.ps1 is beside our current EXE.
        var scriptPath = Path.Combine(AppContext.BaseDirectory, "uninstall-helper.ps1");

        // Execute the PowerShell script
        // Pass arguments as separate items so paths containing quotes or apostrophes can't change the command.
        await Cli.Wrap(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe"))
            .WithArguments(args => args
                .Add("-NoProfile")
                .Add("-ExecutionPolicy").Add("Bypass")
                .Add("-File").Add(scriptPath)
                .Add("-FilesToDeletePath").Add(filesToDeletePath)
                .Add("-DirectoriesToDeletePath").Add(directoriesToDeletePath))
            .ExecuteAsync();

        // Clean up the temporary files
        // Note: This should never be executed in practice.
        File.Delete(filesToDeletePath);
        File.Delete(directoriesToDeletePath);
    }

    private static async Task DeleteDirectoriesUnix(IRenderer renderer, IEnumerable<AbsolutePath> appDirectories)
    {
        foreach (var directory in appDirectories)
        {
            if (!directory.DirectoryExists())
                continue;

            try
            {
                directory.DeleteDirectory(recursive: true);
                await renderer.Text("Deleted directory: {0}", directory);
            }
            catch (Exception e)
            {
                await renderer.Error(e, "Failed to delete directory: {0}", directory); 
            }
        }
    }

    private static async Task DeleteFilesUnix(IRenderer renderer, AbsolutePath[] appFiles)
    {
        foreach (var appFile in appFiles)
        {
            if (!appFile.FileExists)
                continue;

            try
            {
                appFile.Delete();
                await renderer.Text("Deleted file: {0}", appFile);
            }
            catch (Exception e)
            {
                await renderer.Error(e, "Failed to delete file: {0}", appFile); 
            }
        }
    }
}
