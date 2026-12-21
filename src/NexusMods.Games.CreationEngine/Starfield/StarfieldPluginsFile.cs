using Microsoft.Extensions.Logging;
using Mutagen.Bethesda.Plugins;
using Mutagen.Bethesda.Plugins.Records;
using Mutagen.Bethesda.Starfield;
using NexusMods.Abstractions.Loadouts;
using NexusMods.Abstractions.Loadouts.Synchronizers;
using NexusMods.Abstractions.Loadouts.Synchronizers.Rules;
using NexusMods.Hashing.xxHash3;
using NexusMods.MnemonicDB.Abstractions;
using NexusMods.Paths;
using NexusMods.Sdk.Games;
using NexusMods.Sdk.Loadouts;

namespace NexusMods.Games.CreationEngine.Starfield;

/// <summary>
/// Afterburn: writes Starfield's Plugins.txt by merging with the file that is already there, so plugins switched off
/// in the game (including Creations) stay off and keep their place. Rules from LOOT's libloadorder, Vortex and MO2:
/// <list type="bullet">
/// <item>Built-in plugins, Starfield.ccc plugins, blueprint-flagged plugins and BlueprintShips-* files are never
/// listed (the game loads them itself and removes them from the file).</item>
/// <item>New plugins from mods are added switched on.</item>
/// <item>Masters come before the plugins that need them, and master files before non-master files.</item>
/// <item>When sTestFile settings are present the game ignores Plugins.txt, so the file is left exactly as it is.</item>
/// <item>Windows-1252 text with CRLF line endings.</item>
/// </list>
/// </summary>
public class StarfieldPluginsFile : IIntrinsicFile
{
    private readonly Starfield _game;
    private readonly ILogger _logger;
    private readonly Func<GameLocations, StarfieldLoadOrderState> _fallbackState;
    private StarfieldLoadOrderState? _snapshot;

    public const string Header = "# This file is used by Starfield to keep track of your downloaded content.";
    public const string Header2 = "# Managed by Afterburn.";

    public StarfieldPluginsFile(Starfield game, ILogger logger, Func<GameLocations, StarfieldLoadOrderState>? fallbackState = null)
    {
        _game = game;
        _logger = logger;
        _fallbackState = fallbackState ?? (_ => StarfieldLoadOrderState.Empty);
    }

    public GamePath Path => StarfieldKnownPaths.PluginsFile;

    private string? _pendingWrite;

    /// <summary>
    /// Set just before Apply with what is on disk, because Afterburn empties the file before calling <see cref="Write"/>.
    /// Cleared again after Apply, so an old copy is never reused.
    /// </summary>
    public void SetSnapshot(StarfieldLoadOrderState? state) => _snapshot = state;

    public async Task Write(Stream stream, Loadout.ReadOnly loadout, Dictionary<GamePath, SyncNode> syncTree)
    {
        _locations = loadout.InstallationInstance.Locations;
        var state = _snapshot ?? _fallbackState(loadout.InstallationInstance.Locations);
        var text = await BuildFor(state, syncTree);
        var bytes = StarfieldLoadOrderState.FileEncoding.GetBytes(text);
        await stream.WriteAsync(bytes);
        await stream.FlushAsync();
    }

    /// <summary>
    /// Afterburn calls this instead of <see cref="Write"/> when the file on disk changed since its last Apply, which
    /// happens every time Starfield starts (the game rewrites the file). The merged version is worked out here and
    /// written afterwards by <see cref="StarfieldSynchronizer"/>, so new mods are switched on in the same Apply.
    /// </summary>
    public async Task Ingest(Stream stream, Loadout.ReadOnly loadout, Dictionary<GamePath, SyncNode> syncTree, ITransaction tx)
    {
        using var ms = new MemoryStream();
        await stream.CopyToAsync(ms);
        var onDisk = StarfieldLoadOrderState.DecodeText(ms.ToArray());

        _locations = loadout.InstallationInstance.Locations;
        var state = (_snapshot ?? _fallbackState(loadout.InstallationInstance.Locations)) with { PluginsText = onDisk };
        var text = await BuildFor(state, syncTree);
        _pendingWrite = text == onDisk ? null : text;
    }

    /// <summary>
    /// The merged text worked out in <see cref="Ingest"/> that still has to be written, if any.
    /// </summary>
    public string? TakePendingWrite()
    {
        var text = _pendingWrite;
        _pendingWrite = null;
        return text;
    }

