using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NexusMods.Abstractions.Loadouts;
using NexusMods.Sdk.Games;
using NexusMods.Sdk.Loadouts;
using NexusMods.Abstractions.Loadouts.Synchronizers;
using NexusMods.Sdk.Games;

namespace NexusMods.Games.CreationEngine.Starfield;

public class StarfieldSynchronizer : ACreationEngineSynchronizer
{
    private readonly StarfieldPluginsFile _pluginsFile;
    private readonly Starfield _game;

    /// <summary>
    /// Copies Afterburn keeps next to Plugins.txt: the file as it was before Afterburn first changed it, and the file as
    /// it was before the latest Apply.
    /// </summary>
    public const string OriginalBackupSuffix = ".afterburn-original";
    public const string PreviousBackupSuffix = ".afterburn-previous";

    public StarfieldSynchronizer(IServiceProvider provider, Starfield game) : this(provider, game, CreatePluginsFile(provider, game))
    {
    }

    private StarfieldSynchronizer(IServiceProvider provider, Starfield game, StarfieldPluginsFile pluginsFile) : base(provider, game, pluginsFile)
    {
        _pluginsFile = pluginsFile;
        _game = game;
    }

    private static StarfieldPluginsFile CreatePluginsFile(IServiceProvider provider, Starfield game)
    {
        var logger = provider.GetRequiredService<ILogger<StarfieldPluginsFile>>();
        // If the file is ever written without a snapshot, merge with the copy saved before the last Apply.
        return new StarfieldPluginsFile(game, logger, locations =>
        {
            var state = StarfieldLoadOrderState.Read(locations);
            var previous = locations.ToAbsolutePath(StarfieldKnownPaths.PluginsFile).ToString() + PreviousBackupSuffix;
            return File.Exists(previous)
                ? state with { PluginsText = StarfieldLoadOrderState.DecodeText(File.ReadAllBytes(previous)) }
                : state;
        });
    }

    public override async Task<Loadout.ReadOnly> Synchronize(Loadout.ReadOnly loadout, SynchronizeLoadoutJob? job = null)
    {
        var locations = loadout.InstallationInstance.Locations;
        _pluginsFile.TakePendingWrite();

        // Read the load order from disk now: Afterburn empties Plugins.txt before writing the merged version.
        try
        {
            var state = StarfieldLoadOrderState.Read(locations);
            BackUpPluginsFile(locations, state);
            _pluginsFile.SetSnapshot(state);
            if (state.TestFilesActive)
                Logger.LogWarning("sTestFile settings are set ({Files}), so Starfield ignores Plugins.txt; Afterburn leaves it unchanged", string.Join(", ", state.TestFiles));
        }
        catch (Exception e)
        {
            Logger.LogWarning(e, "Couldn't read Starfield's current load order; merging with the last saved copy instead");
        }

        // Starfield ignores mods' loose files unless StarfieldCustom.ini has the right settings.
        try
        {
            StarfieldCustomIni.Apply(locations.ToAbsolutePath(StarfieldKnownPaths.CustomIni).ToString(), Logger);
        }
        catch (Exception e)
        {
            Logger.LogWarning(e, "Couldn't update StarfieldCustom.ini; mods' loose files may not load");
        }

        try
        {
            var result = await base.Synchronize(loadout, job);

            // When the game had rewritten Plugins.txt since the last Apply, Afterburn only read it; write the merged
            // version now and apply once more so Afterburn records it.
            if (_pluginsFile.TakePendingWrite() is { } text)
            {
                try
                {
                    var path = locations.ToAbsolutePath(StarfieldKnownPaths.PluginsFile).ToString();
                    Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
                    var tmp = path + ".afterburn-tmp";
                    await File.WriteAllBytesAsync(tmp, StarfieldLoadOrderState.FileEncoding.GetBytes(text));
                    File.Move(tmp, path, overwrite: true);
                    result = await base.Synchronize(result, job);
                }
                catch (Exception e)
                {
                    // The mods were applied; only the load order update failed. The next Apply tries again.
                    Logger.LogWarning(e, "Couldn't update Starfield's Plugins.txt after applying; it will be updated on the next Apply");
                }
                finally
                {
                    _pluginsFile.TakePendingWrite();
                }
            }

            return result;
        }
        finally
        {
            _pluginsFile.SetSnapshot(null);
        }
    }

