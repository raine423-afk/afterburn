using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using CommunityToolkit.HighPerformance.Buffers;
using DynamicData.Kernel;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NexusMods.Abstractions.Games.FileHashes;
using NexusMods.Abstractions.GC;
using NexusMods.Abstractions.Loadouts.Files.Diff;
using NexusMods.Abstractions.Loadouts.Sorting;
using NexusMods.Abstractions.Loadouts.Synchronizers.Rules;
using NexusMods.Hashing.xxHash3;
using NexusMods.MnemonicDB.Abstractions;
using NexusMods.MnemonicDB.Abstractions.IndexSegments;
using NexusMods.MnemonicDB.Abstractions.Query;
using NexusMods.MnemonicDB.Abstractions.TxFunctions;
using NexusMods.Paths;
using NexusMods.Sdk;
using NexusMods.Sdk.FileStore;
using NexusMods.Sdk.Games;
using NexusMods.Sdk.IO;
using NexusMods.Sdk.Jobs;
using NexusMods.Sdk.Loadouts;
using Reloaded.Memory.Extensions;

namespace NexusMods.Abstractions.Loadouts.Synchronizers;

using DiskState = Entities<DiskStateEntry.ReadOnly>;

/// <summary>
/// Base class for loadout synchronizers, provides some common functionality. Does not have to be user,
/// but reduces a lot of boilerplate, and is highly recommended.
/// </summary>
public partial class ALoadoutSynchronizer : ILoadoutSynchronizer
{
    /// <summary>
    /// We'll limit backups to 2GB, for now we should never see much more than this
    /// of modified game files. s
    /// </summary>
    private static Size MaximumBackupSize => Size.GB * 5;

    // Afterburn: lists of ".afterburn-tmp" files that applies are writing right now (see ActionExtractToDisk). Each
    // apply writes its own list, so one apply's clean-up never touches the files of another apply that is still running
    // (two games can apply at the same time).
    private static string PendingTempFilesFolder => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Afterburn", "apply-in-progress");

    // The old single list, used before 1.5.0; still cleaned up if an older version left one behind.
    private static string LegacyPendingTempFilesList => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Afterburn", "apply-in-progress.txt");

    // Lists that belong to applies running in this app right now.
    private static readonly ConcurrentDictionary<string, byte> ActivePendingLists = new(StringComparer.OrdinalIgnoreCase);

    private static string WritePendingTempFiles(IEnumerable<string> paths)
    {
        var list = Path.Combine(PendingTempFilesFolder, Guid.NewGuid().ToString("N") + ".txt");
        ActivePendingLists[list] = 0;
        try
        {
            Directory.CreateDirectory(PendingTempFilesFolder);
            File.WriteAllLines(list, paths);
        }
        catch { /* only used for clean-up */ }
        return list;
    }

    private static void ClearPendingTempFiles(string list)
    {
        try { File.Delete(list); } catch { /* only used for clean-up */ }
        ActivePendingLists.TryRemove(list, out _);
    }

    /// <summary>
    /// Afterburn: if an earlier apply was cut off (the app closed, a crash, power loss), delete the temporary files it
    /// left behind. Only exact paths it wrote down are touched, only ones ending in ".afterburn-tmp", and never those of
    /// an apply that is still running.
    /// </summary>
    private void RecoverInterruptedApply()
    {
        try
        {
            var lists = new List<string>();
            if (Directory.Exists(PendingTempFilesFolder))
                lists.AddRange(Directory.GetFiles(PendingTempFilesFolder, "*.txt").Where(l => !ActivePendingLists.ContainsKey(l)));
            if (File.Exists(LegacyPendingTempFilesList)) lists.Add(LegacyPendingTempFilesList);
            if (lists.Count == 0) return;

            var removed = 0;
            foreach (var list in lists)
            {
                string[] paths;
                try { paths = File.ReadAllLines(list); }
                catch { continue; }

                foreach (var path in paths)
                {
                    if (!path.EndsWith(".afterburn-tmp", StringComparison.OrdinalIgnoreCase)) continue;
                    try
                    {
                        if (File.Exists(path)) { File.Delete(path); removed++; }
                    }
                    catch { /* skip this one */ }
                }

                try { File.Delete(list); } catch { /* try again next time */ }
            }

            if (removed > 0) Logger.LogInformation("Removed {Count} unfinished file(s) left by an apply that was cut off", removed);
        }
        catch (Exception e)
        {
            Logger.LogDebug(e, "Couldn't clean up after an interrupted apply");
        }
    }

    /// <summary>
    /// Afterburn: largest amount of data written into one backup archive.
    /// </summary>
    private static Size BackupChunkSize => Size.GB * 1;

    private static string FormatSize(Size size)
    {
        var bytes = (double)size.Value;
        return bytes >= 1024d * 1024 * 1024
            ? $"{bytes / (1024d * 1024 * 1024):0.0} GB"
            : $"{bytes / (1024d * 1024):0} MB";
    }

    private static IEnumerable<List<ArchivedFileEntry>> ChunkBySize(IEnumerable<ArchivedFileEntry> files, Size maxChunk)
    {
        var chunk = new List<ArchivedFileEntry>();
        var chunkSize = Size.Zero;
        foreach (var file in files)
        {
            if (chunk.Count > 0 && chunkSize + file.Size > maxChunk)
            {
                yield return chunk;
                chunk = [];
                chunkSize = Size.Zero;
            }
            chunk.Add(file);
            chunkSize += file.Size;
        }
        if (chunk.Count > 0) yield return chunk;
    }
    
    private readonly ScopedAsyncLock _lock = new();
    private readonly IFileStore _fileStore;

    protected readonly ILogger Logger;
    private readonly IOSInformation _os;
    private readonly ISorter _sorter;
    private readonly IGarbageCollectorRunner _garbageCollectorRunner;
    private readonly ISynchronizerService _synchronizerService;
    private readonly IServiceProvider _serviceProvider;
    private readonly ILoadoutManager _loadoutManager;
    private readonly IGameLocationsService _gameLocationsService;
    private readonly IGameRegistry _gameRegistry;

    private readonly StringPool _fileNamePool = new();

    /// <summary>
    /// Connection.
    /// </summary>
    protected readonly IConnection Connection;

    private readonly IJobMonitor _jobMonitor;
    private readonly IFileHashesService _fileHashService;

    /// <summary>
    /// Loadout synchronizer base constructor.
    /// </summary>
    protected ALoadoutSynchronizer(
        IServiceProvider serviceProvider,
        ILogger logger,
        IFileStore fileStore,
        ISorter sorter,
        IConnection conn,
        IOSInformation os,
        IFileHashesService fileHashService,
        IGarbageCollectorRunner garbageCollectorRunner)
    {
        _serviceProvider = serviceProvider;
        _synchronizerService = serviceProvider.GetRequiredService<ISynchronizerService>();
        _jobMonitor = serviceProvider.GetRequiredService<IJobMonitor>();
        _loadoutManager = serviceProvider.GetRequiredService<ILoadoutManager>();
        _gameLocationsService = serviceProvider.GetRequiredService<IGameLocationsService>();
        _gameRegistry = serviceProvider.GetRequiredService<IGameRegistry>();

        _fileHashService = fileHashService;

        Logger = logger;
        _fileStore = fileStore;
        _sorter = sorter;
        Connection = conn;
        _os = os;
        _garbageCollectorRunner = garbageCollectorRunner;
    }

    /// <summary>
    /// Helper constructor that takes only a service provider, and resolves the dependencies from it.
    /// </summary>
    /// <param name="provider"></param>
    protected ALoadoutSynchronizer(IServiceProvider provider) : this(
        provider,
        provider.GetRequiredService<ILogger<ALoadoutSynchronizer>>(),
        provider.GetRequiredService<IFileStore>(),
        provider.GetRequiredService<ISorter>(),
        provider.GetRequiredService<IConnection>(),
        provider.GetRequiredService<IOSInformation>(),
        provider.GetRequiredService<IFileHashesService>(),
        provider.GetRequiredService<IGarbageCollectorRunner>()
    ) { }

