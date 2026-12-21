using System.Collections.Frozen;
using Mutagen.Bethesda.Plugins;
using Mutagen.Bethesda.Plugins.Records;
using NexusMods.Abstractions.Diagnostics;
using NexusMods.Abstractions.Diagnostics.Emitters;
using NexusMods.Abstractions.Diagnostics.References;

using NexusMods.Abstractions.Loadouts;
using NexusMods.Abstractions.Loadouts.Synchronizers;
using NexusMods.Games.CreationEngine.Abstractions;
using NexusMods.Sdk.Games;
using NexusMods.Sdk.Loadouts;

namespace NexusMods.Games.CreationEngine.Emitters;

public class MissingMasterEmitter : ILoadoutDiagnosticEmitter
{
    private readonly ICreationEngineGame _game;
    public MissingMasterEmitter(ICreationEngineGame game)
    {
        _game = game;
    }
    
    public IAsyncEnumerable<Diagnostic> Diagnose(Loadout.ReadOnly loadout, CancellationToken cancellationToken) => AsyncEnumerable.Empty<Diagnostic>();

    public async IAsyncEnumerable<Diagnostic> Diagnose(Loadout.ReadOnly loadout, FrozenDictionary<GamePath, SyncNode> syncTree, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await Task.Yield();
        
        // Afterburn: every folder the game loads plugins from.
        var folders = _game.PluginFolders;
        // Afterburn: plugins already on disk count too (a Creation the game downloaded isn't in the loadout yet).
        var plugins = syncTree.Where(node =>
            (node.Value.HaveLoadout || node.Value.HaveDisk) &&
            KnownCEExtensions.Plugins.Contains(node.Key.Extension) &&
            folders.Contains(node.Key.Parent));
        
        // Index the plugins in the loadout
        Dictionary<string, LoadoutItemGroup.ReadOnly> pluginsInLoadout = new(StringComparer.OrdinalIgnoreCase);
        foreach (var item in LoadoutItem.FindByLoadout(loadout.Db, loadout).OfTypeLoadoutItemWithTargetPath())
        {
            var path = (GamePath)item.TargetPath;
            if (folders.Contains(path.Parent) && KnownCEExtensions.Plugins.Contains(path.Extension))
                pluginsInLoadout[path.FileName] = item.AsLoadoutItem().Parent;

        }

        // Index the plugins that will be on-disk in the game folder
        Dictionary<ModKey, (SyncNode Node, IMod Header)> pluginHeaders = new();
        foreach (var (key, node) in plugins)
        {
            IMod? header = null;
            try
            {
                if (node.HaveLoadout)
                    header = await _game.ParsePlugin(node.Loadout.Hash, key.Path.FileName);
            }
            catch (Exception)
            {
                // Not in Afterburn's file store; read it from disk below.
            }

            if (header is null && node.HaveDisk)
            {
                try
                {
                    // Afterburn: a plugin that's only on disk (or not in the file store) is read from the game folder.
                    header = await _game.ParsePlugin(node.Disk.Hash, key.Path.FileName);
                }
                catch (Exception)
                {
                    header = ReadFromDisk(loadout, key);
                }
            }

            // Afterburn: an unreadable plugin must not stop the health check.

            if (header == null)
                continue;
            pluginHeaders[header.ModKey] = (node, header!);
        }

        // For each on-disk plugin, check if it has all the required masters
        foreach (var header in pluginHeaders)
        {
            foreach (var master in header.Value.Header.MasterReferences)
            {
                // If the master is already in the loadout, skip it
                if (pluginHeaders.ContainsKey(master.Master))
                    continue;

                // Afterburn: the game's own plugins always count as present (on Xbox the add-ons live in other folders).
                if (_game.IsImplicitlyActive(master.Master))
                    continue;

                // Afterburn: point at the mod the plugin comes from (the original pointed at the file, not the mod).
                if (Starfield.StarfieldHealthEmitter.ModOf(loadout, header.Value.Node) is not { } pluginMod)
                    continue;

                // If the master is disabled, emit a diagnostic
                if (pluginsInLoadout.TryGetValue(master.Master.FileName, out var disabled))
                {
                    yield return Diagnostics.CreateMissingMasterIsDisabled(
                        pluginMod,
                        header.Key,
                        master.Master,
                        new LoadoutItemGroupReference()
                            {
                                TxId = loadout.Db.BasisTxId,
                                DataId = disabled.LoadoutItemGroupId,
                            }
                    );
                }
                // Otherwise, emit a diagnostic that the master is missing
                else
                {
                    yield return Diagnostics.CreateMissingMaster(
                        pluginMod,
                        header.Key,
                        master.Master
                    );
                }
            }
        }

    }

    /// <summary>
    /// Afterburn: reads a plugin's header straight from the game folder (for plugins that aren't in Afterburn's file
    /// store, such as Creations the game downloaded). Null when it can't be read.
    /// </summary>
    private IMod? ReadFromDisk(Loadout.ReadOnly loadout, GamePath path)
    {
        if (_game is not Starfield.Starfield) return null;
        try
        {
            var file = loadout.InstallationInstance.Locations.ToAbsolutePath(path);
            if (!file.FileExists) return null;
            using var stream = File.OpenRead(file.ToString());
            return Starfield.Starfield.ParsePluginHeader(stream, ModKey.FromFileName(path.FileName.ToString()));
        }
        catch (Exception)
        {
            return null;
        }
    }
}
