using NexusMods.Sdk.Games;

namespace NexusMods.Games.CreationEngine.Starfield;

/// <summary>
/// Afterburn: well-known Starfield paths.
/// </summary>
public static class StarfieldKnownPaths
{
    /// <summary>
    /// The load order file, %LOCALAPPDATA%\Starfield\Plugins.txt (the same for Steam and Xbox).
    /// </summary>
    public static readonly GamePath PluginsFile = new(LocationId.AppData, "Plugins.txt");

    /// <summary>
    /// Documents\My Games\Starfield\Data. Starfield also reads files from here, and they win over the install's Data.
    /// </summary>
    public static readonly GamePath MyGamesData = new(LocationId.Preferences, "Data");

    /// <summary>
    /// Documents\My Games\Starfield\StarfieldCustom.ini.
    /// </summary>
    public static readonly GamePath CustomIni = new(LocationId.Preferences, "StarfieldCustom.ini");

    /// <summary>
    /// The game's own default settings, in the install folder (never changed by Afterburn).
    /// </summary>
    public static readonly GamePath GameIni = new(LocationId.Game, "Starfield.ini");

    /// <summary>
    /// Optional list of plugins that load early. The copy in My Games replaces the one in the install folder.
    /// </summary>
    public static readonly GamePath MyGamesCcc = new(LocationId.Preferences, "Starfield.ccc");
    public static readonly GamePath GameCcc = new(LocationId.Game, "Starfield.ccc");

    /// <summary>
    /// Starfield Script Extender loader (Steam only).
    /// </summary>
    public static readonly GamePath SFSELoader = new(LocationId.Game, "sfse_loader.exe");

    /// <summary>
    /// The game executable.
    /// </summary>
    public static readonly GamePath GameExe = new(LocationId.Game, "Starfield.exe");

    /// <summary>
    /// Xbox / Microsoft Store package manifest, next to Starfield.exe in the Content folder.
    /// </summary>
    public static readonly GamePath AppxManifest = new(LocationId.Game, "appxmanifest.xml");
}
