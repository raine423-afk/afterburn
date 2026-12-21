using NexusMods.Abstractions.Library.Installers;
using NexusMods.Games.CreationEngine.Installers;

namespace NexusMods.Games.CreationEngine.Starfield;

/// <summary>
/// Afterburn: the Starfield mod installer settings (filled in properly in a later step).
/// </summary>
public static class StarfieldInstallers
{
    public static ILibraryItemInstaller CreateStopPatternInstaller(IServiceProvider provider)
    {
        return new StopPatternInstaller(provider)
        {
            GameId = Starfield.GameId,
            GameAliases = ["Starfield"],
            TopLevelDirs = KnownPaths.CommonTopLevelFolders,
            StopPatterns = ["(^|/)sfse(/|$)"],
            EngineFiles = [@"sfse_loader\.exe", @"sfse_.*\.dll"],
        }.Build();
    }
}