    /// <summary>
    /// Afterburn: when the game stops being managed, put StarfieldCustom.ini back the way it was (or remove it if
    /// Afterburn created it). Not done when switching loadouts: the new loadout needs the setting too.
    /// </summary>
    public override Task AfterUnmanage(GameInstallation installation)
    {
        try
        {
            StarfieldCustomIni.Restore(installation.Locations.ToAbsolutePath(StarfieldKnownPaths.CustomIni).ToString(), Logger);
        }
        catch (Exception e)
        {
            Logger.LogWarning(e, "Couldn't put StarfieldCustom.ini back the way it was");
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// Afterburn: after the game folder is put back to how it was (switching loadouts or unmanaging), drop plugins that
    /// are no longer installed from Plugins.txt.
    /// </summary>
    public override async Task ResetToOriginalGameState(GameInstallation installation, LocatorId[] locatorIds)
    {
        await base.ResetToOriginalGameState(installation, locatorIds);
        var locations = installation.Locations;

        try
        {
            RemoveMissingPlugins(locations);
        }
        catch (Exception e)
        {
            Logger.LogWarning(e, "Couldn't tidy Starfield's Plugins.txt after resetting");
        }
    }

    private void RemoveMissingPlugins(GameLocations locations)
    {
        var path = locations.ToAbsolutePath(StarfieldKnownPaths.PluginsFile).ToString();
        if (!File.Exists(path)) return;

        var text = StarfieldLoadOrderState.DecodeText(File.ReadAllBytes(path));
        var newline = text.Contains("\r\n") ? "\r\n" : "\n";
        var lines = text.Split('\n').Select(l => l.TrimEnd('\r')).ToList();
        if (lines.Count > 0 && lines[^1].Length == 0) lines.RemoveAt(lines.Count - 1);

        var kept = new List<string>(lines.Count);
        var removed = 0;
        foreach (var line in lines)
        {
            var name = line.Trim().TrimStart('*').Trim();
            if (name.Length == 0 || name.StartsWith('#'))
            {
                kept.Add(line);
                continue;
            }

            var exists = _game.PluginFolders.Any(folder => locations.ToAbsolutePath(new GamePath(folder.LocationId, folder.Path.Join(name))).FileExists);
            if (exists) kept.Add(line);
            else removed++;
        }

        if (removed == 0) return;
        var tmp = path + ".afterburn-tmp";
        File.WriteAllBytes(tmp, StarfieldLoadOrderState.FileEncoding.GetBytes(string.Join(newline, kept) + newline));
        File.Move(tmp, path, overwrite: true);
        Logger.LogInformation("Removed {Count} plugin(s) that are no longer installed from Starfield's Plugins.txt", removed);
    }

    private static void BackUpPluginsFile(GameLocations locations, StarfieldLoadOrderState state)
    {
        if (state.PluginsText is null) return;
        var path = locations.ToAbsolutePath(StarfieldKnownPaths.PluginsFile).ToString();
        if (!File.Exists(path)) return;
        if (!File.Exists(path + OriginalBackupSuffix)) File.Copy(path, path + OriginalBackupSuffix);
        File.Copy(path, path + PreviousBackupSuffix, overwrite: true);
    }

    /// <summary>
    /// Afterburn: in %LOCALAPPDATA%\Starfield only Plugins.txt matters to Afterburn (the rest is the game's caches,
    /// ContentCatalog.txt and Afterburn's own backups). In My Games, saves, script extender logs and photos are left
    /// alone, as are Afterburn's backups.
    /// </summary>
    protected override bool IsIgnoredPath(GamePath path)
    {
        if (base.IsIgnoredPath(path)) return true;
        if (path.LocationId == LocationId.AppData) return path != StarfieldKnownPaths.PluginsFile;
        var name = path.FileName.ToString();
        if (name.Contains(".afterburn-", StringComparison.OrdinalIgnoreCase)) return true;
        if (path.LocationId == LocationId.Preferences)
        {
            // The player's own settings: graphics, sound and controls (and any copies of that file), plus
            // StarfieldCustom.ini, which StarfieldCustomIni edits itself. A loadout must never bring back an old copy.
            if (IsPlayerSettingsFile(path)) return true;
            if (path.InFolder(new GamePath(LocationId.Preferences, "SFSE"))) return true;
            if (path.InFolder(new GamePath(LocationId.Preferences, "Data/Textures/Photos"))) return true;
        }

        return false;
    }

    protected override bool IsNeverManagedPath(GamePath path) => IsPlayerSettingsFile(path);

    /// <summary>
    /// StarfieldPrefs*.ini and StarfieldCustom*.ini directly in Documents\My Games\Starfield. Public for tests.
    /// </summary>
    public static bool IsPlayerSettingsFile(GamePath path)
    {
        if (path.LocationId != LocationId.Preferences || path.Parent != new GamePath(LocationId.Preferences, "")) return false;
        var name = path.FileName.ToString();
        return name.EndsWith(".ini", StringComparison.OrdinalIgnoreCase)
               && (name.StartsWith("StarfieldPrefs", StringComparison.OrdinalIgnoreCase)
                   || name.StartsWith("StarfieldCustom", StringComparison.OrdinalIgnoreCase));
    }
}