    private void CleanDirectories(IEnumerable<GamePath> directoriesWithDeletions, DiskState newDiskState, GameInstallation installation)
    {
        var processedDirectories = new HashSet<GamePath>();
        var directoriesToDelete = new HashSet<GamePath>();
        var directoriesInUse = new HashSet<GamePath>();
        
        // Build set of directories that are in use (are ancestors of at least one file)
        foreach (var fileEntry in newDiskState)
        {
            var path = (GamePath)fileEntry.Path;
            var parent = path.Parent;
            var rootComponent = parent.GetRootComponent;
        
            // Add all parent directories to the set
            while (parent != rootComponent)
            {
                directoriesInUse.Add(parent);
                parent = parent.Parent;
            }
        }
        
        // Find the highest directory not in use for each deletion 
        foreach (var dirWithDeletion in directoriesWithDeletions)
        {
            var rootComponent = dirWithDeletion.GetRootComponent;
            GamePath? highestEmptyDirectory = null;
            
            var currentParentDir = dirWithDeletion;

            while (currentParentDir != rootComponent)
            {
                if (processedDirectories.Contains(currentParentDir))
                {
                    highestEmptyDirectory = null;
                    break;
                }
                
                // Check if directory contains files or is a parent of directories with files
                if (directoriesInUse.Contains(currentParentDir))
                {
                    break;
                }

                processedDirectories.Add(currentParentDir);
                highestEmptyDirectory = currentParentDir;
                currentParentDir = currentParentDir.Parent;
            }

            if (highestEmptyDirectory != null)
                directoriesToDelete.Add(highestEmptyDirectory.Value);
        }

        foreach (var dir in directoriesToDelete)
        {
            // Could have other empty directories as children, so we need to delete recursively
            installation.Locations.ToAbsolutePath(dir).DeleteDirectory(recursive: true);
        }
    }

#region ILoadoutSynchronizer Implementation

    /// <summary>
    /// Gets or creates the override group.
    /// </summary>
    protected LoadoutOverridesGroupId GetOrCreateOverridesGroup(ITransaction tx, Loadout.ReadOnly loadout)
    {
        if (LoadoutOverridesGroup.FindByOverridesFor(loadout.Db, loadout.Id).TryGetFirst(out var found))
            return found;

        var newOverrides = new LoadoutOverridesGroup.New(tx, out var id)
        {
            OverridesForId = loadout,
            LoadoutItemGroup = new LoadoutItemGroup.New(tx, id)
            {
                IsGroup = true,
                LoadoutItem = new LoadoutItem.New(tx, id)
                {
                    Name = "Overrides",
                    LoadoutId = loadout.Id,
                },
            },
        };

        return newOverrides.Id;
    }

    private class LoadoutItemGroupComparer : IEqualityComparer<LoadoutItemGroup.ReadOnly>, IAlternateEqualityComparer<EntityId, LoadoutItemGroup.ReadOnly>
    {
        public static readonly IEqualityComparer<LoadoutItemGroup.ReadOnly> Instance = new LoadoutItemGroupComparer();

        public bool Equals(LoadoutItemGroup.ReadOnly x, LoadoutItemGroup.ReadOnly y) => x.Id.Equals(y.Id);
        public int GetHashCode(LoadoutItemGroup.ReadOnly item) => item.Id.GetHashCode();
        public bool Equals(EntityId alternate, LoadoutItemGroup.ReadOnly other) => other.Id.Equals(alternate);
        public int GetHashCode(EntityId alternate) => alternate.GetHashCode();
        public LoadoutItemGroup.ReadOnly Create(EntityId alternate) => throw new NotSupportedException();
    }

    public Dictionary<GamePath, SyncNode> BuildSyncTree<T>(T latestDiskState, T previousDiskState, Loadout.ReadOnly loadout) where T : IEnumerable<PathPartPair>
    {
        Dictionary<GamePath, SyncNode> syncTree = new();

        foreach (var tuple in WinningFilesQuery(Connection.Db, loadout))
        {
            var itemType = ToItemType(tuple.ItemType);

            // NOTE(erri120): deleted files are not added to the sync tree
            if (itemType == LoadoutSourceItemType.Deleted) continue;

            var gamePath = new GamePath(tuple.Location, tuple.Path);
            if (gamePath == default(GamePath)) throw new Exception($"Item of type `{itemType}` with ID `{tuple.Id}` has no valid game path!");

            ref var syncTreeEntry = ref CollectionsMarshal.GetValueRefOrAddDefault(syncTree, gamePath, out var exists);
            Debug.Assert(!exists, "query should not return duplicate items");

            if (exists)
            {
                Logger.LogWarning("Duplicate file for `{Path}`: {Item}", gamePath, tuple);
                continue;
            }

            var loadoutPart = itemType switch
            {
                LoadoutSourceItemType.Game => new SyncNodePart
                {
                    Hash = tuple.Hash,
                    Size = tuple.Size,
                    LastModifiedTicks = 0,
                },
                LoadoutSourceItemType.Loadout => new SyncNodePart
                {
                    EntityId = tuple.Id,
                    Hash = tuple.Hash,
                    Size = tuple.Size,
                    LastModifiedTicks = 0,
                },
                LoadoutSourceItemType.Intrinsic => default(SyncNodePart),
                LoadoutSourceItemType.Deleted => throw new UnreachableException("Deleted files should've been filtered out"),
            };

            syncTreeEntry = new SyncNode
            {
                SourceItemType = itemType,
                Loadout = loadoutPart,
            };
        }

        MergeStates(latestDiskState, previousDiskState, syncTree);
        return syncTree;
    }

    /// <inheritdoc />
    public void MergeStates(IEnumerable<PathPartPair> currentState, IEnumerable<PathPartPair> previousTree, Dictionary<GamePath, SyncNode> loadoutItems)
    {
        foreach (var node in previousTree)
        {
            ref var existing = ref CollectionsMarshal.GetValueRefOrAddDefault(loadoutItems, node.Path, out var exists);
            if (exists)
            {
                existing.Previous = node.Part;
            }
            else
            {
                existing = new SyncNode
                {
                    Previous = node.Part,
                };
            }
        }
        
        foreach (var node in currentState)
        {
            ref var existing = ref CollectionsMarshal.GetValueRefOrAddDefault(loadoutItems, node.Path, out var exists);
            if (exists)
            {
                existing.Disk = node.Part;
            }
            else
            {
                existing = new SyncNode
                {
                    Disk = node.Part,
                };
            }
        }

        // Afterburn: leave these files out completely, so nothing is ever written, deleted or recorded for them, also
        // when an earlier version did record them.
        foreach (var path in loadoutItems.Keys.Where(IsNeverManagedPath).ToArray())
            loadoutItems.Remove(path);
    }

    /// <summary>
    /// Afterburn: files that belong to the player, not to a loadout (such as the game's graphics settings). They are
    /// never written, deleted or put back, whether switching loadouts, applying or resetting the game.
    /// </summary>
    protected virtual bool IsNeverManagedPath(GamePath path) => false;

    /// <inheritdoc />
    public async Task<Dictionary<GamePath, SyncNode>> BuildSyncTree(Loadout.ReadOnly loadout)
    {
        var metadata = await ReindexState(loadout.InstallationInstance);

        var currentItems = GetDiskStateForGame(metadata);
        await EnsureLocalGameFiles(metadata, loadout.Rebase(), currentItems);
        var prevItems = ((ILoadoutSynchronizer)this).GetPreviouslyAppliedDiskState(metadata);
        
        return BuildSyncTree(currentItems, prevItems, loadout);
    }

    /// <summary>
    /// This is a highly optimized way to load all the disk state for a game. It's a sorted merge
    /// join over all the required attributes for the results
    /// </summary>
    public unsafe List<PathPartPair> GetDiskStateForGame(Sdk.Games.GameInstallMetadata.ReadOnly metadata)
    {
        var db = metadata.Db;
        var pairs = new List<PathPartPair>();
        var mainAttrId = db.AttributeCache.GetAttributeId(DiskStateEntry.GameId.Id);
        var pathAttrId = db.AttributeCache.GetAttributeId(DiskStateEntry.Path.Id);
        var hashAttrId = db.AttributeCache.GetAttributeId(DiskStateEntry.Hash.Id);
        var sizeAttrId = db.AttributeCache.GetAttributeId(DiskStateEntry.Size.Id);
        var lastModifiedAttrId = db.AttributeCache.GetAttributeId(DiskStateEntry.LastModified.Id);
        
        // We start with a single reference iterator, that points to the game data we are trying to access
        // Since this data will return results sorted by E (entry Id) we can merge join to any other data 
        // that is sorted in the same order
        using var iterator = db.LightweightDatoms(SliceDescriptor.Create(mainAttrId, metadata));
        
        // Now we have iterators for each field to load
        using var pathIterator = db.LightweightDatoms(SliceDescriptor.Create(pathAttrId));
        using var hashIterator = db.LightweightDatoms(SliceDescriptor.Create(hashAttrId));
        using var sizeIterator = db.LightweightDatoms(SliceDescriptor.Create(sizeAttrId));
        using var lastModifiedIterator = db.LightweightDatoms(SliceDescriptor.Create(lastModifiedAttrId));
        
        // For each entry in the main iterator
        while (iterator.MoveNext())
        {
            // Fast-forward the other iterators to the same entry
            pathIterator.FastForwardTo(iterator.KeyPrefix.E);
            hashIterator.FastForwardTo(iterator.KeyPrefix.E);
            sizeIterator.FastForwardTo(iterator.KeyPrefix.E);
            lastModifiedIterator.FastForwardTo(iterator.KeyPrefix.E);
            
            // Get the location id for the path
            var locationId = MemoryMarshal.Read<LocationId>(pathIterator.ValueSpan.SliceFast(sizeof(EntityId)));
            var pathSpan = pathIterator.ValueSpan.SliceFast(sizeof(EntityId) + sizeof(LocationId));
            // The number of paths in a loadout don't often change much, so we'll put them all through a cache pool, which will
            // allow us to not have to create UTF16 strings on every load of the data
            var pathStr = _fileNamePool.GetOrAdd(pathSpan, Encoding.UTF8);
            var gamePath = new GamePath(locationId, RelativePath.CreateUnsafe(pathStr));

            var pathPartPair = new PathPartPair
            {
                Path = gamePath,
                Part = new SyncNodePart
                {
                    EntityId = iterator.KeyPrefix.E,
                    Hash = MemoryMarshal.Read<Hash>(hashIterator.ValueSpan),
                    Size = MemoryMarshal.Read<Size>(sizeIterator.ValueSpan),
                    LastModifiedTicks = MemoryMarshal.Read<long>(lastModifiedIterator.ValueSpan),
                },
            };
            pairs.Add(pathPartPair);
        }
        return pairs;
    }