    private async Task<string> BuildFor(StarfieldLoadOrderState state, Dictionary<GamePath, SyncNode> syncTree)
    {
        var plugins = await CollectPlugins(syncTree, _locations);
        return BuildText(state, plugins, _logger);
    }

    /// <summary>
    /// A plugin Afterburn sees on disk or in the loadout.
    /// </summary>
    public sealed record PluginInfo(string FileName, IMod? Header, bool InInstallData);

    private GameLocations? _locations;

    private async Task<Dictionary<string, PluginInfo>> CollectPlugins(Dictionary<GamePath, SyncNode> syncTree, GameLocations? locations)
    {
        var result = new Dictionary<string, PluginInfo>(StringComparer.OrdinalIgnoreCase);
        // The install's Data folder first, then My Games\Data, whose copy wins when both exist.
        foreach (var folder in _game.PluginFolders)
        {
            foreach (var (path, node) in syncTree)
            {
                if (path.Parent != folder || !KnownCEExtensions.PluginFiles.Contains(path.Extension)) continue;
                // Listed when it will be on disk after this Apply: from the loadout, or already on disk and kept (a
                // Creation the game downloaded since the last Apply is picked up by this Apply, not deleted).
                if (!WillBeOnDisk(node)) continue;

                var name = path.FileName.ToString();
                IMod? header = null;
                // The game's own plugins are never listed, so there's no need to read them (Starfield.esm is huge).
                if (Starfield.IsImplicitPlugin(name))
                {
                    result[name] = new PluginInfo(name, null, folder == KnownPaths.Data);
                    continue;
                }

                try
                {
                    header = await _game.ParsePlugin(PickHash(node), path.FileName);
                }
                catch (Exception)
                {
                    // Not in Afterburn's file store (e.g. a Creation the game installed); read it from disk below.
                }

                if (header is null && locations is not null)
                {
                    try
                    {
                        var file = locations.Value.ToAbsolutePath(path);
                        if (file.FileExists)
                        {
                            await using var stream = File.OpenRead(file.ToString());
                            header = Starfield.ParsePluginHeader(stream, ModKey.FromFileName(name));
                        }
                    }
                    catch (Exception e)
                    {
                        _logger.LogWarning(e, "Couldn't read the plugin `{Path}`; it is listed without checking its masters", path);
                    }
                }

                var inInstall = folder == KnownPaths.Data || (result.TryGetValue(name, out var previous) && previous.InInstallData);
                result[name] = new PluginInfo(name, header ?? (result.TryGetValue(name, out var p) ? p.Header : null), inInstall);
            }
        }

        return result;
    }

    /// <summary>
    /// True when the file will be on disk after this Apply: it comes from the loadout, or it's already on disk and is
    /// kept. Public for tests.
    /// </summary>
    public static bool WillBeOnDisk(SyncNode node)
        => node.HaveLoadout || (node.HaveDisk && !node.Actions.HasFlag(Actions.DeleteFromDisk));

    private static Hash PickHash(SyncNode node)
    {
        if (node.Actions.HasFlag(Actions.ExtractToDisk) || node.Disk.Hash == Hash.Zero || node.SourceItemType == LoadoutSourceItemType.Game)
            return node.Loadout.Hash;
        return node.Disk.Hash;
    }

    public const int BlueprintFlag = 0x800;
    public const int MasterFlag = 0x1;

    public static bool IsBlueprint(IMod? header) =>
        header is IStarfieldModGetter m && ((int)m.ModHeader.Flags & BlueprintFlag) != 0;

    /// <summary>
    /// Plugins Plugins.txt must never list.
    /// </summary>
    public static bool IsExcluded(string fileName, IMod? header, StarfieldLoadOrderState state)
    {
        if (fileName.StartsWith("BlueprintShips-", StringComparison.OrdinalIgnoreCase)) return true;
        if (Starfield.IsImplicitPlugin(fileName)) return true;
        if (state.CccPlugins.Contains(fileName)) return true;
        return IsBlueprint(header);
    }

    private static bool IsMaster(PluginInfo plugin)
    {
        var ext = System.IO.Path.GetExtension(plugin.FileName);
        if (ext.Equals(".esm", StringComparison.OrdinalIgnoreCase) || ext.Equals(".esl", StringComparison.OrdinalIgnoreCase)) return true;
        return plugin.Header is IStarfieldModGetter m && ((int)m.ModHeader.Flags & MasterFlag) != 0;
    }

