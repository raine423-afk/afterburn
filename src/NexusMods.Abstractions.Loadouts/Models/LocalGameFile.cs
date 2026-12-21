using NexusMods.MnemonicDB.Abstractions;
using NexusMods.MnemonicDB.Abstractions.Attributes;
using NexusMods.MnemonicDB.Abstractions.Models;
using NexusMods.Sdk.Games;
using NexusMods.Sdk.Hashes;

namespace NexusMods.Abstractions.Loadouts;

/// <summary>
/// Afterburn: a file that belongs to the game itself, recorded from the user's own game folder. Used for games and
/// stores the downloaded game-hashes database doesn't cover (Starfield, and every Xbox / Game Pass install), so
/// Afterburn still knows which files are the game's: they are never removed, and "reset to the original game" puts
/// them back. Mods' files are never recorded here.
/// </summary>
public partial class LocalGameFile : IModelDefinition
{
    private const string Namespace = "NexusMods.Loadouts.LocalGameFile";

    /// <summary>
    /// The path of the file (always in the Game location).
    /// </summary>
    public static readonly GamePathParentAttribute Path = new(Namespace, nameof(Path));

    /// <summary>
    /// The hash of the file when it was recorded.
    /// </summary>
    public static readonly HashAttribute Hash = new(Namespace, nameof(Hash));

    /// <summary>
    /// The size of the file (in bytes) when it was recorded.
    /// </summary>
    public static readonly SizeAttribute Size = new(Namespace, nameof(Size));

    /// <summary>
    /// The game installation the file belongs to.
    /// </summary>
    public static readonly ReferenceAttribute<Sdk.Games.GameInstallMetadata> Game = new(Namespace, nameof(Game));

    /// <summary>
    /// The game version (its locator IDs, joined) the record was taken for; a different value means the game was
    /// updated and the record is taken again.
    /// </summary>
    public static readonly StringAttribute GameVersionKey = new(Namespace, nameof(GameVersionKey));
}