    /// <summary>
    /// Converts Mnemonic db disk state entries to path part pairs.
    /// </summary>
    /// <param name="entries"></param>
    /// <returns></returns>
    private IEnumerable<PathPartPair> DiskStateToPathPartPair<T>(T entries) 
        where T : IEnumerable<DiskStateEntry.ReadOnly>
    {
         
        
        foreach (var entry in entries)
        {
            yield return new PathPartPair
            {
                Path = entry.Path,
                Part = new SyncNodePart
                {
                    EntityId = entry.Id,
                    Hash = entry.Hash,
                    Size = entry.Size,
                    LastModifiedTicks = entry.LastModified.UtcTicks,
                },
            };
        }
    }

    /// <inheritdoc />
    public void ProcessSyncTree(Dictionary<GamePath, SyncNode> tree)
    {
        foreach (var path in tree.Keys)
        {
            // TODO: sucks that we have to do a lookup here, but we have no way to get the ref to the value otherwise
            ref var item = ref CollectionsMarshal.GetValueRefOrNullRef(tree, path);
            
            var signature = SignatureBuilder.Build(
                diskHash: item.HaveDisk ? item.Disk.Hash : Optional<Hash>.None,
                prevHash: item.HavePrevious ? item.Previous.Hash : Optional<Hash>.None,
                loadoutHash: item.HaveLoadout && item.Loadout.Hash != Hash.Zero ? item.Loadout.Hash : Optional<Hash>.None,
                diskArchived: item.HaveDisk && HaveArchive(item.Disk.Hash),
                prevArchived: item.HavePrevious && HaveArchive(item.Previous.Hash),
                loadoutArchived: item.Loadout.Hash != Hash.Zero && HaveArchive(item.Loadout.Hash),
                pathIsIgnored: IsIgnoredBackupPath(path) || BackupExclusions.IsExcluded(path),
                item.SourceItemType);

            item.Signature = signature;
            item.Actions = ActionMapping.MapActions(signature);
        }
    }

    /// <inheritdoc />
    public async Task<Loadout.ReadOnly> RunActions(Dictionary<GamePath, SyncNode> syncTree, Loadout.ReadOnly loadout, SynchronizeLoadoutJob? job = null)
    {
        using var _ = await _lock.LockAsync();
        using var tx = Connection.BeginTransaction();
        var gameMetadataId = loadout.InstallationId;
        var locations = loadout.InstallationInstance.Locations;
        HashSet<GamePath> foldersWithDeletedFiles = [];
        EntityId? overridesGroup = null;

        foreach (var action in ActionsInOrder)
        {
            switch (action)
            {
                case Actions.DoNothing:
                    break;

                case Actions.BackupFile:
                    job?.SetStatus("Backing up files");
                    await ActionBackupNewFiles(loadout.InstallationInstance, loadout.InstallationId, syncTree, job);
                    break;

                case Actions.IngestFromDisk:
                    job?.SetStatus("Adding external changes");
                    ActionIngestFromDisk(syncTree, loadout, tx, ref overridesGroup);
                    break;
                
                case Actions.AdaptLoadout:
                    job?.SetStatus("Updating loadout");
                    await AdaptLoadout(syncTree, locations, loadout, tx);
                    break;

                case Actions.DeleteFromDisk:
                    job?.SetStatus("Deleting files");
                    ActionDeleteFromDisk(syncTree, locations, tx, gameMetadataId, foldersWithDeletedFiles, job);
                    break;

                case Actions.ExtractToDisk:
                    job?.SetStatus("Extracting files");
                    await ActionExtractToDisk(syncTree, locations, tx, gameMetadataId, job);
                    break;
                
                case Actions.WriteIntrinsic:
                    job?.SetStatus("Writing intrinsic files");
                    await ActionWriteIntrinsics(syncTree, locations, tx, loadout, job);
                    break;

                case Actions.AddReifiedDelete:
                    job?.SetStatus("Updating deleted files");
                    ActionAddReifiedDelete(syncTree, loadout, tx, ref overridesGroup);
                    break;

                case Actions.WarnOfUnableToExtract:
                    WarnOfUnableToExtract(syncTree);
                    break;

                case Actions.WarnOfConflict:
                    WarnOfConflict(syncTree);
                    break;
                
                default:
                    throw new InvalidOperationException($"Unknown action: {action}");
            }
        }

        job?.SetStatus("Recording changes");
        
        tx.Add(gameMetadataId, Sdk.Games.GameInstallMetadata.LastSyncedLoadout, loadout.Id);
        tx.Add(gameMetadataId, Sdk.Games.GameInstallMetadata.LastSyncedLoadoutTransaction, EntityId.From(tx.ThisTxId.Value));
        tx.Add(gameMetadataId, Sdk.Games.GameInstallMetadata.LastScannedDiskStateTransaction, EntityId.From(tx.ThisTxId.Value));
        tx.Add(loadout.Id, Loadout.LastAppliedDateTime, DateTime.UtcNow);
        await tx.Commit();

        loadout = loadout.Rebase();
        var newState = DiskStateEntry.FindByGame(loadout.Db, loadout.Installation);

        // Clean up empty directories
        if (foldersWithDeletedFiles.Count > 0)
        {
            CleanDirectories(foldersWithDeletedFiles, newState, loadout.InstallationInstance);
        }

        // Afterburn: archive cleanup reads every archive in the library, scans the whole database and locks the file
        // store while it runs, so installs and applies have to wait for it. Apply never deletes library files, so the
        // cleanup is only scheduled here: it runs once nothing has asked for it for a few minutes.
        await _garbageCollectorRunner.RunWithMode(GarbageCollectorRunMode.RunAsyncInBackground);

        return loadout;
    }

    private async Task ActionWriteIntrinsics(Dictionary<GamePath, SyncNode> syncTree, GameLocations gameLocations, IMainTransaction tx, Loadout.ReadOnly loadout, SynchronizeLoadoutJob? job)
    {
        var intrinsicFiles = IntrinsicFiles(loadout);
        foreach (var (path, node) in syncTree)
        {
            if (!node.Actions.HasFlag(Actions.WriteIntrinsic)) continue;
            if (node.SourceItemType != LoadoutSourceItemType.Intrinsic) throw new Exception("WriteIntrinsic should only be called on intrinsic files");

            var instance = intrinsicFiles[path];
            var resolvedPath = gameLocations.ToAbsolutePath(path);
            resolvedPath.Parent.CreateDirectory();
            await using var stream = resolvedPath.Create();
            stream.SetLength(0);
            await instance.Write(stream, loadout, syncTree);
        }
    }

    private async Task AdaptLoadout(Dictionary<GamePath, SyncNode> syncTree, GameLocations gameLocations, Loadout.ReadOnly loadout, IMainTransaction tx)
    {
        var intrinsicFiles = IntrinsicFiles(loadout);
        foreach (var (path, node) in syncTree)
        {
            if (!node.Actions.HasFlag(Actions.AdaptLoadout)) continue;
            if (node.SourceItemType != LoadoutSourceItemType.Intrinsic) throw new Exception("AdaptLoadout should only be called on intrinsic files");

            var instance = intrinsicFiles[path];
            var resolvedPath = gameLocations.ToAbsolutePath(path);
            await using var stream = resolvedPath.Read();
            await instance.Ingest(stream, loadout, syncTree, tx);
        }
    }

