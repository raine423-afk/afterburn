using Mutagen.Bethesda.Plugins;
using Mutagen.Bethesda.Plugins.Records;
using NexusMods.Abstractions.Games;
using NexusMods.Hashing.xxHash3;
using NexusMods.Paths;
using NexusMods.Sdk.Games;

namespace NexusMods.Games.CreationEngine.Abstractions;

/// <summary>
/// A common interface for all games that use the creation engine.
/// </summary>
public interface ICreationEngineGame : IGame
{
    public GamePath PluginsFile { get; }

    /// <summary>
    /// Parse a plugin file. Currently, this loads only the header of the file, in the future
    /// we can add flags to load specific groups
    /// </summary>
    public ValueTask<IMod?> ParsePlugin(Hash hash, RelativePath? name = null);

    /// <summary>
    /// Afterburn: folders the game loads plugins from.
    /// </summary>
    public IReadOnlyList<GamePath> PluginFolders => [KnownPaths.Data];

    /// <summary>
    /// Afterburn: plugins the game always loads by itself (the base game and official add-ons). They count as present
    /// even when they are stored somewhere else (on Xbox the add-ons are separate packages).
    /// </summary>
    public bool IsImplicitlyActive(ModKey plugin) => false;
}
