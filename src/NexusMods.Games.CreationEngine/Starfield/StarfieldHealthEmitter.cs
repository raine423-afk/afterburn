using System.Collections.Frozen;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using NexusMods.Abstractions.Diagnostics;
using NexusMods.Abstractions.Diagnostics.Emitters;
using NexusMods.Abstractions.Diagnostics.References;
using NexusMods.Abstractions.Loadouts;
using NexusMods.Abstractions.Loadouts.Synchronizers;
using NexusMods.Paths;
using NexusMods.Sdk.Games;
using NexusMods.Sdk.Loadouts;

namespace NexusMods.Games.CreationEngine.Starfield;

/// <summary>
/// Afterburn: Starfield health checks (see <see cref="Diagnostics"/> numbers 3 to 7).
/// </summary>
public class StarfieldHealthEmitter : ILoadoutDiagnosticEmitter
{
    /// <summary>
    /// Folders Starfield loads loose files from (its sResourcePrefixList). Any of them in Documents\My Games\Starfield\Data
    /// hides the same folder in the install's Data entirely.
    /// </summary>
    public static readonly string[] ResourceFolders =
    [
        "textures", "meshes", "facegen", "interface", "music", "sound", "scripts", "maxheights", "vis", "grass",
        "strings", "materials", "lodsettings", "misc", "shadersfx", "planetdata", "space", "terrain", "geoexporter",
        "noise", "particles", "geometries",
    ];

    private static readonly Regex ArchiveName = new(@"^(?<plugin>.+) - (main|textures|localization|voices_[a-z]+)\.ba2$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public IAsyncEnumerable<Diagnostic> Diagnose(Loadout.ReadOnly loadout, CancellationToken cancellationToken) => AsyncEnumerable.Empty<Diagnostic>();

    public async IAsyncEnumerable<Diagnostic> Diagnose(Loadout.ReadOnly loadout, FrozenDictionary<GamePath, SyncNode> syncTree, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await Task.Yield();
        var installation = loadout.InstallationInstance;
        var locations = installation.Locations;

        // 1. sTestFile settings
        StarfieldLoadOrderState? state = null;
        try
        {
            state = StarfieldLoadOrderState.Read(locations);
        }
        catch (Exception)
        {
            // Unreadable settings are not this check's business.
        }

        if (state is { TestFilesActive: true })
            yield return Diagnostics.CreateStarfieldTestFilesIgnoreLoadOrder(string.Join(", ", state.TestFiles));

        // 2. Folders in Documents\My Games\Starfield\Data hiding mod files
        foreach (var (folder, count) in HiddenFolders(locations, syncTree))
            yield return Diagnostics.CreateStarfieldDocumentsFolderHidesMods(folder, count.ToString("N0"));

        var isXbox = installation.LocatorResult.Store == GameStore.XboxGamePass;
        var sfseReported = new HashSet<LoadoutItemGroupId>();
        var plugins = PluginNames(syncTree);
        var iniArchives = IniArchives(locations);

        foreach (var (path, node) in syncTree)
        {
            if (!node.HaveLoadout || node.SourceItemType != LoadoutSourceItemType.Loadout) continue;
            var fileName = path.FileName.ToString();

            // 3. .esp plugins from mods
            if (path.Parent == KnownPaths.Data && path.Extension == KnownCEExtensions.ESP && ModOf(loadout, node) is { } espMod)
                yield return Diagnostics.CreateStarfieldEspPlugin(espMod, fileName);

            // 4. Script extender mods on Xbox
            if (isXbox && IsScriptExtenderFile(path) && ModOf(loadout, node) is { } sfseMod && sfseReported.Add(sfseMod.DataId))
                yield return Diagnostics.CreateStarfieldScriptExtenderOnXbox(sfseMod, fileName);

            // 5. Archives Starfield won't load
            if (path.Parent == KnownPaths.Data && path.Extension == KnownCEExtensions.BA2 && !iniArchives.Contains(fileName)
                && ArchiveProblem(fileName, plugins) is { } reason && ModOf(loadout, node) is { } archiveMod)
                yield return Diagnostics.CreateStarfieldArchiveWontLoad(archiveMod, fileName, reason);
        }
    }

    /// <summary>
    /// Why a mod's archive won't load, or null when it will. Public for tests.
    /// </summary>
    public static string? ArchiveProblem(string fileName, IReadOnlySet<string> pluginNames)
    {
        if (System.IO.Path.GetFileNameWithoutExtension(fileName).EndsWith("_xbox", StringComparison.OrdinalIgnoreCase))
            return "it is an Xbox console archive.";

        var match = ArchiveName.Match(fileName);
        if (!match.Success)
            return "its name doesn't follow the pattern Starfield looks for.";

        var plugin = match.Groups["plugin"].Value;
        if (pluginNames.Contains(plugin + ".esm") || pluginNames.Contains(plugin + ".esp") || pluginNames.Contains(plugin + ".esl"))
            return null;

        return $"there is no plugin called {plugin}.esm installed for it to load with.";
    }

    private static bool IsScriptExtenderFile(GamePath path)
    {
        if (path == StarfieldKnownPaths.SFSELoader) return true;
        if (path.LocationId == LocationId.Game && path.Parent == new GamePath(LocationId.Game, "") &&
            path.FileName.ToString().StartsWith("sfse_", StringComparison.OrdinalIgnoreCase) && path.Extension == new Extension(".dll"))
            return true;
        return path.InFolder(new GamePath(LocationId.Game, "Data/SFSE/Plugins")) && path.Extension == new Extension(".dll");
    }

    private static IReadOnlySet<string> PluginNames(FrozenDictionary<GamePath, SyncNode> syncTree)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (path, node) in syncTree)
        {
            if ((node.HaveLoadout || node.HaveDisk) && path.Parent == KnownPaths.Data && KnownCEExtensions.PluginFiles.Contains(path.Extension))
                result.Add(path.FileName.ToString());
        }

