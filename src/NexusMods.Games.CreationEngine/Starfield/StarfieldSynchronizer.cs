using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NexusMods.Abstractions.Loadouts;
using NexusMods.Sdk.Games;
using NexusMods.Sdk.Loadouts;
using NexusMods.Abstractions.Loadouts.Synchronizers;

namespace NexusMods.Games.CreationEngine.Starfield;

public class StarfieldSynchronizer : ACreationEngineSynchronizer
{
    private readonly StarfieldPluginsFile _pluginsFile;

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
                ? state with { PluginsText = StarfieldLoadOrderState.FileEncoding.GetString(File.ReadAllBytes(previous)) }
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
                var path = locations.ToAbsolutePath(StarfieldKnownPaths.PluginsFile).ToString();
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
                var tmp = path + ".afterburn-tmp";
                await File.WriteAllBytesAsync(tmp, StarfieldLoadOrderState.FileEncoding.GetBytes(text));
                File.Move(tmp, path, overwrite: true);
                result = await base.Synchronize(result, job);
                _pluginsFile.TakePendingWrite();
            }

            return result;
        }
        finally
        {
            _pluginsFile.SetSnapshot(null);
        }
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
            if (path.InFolder(new GamePath(LocationId.Preferences, "SFSE"))) return true;
            if (path.InFolder(new GamePath(LocationId.Preferences, "Data/Textures/Photos"))) return true;
        }

        return false;
    }
}