    /// <summary>
    /// Updates the locator IDs on the loadout if the game has been updated by the store.
    /// This should be called before building the sync tree.
    /// </summary>
    private async ValueTask<Loadout.ReadOnly> UpdateLocatorIds(Loadout.ReadOnly loadout)
    {
        var locator = loadout.InstallationInstance.LocatorResult.Locator;
        if (!locator.TryLocate(loadout.Game, out var gameLocatorResult))
        {
            // NOTE(erri120): It would be very odd if we re-query the game, and it's not installed anymore
            Logger.LogCritical("Found no installation of the game `{Store}`/`{Game}` anymore!", loadout.Installation.Store, loadout.Game.DisplayName);
            return loadout;
        }

        var metadataLocatorIds = gameLocatorResult.LocatorIds;
        var newLocatorIds = metadataLocatorIds.Distinct().ToArray();

        if (newLocatorIds.Length != metadataLocatorIds.Length)
            Logger.LogWarning("Found duplicate locator IDs `{LocatorIds}` on gameLocatorResult for game `{Game}` while updating locator IDs", metadataLocatorIds, loadout.InstallationInstance.Game.DisplayName);

        var locatorsToAdd = newLocatorIds.Except(loadout.LocatorIds).ToArray();
        var locatorsToRemove = loadout.LocatorIds.Except(newLocatorIds).ToArray();

        // No reason to change the loadout if the version is the same
        if (locatorsToAdd.Length == 0 && locatorsToRemove.Length == 0)
            return loadout;

        if (Logger.IsEnabled(LogLevel.Information))
        {
            var sCurrent = loadout.LocatorIds.Select(x => x.Value).ToArray();
            var sToAdd = locatorsToAdd.Select(x => x.Value).ToArray();
            var sToRemove = locatorsToRemove.Select(x => x.Value).ToArray();
            Logger.LogInformation("Locator IDs changed Current=`{CurrentIds}` ToAdd=`{ToAdd}` ToRemove=`{ToRemove}`", sCurrent, sToAdd, sToRemove);
        }

        using var tx = Connection.BeginTransaction();

        if (_fileHashService.TryGetVanityVersion((gameLocatorResult.Store, newLocatorIds), out var vanityVersion))
        {
            tx.Add(loadout, Loadout.GameVersion, vanityVersion);
        }
        else
        {
            tx.Add(loadout, Loadout.GameVersion, VanityVersion.DefaultValue);
            Logger.LogWarning("Found no vanity version for locator IDs `{LocatorIds}` (`{Store}`)", newLocatorIds, gameLocatorResult.Store);
        }

        foreach (var id in locatorsToRemove)
            tx.Retract(loadout, Loadout.LocatorIds, id);
        foreach (var id in locatorsToAdd)
            tx.Add(loadout, Loadout.LocatorIds, id);

        var result = await tx.Commit();
        return loadout.Rebase(result.Db);
    }

    private async ValueTask<Loadout.ReadOnly> ReprocessOverrides(Loadout.ReadOnly loadout)
    {
        // Make a lookup set of the new files based on current locator IDs
        var versionFiles = _fileHashService
            .GetGameFiles((loadout.Installation.Store, loadout.LocatorIds.ToArray()))
            .Select(file => file.Path)
            .ToHashSet();

        // Afterburn: for installs the database doesn't cover, the recorded game files follow what's on disk instead.
        if (versionFiles.Count == 0)
            loadout = await ReprocessOverridesForLocalGameFiles(loadout);

        // Find all files in the overrides that match a path in the new files
        var toDelete = from grp in LoadoutItem.FindByLoadout(loadout.Db, loadout).OfTypeLoadoutItemGroup().OfTypeLoadoutOverridesGroup()
            from item in grp.AsLoadoutItemGroup().Children.OfTypeLoadoutItemWithTargetPath()
            let path = (GamePath)item.TargetPath
            where versionFiles.Contains(path)
            select item;

        // No files to process, return early
        if (!toDelete.Any())
            return loadout;

        using var tx = Connection.BeginTransaction();
        var gameMetadataId = loadout.InstallationId;

        // Delete all the matching override files
        foreach (var file in toDelete)
        {
            tx.Delete(file, recursive: false);

            // The backed up file is being 'promoted' to a game file, which needs
            // to be rooted explicitly in case the user uses a feature like 'undo'
            // to roll back a game version on a store (like Xbox/Epic) which does
            // not support downloading non-current version(s).
            if (!file.TryGetAsLoadoutFile(out var loadoutFile))
                continue;

            _ = new GameBackedUpFile.New(tx)
            {
                Hash = loadoutFile.Hash,
                GameInstallId = gameMetadataId,
            };
        }

        var result = await tx.Commit();
        return loadout.Rebase(result.Db);
    }

    /// <summary>
    /// Afterburn: when the game or the player changes one of the recorded game files (a game update, StarfieldPrefs.ini
    /// rewritten by the game), the change is first picked up as an "override". Move it into the record instead, so the
    /// game file simply follows the new version in every loadout: it isn't put back to the old version on the next
    /// Apply, and other loadouts don't try to restore a version that was never backed up. Deletions stay as they are.
    /// </summary>
    private async ValueTask<Loadout.ReadOnly> ReprocessOverridesForLocalGameFiles(Loadout.ReadOnly loadout)
    {
        var records = new Dictionary<GamePath, LocalGameFile.ReadOnly>();
        foreach (var record in LocalGameFile.FindByGame(loadout.Db, loadout.InstallationId))
            records.TryAdd(record.Path, record);
        if (records.Count == 0) return loadout;

        var matches = (from grp in LoadoutItem.FindByLoadout(loadout.Db, loadout).OfTypeLoadoutItemGroup().OfTypeLoadoutOverridesGroup()
            from item in grp.AsLoadoutItemGroup().Children.OfTypeLoadoutItemWithTargetPath()
            let path = (GamePath)item.TargetPath
            where records.ContainsKey(path)
            select (Item: item, Path: path)).ToList();
        if (matches.Count == 0) return loadout;

        using var tx = Connection.BeginTransaction();
        var changed = false;
        foreach (var (item, path) in matches)
        {
            // A game file the player deleted stays deleted (it's a "deleted file" entry, not a file).
            if (!item.TryGetAsLoadoutFile(out var loadoutFile)) continue;

            var record = records[path];
            if (record.Hash != loadoutFile.Hash || record.Size != loadoutFile.Size)
            {
                tx.Add(record.Id, LocalGameFile.Hash, loadoutFile.Hash);
                tx.Add(record.Id, LocalGameFile.Size, loadoutFile.Size);
            }

            tx.Delete(item, recursive: false);
            _ = new GameBackedUpFile.New(tx)
            {
                Hash = loadoutFile.Hash,
                GameInstallId = loadout.InstallationId,
            };
            changed = true;
        }

        if (!changed) return loadout;
        var result = await tx.Commit();
        return loadout.Rebase(result.Db);
    }

    /// <summary>
    /// Alternative to <see cref="RunActions"/> that ignores changes and optionally clears the last sync loadout metadata
    /// </summary>
    public async Task RunActions(Dictionary<GamePath, SyncNode> syncTree, GameInstallation gameInstallation)
    {
        using var _ = await _lock.LockAsync();
        using var tx = Connection.BeginTransaction();

        var metadata = _gameRegistry.ForceGetMetadata(gameInstallation);
        var locations = gameInstallation.Locations;

        HashSet<GamePath> foldersWithDeletedFiles = [];

        foreach (var action in ActionsInOrder)
        {
            switch (action)
            {
                case Actions.DoNothing:
                    break;

                case Actions.BackupFile:
                    await ActionBackupNewFiles(gameInstallation, metadata, syncTree);
                    break;
                
                case Actions.AdaptLoadout:
                    if (ApplicationConstants.IsDebug && syncTree.Any(n => n.Value.Actions.HasFlag(Actions.AdaptLoadout)))
                        throw new InvalidOperationException("Cannot adapt loadout when not in a loadout context");
                    break;
                
                case Actions.WriteIntrinsic:
                    if (ApplicationConstants.IsDebug && syncTree.Any(n => n.Value.Actions.HasFlag(Actions.AdaptLoadout)))
                        throw new InvalidOperationException("Cannot adapt loadout when not in a loadout context");
                    break;

                case Actions.IngestFromDisk:
                    if (ApplicationConstants.IsDebug && syncTree.Any(n => n.Value.Actions.HasFlag(Actions.IngestFromDisk)))
                        throw new InvalidOperationException("Cannot ingest files from disk when not in a loadout context");
                    break;

                case Actions.DeleteFromDisk:
                    ActionDeleteFromDisk(syncTree, locations, tx, metadata, foldersWithDeletedFiles);
                    break;

                case Actions.ExtractToDisk:
                    await ActionExtractToDisk(syncTree, locations, tx, metadata);
                    break;

                case Actions.AddReifiedDelete:
                    if (ApplicationConstants.IsDebug && syncTree.Any(n => n.Value.Actions.HasFlag(Actions.AddReifiedDelete)))
                        throw new InvalidOperationException("Cannot add reified deletes when not in a loadout context");
                    break;

                case Actions.WarnOfUnableToExtract:
                    WarnOfUnableToExtract(syncTree);
                    break;

                case Actions.WarnOfConflict:
                    WarnOfConflict(syncTree);
                    break;

                default:
                    throw new InvalidOperationException($"Unknown action: {action}");
            }
        }

        if (metadata.Contains(Sdk.Games.GameInstallMetadata.LastSyncedLoadout))
        {
            tx.Retract(metadata, Sdk.Games.GameInstallMetadata.LastSyncedLoadout, (EntityId)metadata.LastSyncedLoadout);
            tx.Retract(metadata, Sdk.Games.GameInstallMetadata.LastSyncedLoadoutTransaction, (EntityId)metadata.LastSyncedLoadoutTransaction);
        }

        tx.Add(metadata, Sdk.Games.GameInstallMetadata.LastScannedDiskStateTransaction, EntityId.From(tx.ThisTxId.Value));

        var result = await tx.Commit();

        var newMetadata = metadata.Rebase(result.Db);

        // Clean up empty directories
        if (foldersWithDeletedFiles.Count > 0)
        {
            CleanDirectories(foldersWithDeletedFiles, DiskStateEntry.FindByGame(newMetadata.Db, newMetadata), gameInstallation);
        }
    }