        return result;
    }

    /// <summary>
    /// Archives listed in StarfieldCustom.ini's archive lists load without a plugin.
    /// </summary>
    private static IReadOnlySet<string> IniArchives(GameLocations locations)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var path = locations.ToAbsolutePath(StarfieldKnownPaths.CustomIni).ToString();
            if (!File.Exists(path)) return result;
            foreach (var raw in File.ReadAllLines(path))
            {
                var line = raw.Trim();
                var eq = line.IndexOf('=');
                if (eq <= 0 || !line.StartsWith("sResource", StringComparison.OrdinalIgnoreCase)) continue;
                foreach (var name in line[(eq + 1)..].Split(',')) result.Add(name.Trim());
            }
        }
        catch (Exception)
        {
            // Ignore unreadable settings.
        }

        return result;
    }

    private static IEnumerable<(string Folder, int Count)> HiddenFolders(GameLocations locations, FrozenDictionary<GamePath, SyncNode> syncTree)
    {
        var myGamesData = locations.ToAbsolutePath(StarfieldKnownPaths.MyGamesData);
        if (!myGamesData.DirectoryExists()) yield break;

        IEnumerable<string> dirs;
        try
        {
            dirs = Directory.EnumerateDirectories(myGamesData.ToString()).ToList();
        }
        catch (Exception)
        {
            yield break;
        }

        foreach (var dir in dirs)
        {
            var name = System.IO.Path.GetFileName(dir);
            if (!ResourceFolders.Contains(name, StringComparer.OrdinalIgnoreCase)) continue;

            bool hasFiles;
            try
            {
                hasFiles = Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories).Any();
            }
            catch (Exception)
            {
                continue;
            }

            if (!hasFiles) continue;

            var count = syncTree.Count(kv => kv.Value.HaveLoadout && kv.Value.SourceItemType == LoadoutSourceItemType.Loadout
                                             && kv.Key.LocationId == LocationId.Game
                                             && kv.Key.Path.ToString().StartsWith("Data/" + name + "/", StringComparison.OrdinalIgnoreCase));
            if (count > 0) yield return (name, count);
        }
    }

    internal static LoadoutItemGroupReference? ModOf(Loadout.ReadOnly loadout, SyncNode node)
    {
        try
        {
            var item = LoadoutItem.Load(loadout.Db, node.Loadout.EntityId);
            if (!item.IsValid() || !item.HasParent()) return null;
            return new LoadoutItemGroupReference { TxId = loadout.Db.BasisTxId, DataId = item.ParentId };
        }
        catch (Exception)
        {
            return null;
        }
    }
}
