using NexusMods.Abstractions.Library.Installers;
using NexusMods.Games.CreationEngine.Installers;
using NexusMods.Paths;
using NexusMods.Sdk.Games;

namespace NexusMods.Games.CreationEngine.Starfield;

/// <summary>
/// Afterburn: how Starfield mods are laid out, from a sample of 705 Nexus Mods archives plus Vortex's and MO2's rules.
/// </summary>
public static class StarfieldInstallers
{
    /// <summary>
    /// Folders that live directly in Starfield's Data folder (vanilla ones and those used by common frameworks).
    /// </summary>
    public static readonly string[] DataFolders =
    [
        "textures", "meshes", "geometries", "materials", "interface", "scripts", "sound", "sounds", "strings",
        "video", "sfse", "terrain", "particles", "planetdata", "shadersfx", "lodsettings", "facegen", "music",
        "naf", "saf", "osf", "mcm",
    ];

    /// <summary>
    /// Files that go next to Starfield.exe instead of into Data (paths relative to the mod's top folder).
    /// </summary>
    public static readonly string[] EngineFiles =
    [
        // Starfield Script Extender (Steam only)
        @"^sfse_loader\.exe$",
        @"^sfse_\d+_\d+_\d+\.dll$",
        // DLL proxies used by ASI loaders, ReShade, DXVK, frame generation and achievement enablers
        @"^(d3d8|d3d9|d3d10|d3d11|d3d12|d3d12core|dxgi|ddraw|dinput|dinput8|dsound|version|winmm|winhttp|wininet|msacm32|msvfw32|xlive|bink2w64|bink2w64hooked|vorbisfile|vcruntime140_1)\.dll$",
        // ASI mods (Ultimate ASI Loader reads the game folder and a "Plugins" folder next to it)
        @"^[^/]+\.asi$",
        @"^plugins/[^/]+\.(asi|ini)$",
        @"^(streamline|reshade-shaders)/",
        @"^(dxvk\.conf|reshade\.ini|bink2w64\.ini|global\.ini)$",
        // Graphics presets (e.g. "Performance Optimizations" ships Ultra.ini) live next to Starfield.exe
        @"^(low|medium|high|ultra)\.ini$",
        // Console batch files at the mod's top: the game's "bat" command looks next to Starfield.exe (as in Vortex)
        @"^[^/]+\.txt$",
    ];

    /// <summary>
    /// Files some mods ship for the Documents\My Games\Starfield folder.
    /// </summary>
    public static readonly (string Pattern, GamePath Target)[] OtherTargets =
    [
        (@"(^|/)(documents/)?my games/starfield/(?<rest>.+)$", new GamePath(LocationId.Preferences, "")),
        (@"(^|/)mygamesstarfield/(?<rest>.+)$", new GamePath(LocationId.Preferences, "")),
    ];

    /// <summary>
    /// The script extender's source code and readmes aren't needed in the game, and the game's own settings files must
    /// not be replaced.
    /// </summary>
    public static readonly string[] SkipPatterns =
    [
        @"(^|/)sfse_\d+_\d+_\d+/src/",
        @"(^|/)sfse_(readme|whatsnew)\.txt$",
        // A mod's own readme, changelog or licence at the top of its archive isn't a console batch file; it would
        // only clutter the folder next to Starfield.exe.
        @"^(read[ _-]?me|changelog|change[ _-]?log|changes|license|licence|credits|install|installation|instructions)[^/]*\.txt$",
        // A mod's copy of the game's settings files would replace the player's whole file. Afterburn adds the settings
        // mods need for loose files itself.
        @"(^|/)(starfieldcustom|starfieldprefs|starfield)\.ini$",
    ];

    public static StopPatternInstaller CreateStopPatternInstaller(IServiceProvider provider)
    {
        return new StopPatternInstaller(provider)
        {
            GameId = Starfield.GameId,
            GameAliases = ["Starfield", "root", "Starfield root"],
            TopLevelDirs = DataFolders,
            StopPatterns = [],
            EngineFiles = EngineFiles,
            OtherTargets = OtherTargets,
            SkipPatterns = SkipPatterns,
        }.Build();
    }
}