    private void WarnOfConflict(Dictionary<GamePath, SyncNode> tree)
    {
        
        foreach (var (path, node) in tree)
        {
            if (!node.Actions.HasFlag(Actions.WarnOfConflict))
                continue;
            Logger.LogWarning("Conflict in {Path}", path);
        }
    }

    private void WarnOfUnableToExtract(Dictionary<GamePath, SyncNode> groupings)
    {
        foreach (var (path, node) in groupings)
        {
            if (!node.Actions.HasFlag(Actions.WarnOfUnableToExtract))
                continue;
            Logger.LogWarning("Unable to extract {Path}", path);
        }
    }

    private void ActionAddReifiedDelete(Dictionary<GamePath, SyncNode> groupings, Loadout.ReadOnly loadout, ITransaction tx, ref EntityId? overridesGroup)
    {

        foreach (var (path, node) in groupings)
        {
            if (!node.Actions.HasFlag(Actions.AddReifiedDelete))
                continue;
            
            overridesGroup ??= GetOrCreateOverridesGroup(tx, loadout);
            
            // If this is not a new entity, we may have a matching file in the overrides group already
            if (!overridesGroup.Value.InPartition(PartitionId.Temp))
            {
                var group = LoadoutOverridesGroup.Load(loadout.Db, overridesGroup.Value);
                var foundMatch = group.AsLoadoutItemGroup().Children
                    .OfTypeLoadoutItemWithTargetPath()
                    .TryGetFirst(p => p.TargetPath == path, out var match);

                if (foundMatch)
                {

                    // A delete of a delete does nothing
                    if (match.TryGetAsDeletedFile(out var _))
                        continue;

                    // If we found a match, we need to remove the entity itself
                    tx.Delete(match, recursive: false);
                    continue;
                }
            }
                
            _ = new DeletedFile.New(tx, out var id)
            {
                Reason = "Reified delete",
                LoadoutItemWithTargetPath = new LoadoutItemWithTargetPath.New(tx, id)
                {
                    TargetPath = path.ToGamePathParentTuple(loadout.Id),
                    LoadoutItem = new LoadoutItem.New(tx, id)
                    {
                        Name = path.FileName,
                        ParentId = overridesGroup.Value,
                        LoadoutId = loadout.Id,
                    },
                },
            };
        }
    }

    private async Task ActionExtractToDisk(Dictionary<GamePath, SyncNode> groupings, GameLocations gameLocations, ITransaction tx, EntityId gameMetadataId, SynchronizeLoadoutJob? job = null)
    {
        List<(Hash Hash, AbsolutePath Path)> toExtract = [];
        
        foreach (var (path, node) in groupings)
        {
            if (!node.Actions.HasFlag(Actions.ExtractToDisk))
                continue;
            
            Debug.Assert(node.Loadout.Hash != Hash.Zero, "Loadout hash is zero, this should not happen");

            var resolvedPath = gameLocations.ToAbsolutePath(path);
            toExtract.Add((node.Loadout.Hash, resolvedPath));
        }

        // Extract files to disk
        Logger.LogDebug("Extracting {Count} files to disk", toExtract.Count);
        
        if (toExtract.Count > 0)
        {
            // Afterburn: extract to a temporary name and rename each file when it is complete. Extracting straight to
            // the final name makes the file appear at full size straight away (with an empty body), so an apply that is
            // cut off (the app closed, a crash, power loss) leaves a half-written file that looks valid, and a
            // half-written .archive crashes Cyberpunk 2077 on start. A cut-off apply now leaves the old file untouched.
            var tempExtension = new Extension(".afterburn-tmp");
            var toExtractTemp = new List<(Hash Hash, AbsolutePath Dest)>(toExtract.Count);
            foreach (var (hash, finalPath) in toExtract)
            {
                var tempPath = finalPath.AppendExtension(tempExtension);
                // Leftover from an earlier cut-off apply. File.Delete throws if the folder doesn't exist yet, so check first.
                if (System.IO.File.Exists(tempPath.GetFullPath())) System.IO.File.Delete(tempPath.GetFullPath());
                toExtractTemp.Add((hash, tempPath));
            }

            // Remember the temporary files until they are renamed, so an apply that is cut off can clean them up
            // next time (otherwise they would stay in the game folder and show up as External Changes).
            var pendingList = WritePendingTempFiles(toExtractTemp.Select(static x => x.Dest.GetFullPath()));

            try
            {
                await _fileStore.ExtractFiles(toExtractTemp, CancellationToken.None, UpdateStatus);
                for (var i = 0; i < toExtract.Count; i++)
                    System.IO.File.Move(toExtractTemp[i].Dest.GetFullPath(), toExtract[i].Path.GetFullPath(), overwrite: true);
                ClearPendingTempFiles(pendingList);
            }
            catch
            {
                foreach (var (_, tempPath) in toExtractTemp)
                {
                    try { System.IO.File.Delete(tempPath.GetFullPath()); }
                    catch { /* best effort */ }
                }
                ClearPendingTempFiles(pendingList);
                throw;
            }

            var isUnix = _os.IsUnix();
            foreach (var (gamePath, node) in groupings)
            {
                if (!node.Actions.HasFlag(Actions.ExtractToDisk))
                    continue;

                var resolvedPath = gameLocations.ToAbsolutePath(gamePath);
                var writeTimeUtc = new DateTimeOffset(resolvedPath.FileInfo.LastWriteTimeUtc);
                
                // Reuse the old disk state entry if it exists
                if (node.HaveDisk)
                {
                    var id = node.Disk.EntityId;
                    tx.Add(id, DiskStateEntry.Hash, node.Loadout.Hash);
                    tx.Add(id, DiskStateEntry.Size, node.Loadout.Size);
                    tx.Add(id, DiskStateEntry.LastModified, writeTimeUtc);
                }
                else
                {
                    _ = new DiskStateEntry.New(tx, tx.TempId(DiskStateEntry.EntryPartition))
                    {
                        Path = gamePath.ToGamePathParentTuple(gameMetadataId),
                        Hash = node.Loadout.Hash,
                        Size = node.Loadout.Size,
                        LastModified = writeTimeUtc,
                        GameId = gameMetadataId,
                    };
                }


                // And mark them as executable if necessary, on Unix
                if (!isUnix)
                    continue;

                var ext = resolvedPath.Extension.ToString().ToLower();
                if (ext is not ("" or ".sh" or ".bin" or ".run" or ".py" or ".pl" or ".php" or ".rb" or ".out"
                    or ".elf")) continue;

                // Note (Sewer): I don't think we'd ever need anything other than just 'user' execute, but you can never
                // be sure. Just in case, I'll throw in group and other to match 'chmod +x' behaviour.
                var currentMode = resolvedPath.GetUnixFileMode();
                resolvedPath.SetUnixFileMode(currentMode | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute);
            }
        }

        void UpdateStatus((int Current, int Max) progress)
        {
            var (current, max) = progress;
            job?.SetStatus($"({current}/{max}) Extracting files");
        }
    }