    /// <summary>
    /// The new Plugins.txt text. Public for tests.
    /// </summary>
    public static string BuildText(StarfieldLoadOrderState state, IReadOnlyDictionary<string, PluginInfo> plugins, ILogger logger)
    {
        // With sTestFile settings the game ignores Plugins.txt, and rewrites it with the test files first. Leave it be.
        if (state.TestFilesActive)
            return state.PluginsText ?? $"{Header}\r\n";

        // 1. The current file: order and on/off state. If a name appears twice, the last entry wins.
        var existing = new List<string>();
        var active = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        foreach (var rawLine in (state.PluginsText ?? "").Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;
            var isActive = line.StartsWith('*');
            var name = (isActive ? line[1..] : line).Trim();
            if (name.Length == 0) continue;
            if (!active.ContainsKey(name)) existing.Add(name);
            active[name] = isActive;
        }

        // 2. Keep listed plugins that are still there; add new ones switched on, in name order.
        var ordered = new List<PluginInfo>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in existing)
        {
            if (!plugins.TryGetValue(name, out var plugin) || IsExcluded(plugin.FileName, plugin.Header, state)) continue;
            ordered.Add(plugin);
            seen.Add(name);
        }

        foreach (var plugin in plugins.Values.OrderBy(p => p.FileName, StringComparer.OrdinalIgnoreCase))
        {
            if (seen.Contains(plugin.FileName) || IsExcluded(plugin.FileName, plugin.Header, state)) continue;
            // A plugin only in Documents\My Games\Starfield\Data doesn't load unless the install's Data folder has one
            // with the same name, so it isn't added; one already listed (e.g. a Creation) is kept as it is.
            if (!plugin.InInstallData) continue;
            ordered.Add(plugin);
            active[plugin.FileName] = true;
        }

        // 3. Masters before the plugins that need them, and master files before other files, otherwise keeping the order.
        var sorted = SortStable(ordered);

        var sb = new System.Text.StringBuilder();
        sb.Append(Header).Append("\r\n").Append(Header2).Append("\r\n");
        foreach (var plugin in sorted)
        {
            try
            {
                StarfieldLoadOrderState.FileEncoding.GetByteCount(plugin.FileName);
            }
            catch (System.Text.EncoderFallbackException)
            {
                logger.LogWarning("The plugin `{Name}` has characters Starfield's load order file can't store; rename it to use plain letters", plugin.FileName);
                continue;
            }

            if (active.TryGetValue(plugin.FileName, out var on) && on) sb.Append('*');
            sb.Append(plugin.FileName).Append("\r\n");
        }

        return sb.ToString();
    }

    private static List<PluginInfo> SortStable(List<PluginInfo> plugins)
    {
        var index = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < plugins.Count; i++) index[plugins[i].FileName] = i;

        // Edges: master -> plugin that needs it.
        var incoming = new int[plugins.Count];
        var outgoing = new List<int>[plugins.Count];
        for (var i = 0; i < plugins.Count; i++) outgoing[i] = [];
        for (var i = 0; i < plugins.Count; i++)
        {
            if (plugins[i].Header is not { } header) continue;
            foreach (var master in header.MasterReferences)
            {
                if (!index.TryGetValue(master.Master.FileName.String, out var m) || m == i) continue;
                outgoing[m].Add(i);
                incoming[i]++;
            }
        }

        // Always take the earliest ready plugin, preferring master files.
        var ready = new SortedSet<(int Group, int Index)>();
        for (var i = 0; i < plugins.Count; i++)
            if (incoming[i] == 0) ready.Add((IsMaster(plugins[i]) ? 0 : 1, i));

        var result = new List<PluginInfo>(plugins.Count);
        var done = new bool[plugins.Count];
        while (ready.Count > 0)
        {
            var next = ready.Min;
            ready.Remove(next);
            result.Add(plugins[next.Index]);
            done[next.Index] = true;
            foreach (var dependent in outgoing[next.Index])
            {
                if (--incoming[dependent] == 0) ready.Add((IsMaster(plugins[dependent]) ? 0 : 1, dependent));
            }
        }

        // A loop of masters can't be sorted; keep those in their original order at the end.
        for (var i = 0; i < plugins.Count; i++)
            if (!done[i]) result.Add(plugins[i]);

        return result;
    }
}
