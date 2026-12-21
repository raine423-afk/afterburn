using System.Collections.Immutable;
using DynamicData.Kernel;
using Microsoft.Extensions.DependencyInjection;
using Mutagen.Bethesda.Plugins;
using Mutagen.Bethesda.Plugins.Records;
using NexusMods.Abstractions.Diagnostics.Emitters;
using NexusMods.Abstractions.Games;
using NexusMods.Abstractions.Library.Installers;
using NexusMods.Abstractions.Loadouts.Synchronizers;
using NexusMods.Games.CreationEngine.Abstractions;
using NexusMods.Games.CreationEngine.Emitters;
using NexusMods.Games.CreationEngine.Installers;
using NexusMods.Games.CreationEngine.Xbox;
using NexusMods.Games.FOMOD;
using NexusMods.Hashing.xxHash3;
using NexusMods.Paths;
using NexusMods.Sdk.FileStore;
using NexusMods.Sdk.Games;
using NexusMods.Sdk.IO;

namespace NexusMods.Games.CreationEngine.Starfield;

/// <summary>
/// Afterburn: Starfield support (Steam and Xbox / Game Pass), built on the Creation Engine code from the original
/// Nexus Mods app.
/// </summary>
public class Starfield : ICreationEngineGame, IGameData<Starfield>
{
    private readonly IStreamSourceDispatcher _streamSource;

    public static GameId GameId { get; } = GameId.From("CreationEngine.Starfield");
    public static string DisplayName => "Starfield";
    public static Optional<Sdk.NexusModsApi.NexusModsGameId> NexusModsGameId => Sdk.NexusModsApi.NexusModsGameId.From(4187);

    public StoreIdentifiers StoreIdentifiers { get; } = new(GameId)
    {
        SteamAppIds = [1716740u],
        XboxPackageIdentifiers = ["BethesdaSoftworks.ProjectGold"],
    };

    public IStreamFactory IconImage { get; } = new EmbeddedResourceStreamFactory<Starfield>("NexusMods.Games.CreationEngine.Resources.Starfield.thumbnail.webp");
    public IStreamFactory TileImage { get; } = new EmbeddedResourceStreamFactory<Starfield>("NexusMods.Games.CreationEngine.Resources.Starfield.tile.webp");

    private readonly Lazy<ILoadoutSynchronizer> _synchronizer;
    public ILoadoutSynchronizer Synchronizer => _synchronizer.Value;
    public ILibraryItemInstaller[] LibraryItemInstallers { get; }
    private readonly Lazy<ISortOrderManager> _sortOrderManager;
    public ISortOrderManager SortOrderManager => _sortOrderManager.Value;
    public IDiagnosticEmitter[] DiagnosticEmitters { get; }

    public Starfield(IServiceProvider provider)
    {
        _streamSource = provider.GetRequiredService<IStreamSourceDispatcher>();

        _synchronizer = new Lazy<ILoadoutSynchronizer>(() => new StarfieldSynchronizer(provider, this));
        _sortOrderManager = new Lazy<ISortOrderManager>(() =>
        {
            var sortOrderManager = provider.GetRequiredService<SortOrderManager>();
            sortOrderManager.RegisterSortOrderVarieties([], this);
            return sortOrderManager;
        });

        DiagnosticEmitters =
        [
            new MissingMasterEmitter(this),
            new StarfieldHealthEmitter(),
        ];

        LibraryItemInstallers =
        [
            FomodXmlInstaller.Create(provider, new GamePath(LocationId.Game, "Data")),
            StarfieldInstallers.CreateStopPatternInstaller(provider),
        ];
    }

    public ImmutableDictionary<LocationId, AbsolutePath> GetLocations(IFileSystem fileSystem, GameLocatorResult gameLocatorResult)
    {
        return new Dictionary<LocationId, AbsolutePath>()
        {
            { LocationId.Game, gameLocatorResult.Path },
            { LocationId.AppData, fileSystem.GetKnownPath(KnownPath.LocalApplicationDataDirectory) / "Starfield" },
            { LocationId.Preferences, fileSystem.GetKnownPath(KnownPath.MyGamesDirectory) / "Starfield" },
        }.ToImmutableDictionary();
    }

    public GamePath GetPrimaryFile(GameInstallation installation) => StarfieldKnownPaths.GameExe;

    /// <summary>
    /// Afterburn: the Xbox version's Starfield.exe is encrypted, so its version comes from appxmanifest.xml instead
    /// (as Vortex does). Steam's comes from the exe.
    /// </summary>
    public Optional<Version> GetLocalVersion(GameInstallation installation)
    {
        if (installation.LocatorResult.Store == GameStore.XboxGamePass)
        {
            try
            {
                var manifest = installation.Locations.ToAbsolutePath(StarfieldKnownPaths.AppxManifest);
                var version = XboxAppManifest.Parse(File.ReadAllText(manifest.ToString())).Version;
                return version is null ? Optional<Version>.None : version;
            }
            catch (Exception)
            {
                return Optional<Version>.None;
            }
        }

        try
        {
            var exe = installation.Locations.ToAbsolutePath(StarfieldKnownPaths.GameExe);
            return exe.FileInfo.GetFileVersionInfo().ProductVersion;
        }
        catch (Exception)
        {
            return Optional<Version>.None;
        }
    }

    public async ValueTask<IMod?> ParsePlugin(Hash hash, RelativePath? name = null)
    {
        var fileName = name?.FileName.ToString() ?? "unknown.esm";
        var key = ModKey.FromFileName(fileName);
        await using var stream = await _streamSource.OpenAsync(hash);
        if (stream is null) return null;
        return ParsePluginHeader(stream, key);
    }

    /// <summary>
    /// Afterburn: reads a Starfield plugin's header (masters and flags) from a stream.
    /// </summary>
    public static IMod ParsePluginHeader(Stream stream, ModKey key) => StarfieldPluginHeaderReader.Read(stream, key);

    public GamePath PluginsFile => StarfieldKnownPaths.PluginsFile;

    /// <summary>
    /// Afterburn: Starfield reads plugins from the install's Data folder and from Documents\My Games\Starfield\Data.
    /// A plugin in My Games\Data only loads when the install's Data has one with the same name, and then the My Games
    /// copy wins (LOOT's libloadorder).
    /// </summary>
    public IReadOnlyList<GamePath> PluginFolders { get; } = [KnownPaths.Data, StarfieldKnownPaths.MyGamesData];

    /// <summary>
    /// Afterburn: the plugins Starfield always loads first, in this order (LOOT's libloadorder 18.8.2, tested on
    /// 1.16.236). SFBGS005.esm is not a real file.
    /// </summary>
    public static readonly IReadOnlyList<string> ImplicitPlugins =
    [
        "Starfield.esm",
        "Constellation.esm",
        "OldMars.esm",
        "ShatteredSpace.esm",
        "SFBGS003.esm",
        "SFBGS004.esm",
        "SFBGS006.esm",
        "SFBGS007.esm",
        "SFBGS008.esm",
        "SFBGS00D.esm",
        "SFBGS047.esm",
        "SFBGS050.esm",
    ];

    private static readonly HashSet<string> ImplicitPluginSet = new(ImplicitPlugins, StringComparer.OrdinalIgnoreCase);

    public static bool IsImplicitPlugin(string fileName) => ImplicitPluginSet.Contains(fileName);

    public bool IsImplicitlyActive(ModKey plugin) => IsImplicitPlugin(plugin.FileName.String);
}