    private void ActionDeleteFromDisk(
        Dictionary<GamePath, SyncNode> groupings,
        GameLocations gameLocations,
        ITransaction tx,
        GameInstallMetadataId gameMetadataId,
        HashSet<GamePath> foldersWithDeletedFiles,
        SynchronizeLoadoutJob? job = null)
    {
        var itemIndex = 0;
        
        var deleteFileCount = groupings.Sum(static x => x.Value.Actions.HasFlag(Actions.DeleteFromDisk) ? 1 : 0);
        
        // Delete files from disk
        foreach (var (path, node) in groupings)
        {
            if (!node.Actions.HasFlag(Actions.DeleteFromDisk))
                continue;

            if (itemIndex % 1000f == 0)
                job?.SetStatus($"({itemIndex}/{deleteFileCount}) Deleting files");
            itemIndex++;

            var resolvedPath = gameLocations.ToAbsolutePath(path);
            resolvedPath.Delete();

            // Only delete the entry if we're not going to replace it
            if (!node.Actions.HasFlag(Actions.ExtractToDisk))
            {
                foldersWithDeletedFiles.Add(path.Parent);

                var id = node.Disk.EntityId;
                tx.Retract(id, DiskStateEntry.Path, ((EntityId)gameMetadataId, path.LocationId, path.Path));
                tx.Retract(id, DiskStateEntry.Hash, node.Disk.Hash);
                tx.Retract(id, DiskStateEntry.Size, node.Disk.Size);
                tx.Retract(id, DiskStateEntry.LastModified, new DateTimeOffset(node.Disk.LastModifiedTicks, TimeSpan.Zero));
                tx.Retract(id, DiskStateEntry.Game, (EntityId)gameMetadataId);
            }
        }
    }

    public record struct AddedEntry
    {
        public required LoadoutItem.New LoadoutItem { get; init; }
        public required LoadoutItemWithTargetPath.New LoadoutItemWithTargetPath { get; init; }
        public required LoadoutFile.New LoadoutFileEntry { get; init; }
    }

    private bool ActionIngestFromDisk(Dictionary<GamePath, SyncNode> syncTree, Loadout.ReadOnly loadout, ITransaction tx, ref EntityId? overridesGroupId)
    {
        overridesGroupId ??= GetOrCreateOverridesGroup(tx, loadout);
        var newGroup = true;
        LoadoutItemGroup.ReadOnly? overridesGroup = null;
        if (!overridesGroupId.Value.InPartition(PartitionId.Temp))
        {
            newGroup = false;
            overridesGroup = LoadoutItemGroup.Load(loadout.Db, overridesGroupId.Value);
        }

        var ingestedFiles = false;
        
        foreach (var (path, node) in syncTree)
        {
            if (!node.Actions.HasFlag(Actions.IngestFromDisk))
                continue;

            // If the overrides group is not new, we need to check if the file is already in the overrides group
            if (!newGroup)
            {
                var existingRecord = overridesGroup!.Value.Children
                    .OfTypeLoadoutItemWithTargetPath()
                    .FirstOrOptional(c => c.TargetPath == path);

                if (existingRecord.HasValue)
                {
                    // Update the disk entry
                    tx.Add(node.Disk.EntityId, DiskStateEntry.LastModified, new DateTimeOffset(node.Disk.LastModifiedTicks, TimeSpan.Zero));
                    
                    // Update the file entry
                    tx.Add(existingRecord.Value.Id, LoadoutFile.Hash, node.Disk.Hash);
                    tx.Add(existingRecord.Value.Id, LoadoutFile.Size, node.Disk.Size);
                    
                    // Mark that we ingested a file
                    ingestedFiles = true;
                    
                    // Skip the rest of this process
                    continue;
                }
            }

            // Entry was added
            var id = tx.TempId();
            var loadoutItem = new LoadoutItem.New(tx, id)
            {
                ParentId = overridesGroupId.Value,
                LoadoutId = loadout.Id,
                Name = path.FileName,
            };
            var loadoutItemWithTargetPath = new LoadoutItemWithTargetPath.New(tx, id)
            {
                LoadoutItem = loadoutItem,
                TargetPath = path.ToGamePathParentTuple(loadout.Id),
            };

            _ = new LoadoutFile.New(tx, id)
            {
                LoadoutItemWithTargetPath = loadoutItemWithTargetPath,
                Hash = node.Disk.Hash,
                Size = node.Disk.Size,
            };
            tx.Add(node.Disk.EntityId, DiskStateEntry.LastModified, new DateTimeOffset(node.Disk.LastModifiedTicks, TimeSpan.Zero));
            ingestedFiles = true;
        }

        return ingestedFiles;
    }

    /// <inheritdoc />
    public virtual async Task<Loadout.ReadOnly> Synchronize(Loadout.ReadOnly loadout, SynchronizeLoadoutJob? job = null)
    {
        using var applying = ApplyTracker.Begin();
        RecoverInterruptedApply();
        loadout = loadout.Rebase();
        
        // Update locator IDs before building the sync tree
        loadout = await UpdateLocatorIds(loadout);
        
        // If we are swapping loadouts, then we need to synchronize the previous loadout first to ingest
        // any changes, then we can apply the new loadout.
        if (Sdk.Games.GameInstallMetadata.LastSyncedLoadout.TryGetValue(loadout.Installation, out var lastAppliedId) && lastAppliedId != loadout.Id)
        {
            var prevLoadout = Loadout.Load(loadout.Db, lastAppliedId);
            if (prevLoadout.IsValid())
            {
                await _loadoutManager.DeactivateCurrentLoadout(loadout.InstallationInstance);
                await _loadoutManager.ActivateLoadout(loadout);
                return loadout.Rebase();
            }
        }

        job?.SetStatus("Collecting files");
        var tree = await BuildSyncTree(loadout);
        ProcessSyncTree(tree);
        loadout = await RunActions(tree, loadout, job);

        // Move any override files that now match game files after sync
        loadout = await ReprocessOverrides(loadout);
        return loadout;
    }

    public async Task<GameInstallMetadata.ReadOnly> RescanFiles(GameInstallation gameInstallation)
    {
        // Make sure the file hashes are up to date
        await _fileHashService.GetFileHashesDb();
        return await ReindexState(gameInstallation);
    }

    /// <summary>
    /// All actions, in execution order.
    /// </summary>
    private static readonly Actions[] ActionsInOrder = Enum.GetValues<Actions>().OrderBy(a => (ushort)a).ToArray();

    /// <summary>
    /// Returns true if the given hash has been archived.
    /// </summary>
    protected bool HaveArchive(Hash hash)
    {
        return _fileStore.HaveFile(hash).Result;
    }

    /// <summary>
    /// Returns true if the loadout state doesn't match the last scanned disk state.
    /// </summary>
    public bool ShouldSynchronize(Loadout.ReadOnly loadout, IEnumerable<PathPartPair> previousDiskState, IEnumerable<PathPartPair> lastScannedDiskState)
    {
        var syncTree = BuildSyncTree(lastScannedDiskState, previousDiskState, loadout);
        // Process the sync tree to get the actions populated in the nodes
        ProcessSyncTree(syncTree);
        
        return syncTree.Any(n => n.Value.Actions != Actions.DoNothing);
    }
    
    /// <inheritdoc />
    public FileDiffTree LoadoutToDiskDiff(Loadout.ReadOnly loadout, List<PathPartPair> previousDiskState, List<PathPartPair> lastScannedDiskState)
    {
        var syncTree = BuildSyncTree(lastScannedDiskState, previousDiskState, loadout);
        // Process the sync tree to get the actions populated in the nodes
        ProcessSyncTree(syncTree);

        List<KeyValuePair<GamePath, DiskDiffEntry>> diffs = [];

        foreach (var (path, node) in syncTree)
        {
            var syncNode = node;
            var actions = syncNode.Actions;
            DiskDiffEntry entry;
            
            if (actions.HasFlag(Actions.DoNothing))
            {
                entry = new DiskDiffEntry
                {
                    Hash = node.Loadout.Hash,
                    Size = node.Loadout.Size,
                    ChangeType = FileChangeType.None,
                    GamePath = path,
                };
                diffs.Add(KeyValuePair.Create(path, entry));
            }
            else if (actions.HasFlag(Actions.WarnOfUnableToExtract))
            {
                entry = new DiskDiffEntry
                {
                    Hash = node.Loadout.Hash,
                    Size = node.Loadout.Size,
                    ChangeType = FileChangeType.Added,
                    GamePath = path,
                };
            }
            else if (actions.HasFlag(Actions.ExtractToDisk))
            {
                entry = new DiskDiffEntry
                {
                    Hash = node.Loadout.Hash,
                    Size = node.Loadout.Size,
                    // If paired with a delete action, this is a modified file not a new one
                    ChangeType = actions.HasFlag(Actions.DeleteFromDisk) ? FileChangeType.Modified : FileChangeType.Added,
                    GamePath = path,
                };
            }
            else if (actions.HasFlag(Actions.DeleteFromDisk))
            {
                entry = new DiskDiffEntry
                {
                    Hash = node.Disk.Hash,
                    Size = node.Disk.Size,
                    ChangeType = FileChangeType.Removed,
                    GamePath = path,
                };
            }
            else if (actions.HasFlag(Actions.IngestFromDisk))
            {
                // File is already on disk and will not be changed
                entry = new DiskDiffEntry
                {
                    Hash = node.Disk.Hash,
                    Size = node.Disk.Size,
                    ChangeType = FileChangeType.None,
                    GamePath = path,
                };
            }
            else if (actions.HasFlag(Actions.AddReifiedDelete))
            {
                // File is not on disk and will not end up on disk, so don't show it
                continue;
            }
            else
            {
                // This really should become some sort of error state
                entry = new DiskDiffEntry
                {
                    Hash = Hash.Zero,
                    Size = Size.Zero,
                    ChangeType = FileChangeType.None,
                    GamePath = path,
                };
            }
            
            diffs.Add(KeyValuePair.Create(path, entry));
        }

        return FileDiffTree.Create(diffs);
    }

    /// <summary>
    /// Backs up any new files in the loadout.
    ///
    /// </summary>
    public virtual async Task ActionBackupNewFiles(GameInstallation installation, GameInstallMetadataId installMetadataId, Dictionary<GamePath, SyncNode> files, SynchronizeLoadoutJob? job = null)
    {
        // During ingest, new files that haven't been seen before are fed into the game's synchronizer to convert a
        // DiskStateEntry (hash, size, path) into some sort of LoadoutItem. By default, these are converted into a "LoadoutFile".
        // All Loadoutfile does, is say that this file is copied from the downloaded archives, that is, it's not generated
        // by any extension system.
        //
        // So the problem is, the ingest process has tagged all these new files as coming from the downloads, but likely
        // they've never actually been copied/compressed into the download folders. So if we need to restore them they won't exist.
        //
        // If a game wants other types of files to be backed up, they could do so with their own logic. But backing up a
        // IGeneratedFile is pointless, since when it comes time to restore that file we'll call file.Generate on it since
        // it's a generated file.

        // TODO: This may be slow for very large games when other games/mods already exist.
        // Backup the files that are new or changed
        var archivedFiles = new ConcurrentBag<ArchivedFileEntry>();
        var pinnedFileHashes = new ConcurrentBag<Hash>();
        await Parallel.ForEachAsync(files, async (item, _) =>
            {
                var (gamePath, node) = item;
                if (!node.Actions.HasFlag(Actions.BackupFile))
                    return;

                var path = installation.Locations.ToAbsolutePath(gamePath);
                Debug.Assert(node.HaveDisk, "Node must have a disk entry to backup");
                
                if (await _fileStore.HaveFile(node.Disk.Hash))
                    return;
                
                var archivedFile = new ArchivedFileEntry
                {
                    Size = node.Disk.Size,
                    Hash = node.Disk.Hash,
                    StreamFactory = new NativeFileStreamFactory(path),
                };

                archivedFiles.Add(archivedFile);
                
                // TODO: We should only pin game files, not override files as well.
                // This check does not work as intended because the winning files is going to be a Loadout one, not a game one.
                // if (node.SourceItemType == LoadoutSourceItemType.Game)
                pinnedFileHashes.Add(archivedFile.Hash);
            }
        );

        // Afterburn: there used to be a hard 5 GB cap here that threw and blocked every Apply when a game folder held
        // more unmanaged files than that (big manual mod setups easily pass 30 GB). The file store now checks for real
        // free disk space instead, and the backup is written in chunks so no single archive gets huge.
        var totalSize = archivedFiles.Sum(static x => x.Size);
        if (totalSize > MaximumBackupSize)
        {
            Logger.LogInformation(
                "Backing up {FileCount} files ({TotalSize}) found in the game folder; this can take a while",
                archivedFiles.Count,
                totalSize
            );
        }

        // PERFORMANCE: We deduplicate above with the HaveFile call.
        // Afterburn: report progress so a long first backup doesn't look stuck.
        var doneSize = Size.Zero;
        var doneFiles = 0;
        var totalFiles = archivedFiles.Count;
        if (totalFiles > 0) job?.SetStatus($"Backing up files: 0 of {FormatSize(totalSize)}");
        foreach (var chunk in ChunkBySize(archivedFiles, BackupChunkSize))
        {
            await _fileStore.BackupFiles(chunk, deduplicate: false);
            doneFiles += chunk.Count;
            foreach (var file in chunk) doneSize += file.Size;
            job?.SetStatus($"Backing up files: {FormatSize(doneSize)} of {FormatSize(totalSize)} ({doneFiles:N0}/{totalFiles:N0} files)");
        }

        // Pin the files to avoid garbage collection.
        using var tx = Connection.BeginTransaction();
        foreach (var hash in pinnedFileHashes)
        {
            _ = new GameBackedUpFile.New(tx)
            {
                GameInstallId = installMetadataId,
                Hash = hash,
            };
        }
        await tx.Commit();
    }

    /// <summary>
    /// Reindex the state of the game, running a transaction if changes are found
    /// </summary>
    public async Task<GameInstallMetadata.ReadOnly> ReindexState(GameInstallation installation)
    {        
        using var _ = await _lock.LockAsync();

        var metadata = _gameRegistry.ForceGetMetadata(installation);
        using var tx = Connection.BeginTransaction();

        // Index the state
        var changed = await ReindexState(metadata, installation, tx);

        if (!metadata.Contains(Sdk.Games.GameInstallMetadata.InitialDiskStateTransaction))
        {
            // No initial state, so set this transaction as the initial state
            changed = true;
            tx.Add(metadata.Id, Sdk.Games.GameInstallMetadata.InitialDiskStateTransaction, EntityId.From(TxId.Tmp.Value));
        }

        if (changed)
        {
            tx.Add(metadata, Sdk.Games.GameInstallMetadata.LastScannedDiskStateTransactionId, EntityId.From(TxId.Tmp.Value));
            await tx.Commit();
        }

        return GameInstallMetadata.Load(Connection.Db, metadata);
    }

    private FrozenDictionary<GamePath, DiskStateEntry.ReadOnly> GetDiskState(GameInstallMetadata.ReadOnly gameInstallMetadata)
    {
        var entities = DiskStateEntry.FindByGame(gameInstallMetadata.Db, gameInstallMetadata);
        var result = new Dictionary<GamePath, DiskStateEntry.ReadOnly>(capacity: entities.Count);

        foreach (var entity in entities)
        {
            GamePath gamePath = entity.Path;
            ref var entry = ref CollectionsMarshal.GetValueRefOrAddDefault(result, gamePath, out var isDuplicate);
            if (isDuplicate)
            {
                Logger.LogWarning("Duplicate path in disk state: `{Path}`", gamePath);
            }

            entry = entity;
        }

        return result.ToFrozenDictionary();
    }

    /// <summary>
    /// Reindex the state of the game
    /// </summary>
    private async Task<bool> ReindexState(GameInstallMetadata.ReadOnly metadata, GameInstallation installation, ITransaction tx)
    {
        var previousState = GetDiskState(metadata);

        var indexGameResult = await _gameLocationsService.IndexGame(
            installation: installation,
            previousDiskState: previousState,
            filter: GamePathFilter,
            cancellationToken: CancellationToken.None
        );

        foreach (var (gamePath, result) in indexGameResult.NewFiles)
        {
            _ = new DiskStateEntry.New(tx, tx.TempId(DiskStateEntry.EntryPartition))
            {
                Path = gamePath.ToGamePathParentTuple(metadata.Id),
                Hash = result.Hash,
                Size = result.Size,
                LastModified = result.LastModified,
                GameId = metadata.Id,
            };
        }

        foreach (var (gamePath, result) in indexGameResult.ModifiedFiles)
        {
            var didFind = previousState.TryGetValue(gamePath, out var previousDiskStateEntry);
            Debug.Assert(didFind, "modified file should be in previous state");

            tx.Add(previousDiskStateEntry.Id, DiskStateEntry.Size, result.Size);
            tx.Add(previousDiskStateEntry.Id, DiskStateEntry.Hash, result.Hash);
            tx.Add(previousDiskStateEntry.Id, DiskStateEntry.LastModified, result.LastModified);
        }

        foreach (var gamePath in indexGameResult.RemovedFiles)
        {
            var didFind = previousState.TryGetValue(gamePath, out var previousDiskStateEntry);
            Debug.Assert(didFind, "modified file should be in previous state");

            tx.Delete(previousDiskStateEntry.Id, recursive: false);
        }

        var hasChanged = indexGameResult.NewFiles.Count != 0 || indexGameResult.ModifiedFiles.Count != 0 || indexGameResult.RemovedFiles.Count != 0;
        if (!hasChanged) return false;

        tx.Add(metadata.Id, GameInstallMetadata.LastScannedDiskStateTransaction, EntityId.From(TxId.Tmp.Value));
        return true;
    }

    public async ValueTask BuildProcessRun(Loadout.ReadOnly loadout, GameInstallMetadata.ReadOnly state, CancellationToken cancellationToken)
    {
        var diskStateEntries = DiskStateEntry.FindByGame(state.Db, state);
        var tree = BuildSyncTree(DiskStateToPathPartPair(diskStateEntries), DiskStateToPathPartPair(diskStateEntries), loadout);
        ProcessSyncTree(tree);
        await RunActions(tree, loadout);
    }

    /// <inheritdoc />
    public virtual bool IsIgnoredBackupPath(GamePath path) => false;

    /// <summary>
    /// Whether to ignore the file at the given path when indexing.
    /// </summary>
    /// <remarks>
    /// Files ignored by this method will not be included in the sync tree. Prefer not including
    /// the path in the first place instead of using this method.
    /// </remarks>
    protected virtual IGamePathFilter GamePathFilter { get; } = Synchronizers.GamePathFilters.Empty;

    /// <summary>
    /// Gets a set of files intrinsic to this game. Such as mod order files, preference files, etc.
    /// These files will not be backed up and will not be included in the loadout directly. Instead, they are
    /// generated at sync time by calling the implementations of the files themselves. 
    /// </summary>
    public virtual Dictionary<GamePath, IIntrinsicFile> IntrinsicFiles(Loadout.ReadOnly loadout)
    {
        return new();
    }


    #region Afterburn: local game files

    /// <summary>
    /// The game's own files: from the downloaded game-file database when it knows this install, otherwise from
    /// Afterburn's record of the user's game folder (<see cref="LocalGameFile"/>).
    /// </summary>
    protected List<GameFileRecord> GameFilesWithLocalFallback(GameInstallMetadata.ReadOnly metadata, GameStore store, LocatorId[] locatorIds)
    {
        var known = _fileHashService.GetGameFiles((store, locatorIds)).ToList();
        if (known.Count > 0) return known;

        return LocalGameFile.FindByGame(metadata.Db, metadata)
            .Select(file => new GameFileRecord
            {
                Path = file.Path,
                Hash = file.Hash,
                Size = file.Size,
                MinimalHash = default,
            })
            .ToList();
    }

    /// <summary>
    /// The key a record of local game files is taken for: the store plus the game version (its locator IDs).
    /// </summary>
    internal static string LocalGameFilesKey(GameStore store, IEnumerable<LocatorId> locatorIds)
        => store.Value + ":" + string.Join(",", locatorIds.Select(id => id.Value).Order(StringComparer.Ordinal));

    /// <summary>
    /// For installs the downloaded game-file database doesn't cover (Starfield, every Xbox / Game Pass install),
    /// record which files are the game's own (in the game folder, and the settings and other files already in its
    /// other folders), so they're never deleted and "reset" keeps them.
    /// Taken the first time the install is synchronized, and again whenever the game version changes. Files that
    /// belong to a mod in any of this game's loadouts are never recorded as game files.
    /// </summary>
    protected async Task EnsureLocalGameFiles(GameInstallMetadata.ReadOnly metadata, Loadout.ReadOnly loadout, List<PathPartPair> diskState)
    {
        try
        {
            var store = metadata.Store;
            var locatorIds = loadout.LocatorIds.ToArray();
            if (_fileHashService.GetGameFiles((store, locatorIds)).Any()) return;

            var db = Connection.Db;
            var baseKey = LocalGameFilesKey(store, locatorIds);
            string? version = null;
            try
            {
                var installation = loadout.InstallationInstance;
                var local = installation.Game.GetLocalVersion(installation);
                if (local.HasValue) version = local.Value.ToString();
            }
            catch (Exception e)
            {
                Logger.LogDebug(e, "Couldn't read the installed version of {Game}", metadata.Name);
            }

            var key = version is null ? baseKey : baseKey + "@" + version;
            var existing = LocalGameFile.FindByGame(db, metadata.Id).ToArray();
            if (existing.Length > 0)
            {
                if (existing.All(e => e.GameVersionKey == key)) return;
                // The version couldn't be read this time: don't take the record again just because of that.
                if (version is null && existing.All(e => e.GameVersionKey == baseKey || e.GameVersionKey.StartsWith(baseKey + "@", StringComparison.Ordinal))) return;
            }

            // Files a mod puts on disk right now: what's on disk at those paths is the mod's file, not the game's. Only
            // the mods applied last time count (enabled ones that win), and only when the file on disk is that mod's
            // version, so a disabled mod or a mod in another loadout never hides a game file.
            var modFiles = new Dictionary<GamePath, Hash>();
            var appliedId = Sdk.Games.GameInstallMetadata.LastSyncedLoadout.TryGetValue(metadata, out var lastId) ? lastId : loadout.Id;
            var applied = Loadout.Load(db, appliedId);
            if (applied.IsValid())
            {
                foreach (var tuple in WinningFilesQuery(db, applied))
                {
                    if (ToItemType(tuple.ItemType) != LoadoutSourceItemType.Loadout) continue;
                    var item = LoadoutItem.Load(db, tuple.Id);
                    if (item.Contains(LoadoutItem.Parent) && LoadoutOverridesGroup.Load(db, item.ParentId).IsValid()) continue;
                    modFiles[new GamePath(tuple.Location, tuple.Path)] = tuple.Hash;
                }
            }

            var oldRecords = new Dictionary<GamePath, LocalGameFile.ReadOnly>();
            foreach (var old in existing) oldRecords.TryAdd(old.Path, old);

            using var tx = Connection.BeginTransaction();
            foreach (var old in existing)
                tx.Delete(old.Id, recursive: false);

            var count = 0;
            foreach (var (path, part) in diskState)
            {
                if (GamePathFilter.ShouldFilter(path)) continue;

                var hash = part.Hash;
                var size = part.Size;
                if (modFiles.TryGetValue(path, out var modHash) && modHash == part.Hash)
                {
                    // A mod's file is on disk here; keep what was recorded for the game's own file, if anything.
                    if (!oldRecords.TryGetValue(path, out var old)) continue;
                    hash = old.Hash;
                    size = old.Size;
                }

                _ = new LocalGameFile.New(tx)
                {
                    Path = path.ToGamePathParentTuple(metadata.Id),
                    Hash = hash,
                    Size = size,
                    GameId = metadata.Id,
                    GameVersionKey = key,
                };
                count++;
            }

            await tx.Commit();
            Logger.LogInformation("Recorded {Count} game files for {Game} ({Key}): the game file database doesn't cover this install", count, metadata.Name, key);
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Couldn't record the game's own files for {Game}", metadata.Name);
        }
    }

    #endregion

    /// <inheritdoc />
    public virtual Task AfterUnmanage(GameInstallation installation) => Task.CompletedTask;

    public virtual async Task ResetToOriginalGameState(GameInstallation installation, LocatorId[] locatorIds)
    {
        var metadata = await ReindexState(installation);
        // Afterburn: use the recorded game files when the game-file database knows nothing about this install
        var gameState = GameFilesWithLocalFallback(metadata, installation.LocatorResult.Store, locatorIds);

        var diskStateEntries = DiskStateEntry.FindByGame(metadata.Db, metadata);

        List<PathPartPair> diskState = [];

        foreach (var diskFile in diskStateEntries)
        {
            diskState.Add(new PathPartPair(diskFile.Path, new SyncNodePart
            {   
                EntityId = diskFile.Id,
                Hash = diskFile.Hash,
                Size = diskFile.Size,
                LastModifiedTicks = diskFile.LastModified.UtcTicks,
            }));
        }

        Dictionary<GamePath, SyncNode> desiredState = new();

        foreach (var gameFile in gameState)
        {
            var part = new SyncNodePart
            {
                Hash = gameFile.Hash,
                Size = gameFile.Size,
                LastModifiedTicks = 0,
            };
            var syncNode = new SyncNode
            {
                Loadout = part,
                SourceItemType = LoadoutSourceItemType.Game,
            };
            desiredState.Add(gameFile.Path, syncNode);
        }

        // Merge the states into a tree. Passing in the current state as the current and previous state. 
        // This fakes the synchronizer into thinking that there are no changes on disk and we only want to do a
        // hard reset to the desired state.
        MergeStates(diskState, diskState, desiredState);
        
        // Process the tree
        ProcessSyncTree(desiredState);

        // Run the groupings
        await RunActions(desiredState, installation);
    }
}

#endregion
