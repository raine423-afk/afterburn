using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

using NexusMods.Abstractions.Library.Installers;
using NexusMods.Abstractions.Loadouts;
using NexusMods.MnemonicDB.Abstractions;
using NexusMods.Paths;
using NexusMods.Sdk;
using NexusMods.Sdk.Games;
using NexusMods.Sdk.Library;
using NexusMods.Sdk.Loadouts;

namespace NexusMods.Games.CreationEngine.Installers;

/// <summary>
/// Installer class for Creation Engine games (Skyrim, Fallout, etc.) that handles mod installation based on file/folder patterns.
/// 
/// This installer analyzes mod archives and installs files to appropriate locations based on configured patterns:
/// - Most mod files are installed to the game's Data folder
/// - Engine files (like script extenders) are installed to the game's root folder
/// - Handles common mod packaging variations like nested Data folders or game folder aliases
/// 
/// Key features:
/// - Detects and properly handles various mod archive structures
/// - Supports game-specific file extensions (.esp, .esm, etc.)
/// - Handles script extender and engine file installations
/// - Configurable patterns for determining file destinations
/// - Supports multiple game folder name aliases
/// - Handles common mod folder structures (meshes, textures, etc.)
/// 
/// Usage:
/// 1. Configure the installer with game-specific settings (file patterns, folders, etc.)
/// 2. Call Build() to optimize the installer
/// 3. The installer will automatically handle mod installations based on the configured patterns
/// </summary>
public class StopPatternInstaller(IServiceProvider serviceProvider) : ALibraryArchiveInstaller(serviceProvider, serviceProvider.GetRequiredService<ILogger<StopPatternInstaller>>())
{
#region Customizable Properties

    /// <summary>
    /// Unique identifier for the game this installer handles.
    /// Required property that must be set when configuring the installer.
    /// </summary>
    public required GameId GameId { get; init; }
    
    /// <summary>
    /// Defines where mod data files should be installed, typically in the game's "Data" folder.
    /// Defaults to {Game}/Data directory. Used as the base installation path for most mod files.
    /// </summary>
    public GamePath DataPath { get; init; } = new(LocationId.Game, "Data");
    
    /// <summary>
    /// Defines the root game folder path where engine-related files (like script extenders) should be installed.
    /// Defaults to the base game folder. Used for files that need to be installed alongside the game executable.
    /// </summary>
    public GamePath EnginePath { get; init; } = new(LocationId.Game, RelativePath.Empty);

    /// <summary>
    /// The name of the data folder used for plugin/mod files, defaults to "Data".
    /// Used to detect and handle mods that may have nested "Data/Data" folder structures.
    /// </summary>
    public string DataFolderName { get; init; } = "Data";
    
    /// <summary>
    /// Array of common folder names used for the game installation.
    /// Required property listing known alternative names for the game folder (e.g. ["Skyrim Special Edition", "SkyrimSE"]).
    /// Used to properly handle mods packaged with different game folder names.
    /// </summary>
    public required string[] GameAliases { get; init; }
    
    /// <summary>
    /// Array of folder names that should be installed directly in the game's data folder.
    /// Required property listing directories like "meshes", "textures", etc.
    /// When these folders are found at the root of a mod, their contents are installed to Data/.
    /// </summary>
    public required string[] TopLevelDirs { get; init; }
    
    /// <summary>
    /// Array of regex patterns identifying folders that should be installed to the data directory.
    /// Required property used to match folder names that should trigger installation to the Data folder.
    /// Supplements TopLevelDirs with more complex pattern matching.
    /// </summary>
    public required string[] StopPatterns { get; init; }
    
    /// <summary>
    /// Array of regex patterns identifying files that should be installed to the game's root folder.
    /// Required property used to match engine files like script extenders.
    /// Files matching these patterns are installed to the base game folder instead of the Data folder.
    /// </summary>
    public required string[] EngineFiles { get; init; }
    
    /// <summary>
    /// Array of file extensions that indicate plugin files.
    /// Defaults to [.esm, .esp, .esl] for Creation Engine games.
    /// Used to identify and properly handle plugin files during installation.
    /// </summary>
    public Extension[] PluginLikeExtensions { get; init; } = [KnownCEExtensions.ESM, KnownCEExtensions.ESP, KnownCEExtensions.ESL];
    
    /// <summary>
    /// Array of file extensions that indicate archive files.
    /// Defaults to [.bsa, .ba2] for Creation Engine games.
    /// Used to identify and properly handle archive files during installation.
    /// </summary>
    public Extension[] ArchiveLikeExtensions { get; init; } = [KnownCEExtensions.BSA, KnownCEExtensions.BA2];

    /// <summary>
    /// Afterburn: files that belong somewhere other than the game folder, e.g. "Documents/My Games/Starfield/...".
    /// Each pattern is matched against the whole path in the archive; its "rest" group is the path below the target.
    /// </summary>
    public (string Pattern, GamePath Target)[] OtherTargets { get; init; } = [];

    /// <summary>
    /// Afterburn: files that are never installed (readmes inside source-code folders and the like).
    /// </summary>
    public string[] SkipPatterns { get; init; } = [];

#endregion

    private bool _isBuilt = false;
    
    // The /Data folder for the current game
    private RelativePath _dataPrefix = null!;
    private RelativePath[] _gameFolders = null!;
    private Regex _stopPatterns = null!;
    private Regex _engineFiles = null!;
    private RelativePath[] _topLevelPaths = null!;
    private (Regex Pattern, GamePath Target)[] _otherTargets = [];
    private Regex? _skip;


    /// <summary>
    /// Optimizes the installer given the settings, must be called before the installer can be used.
    /// </summary>
    public StopPatternInstaller Build()
    {
        _dataPrefix = RelativePath.FromUnsanitizedInput(DataFolderName);
        _gameFolders = GameAliases.Select(g => RelativePath.FromUnsanitizedInput(g)).ToArray();
        _engineFiles = CombineRegexes(EngineFiles);
        _topLevelPaths = TopLevelDirs.Select(t => RelativePath.FromUnsanitizedInput(t)).ToArray();
        _skip = SkipPatterns.Length > 0 ? CombineRegexes(SkipPatterns) : null;
        _isBuilt = true;

        // Now combine all the sources of stop patterns
        
        List<string> patterns = new();
        
        foreach (var ext in PluginLikeExtensions)
            patterns.Add($"{Regex.Escape(ext.ToString())}$");
        
        // Afterburn: Extension.ToString() already includes the dot; the original "\\.{ext}" built "\..ba2$", which
        // never matched, so archives (.ba2/.bsa) were never recognised.
        foreach (var ext in ArchiveLikeExtensions)
            patterns.Add($"{Regex.Escape(ext.ToString())}$");
        
        foreach (var dir in TopLevelDirs)
            patterns.Add($"(^|/)({dir})(/|$)");
        
        foreach (var pattern in StopPatterns)
            patterns.Add(pattern);

        // Afterburn: engine files (e.g. sfse_loader.exe) also show where the mod's top is, so a wrapper folder like
        // "sfse_0_2_21/" is stepped into instead of being copied into the game folder.
        foreach (var pattern in EngineFiles)
            patterns.Add(pattern);

        _otherTargets = OtherTargets.Select(t => (new Regex(t.Pattern, RegexOptions.Compiled | RegexOptions.IgnoreCase), t.Target)).ToArray();
        
        _stopPatterns = CombineRegexes(patterns.ToArray());
        
        return this;
    }


    /// <summary>
    /// Combines regex patters into a single regex that ors them together.
    /// </summary>
    private Regex CombineRegexes(params string[] patterns)
    {
        var combined = string.Join("|", patterns.Select(p => $"(?:{p})"));
        return new Regex(combined, RegexOptions.Compiled | RegexOptions.IgnoreCase);
    }
    


    public override ValueTask<InstallerResult> ExecuteAsync(LibraryArchive.ReadOnly libraryArchive, LoadoutItemGroup.New loadoutGroup, ITransaction transaction, Loadout.ReadOnly loadout, CancellationToken cancellationToken)
    {
        if (!_isBuilt)
            throw new InvalidOperationException("The installer has not been built yet.");

        // Flatten all files
        var allFiles = libraryArchive.Children.ToArray();

        if (allFiles.Length == 0)
            return ValueTask.FromResult(FailWithReason("The provided library archive has no files"));

        var targets = Plan(allFiles.Select(f => f.Path).ToArray());
        for (var i = 0; i < allFiles.Length; i++)
        {
            if (targets[i] is not { } target) continue;
            var file = allFiles[i];
            var libFile = file.AsLibraryFile();
            _ = new LoadoutFile.New(transaction, out var id)
            {
                LoadoutItemWithTargetPath = new LoadoutItemWithTargetPath.New(transaction, id)
                {
                    TargetPath = (loadout.Id, target.LocationId, target.Path),
                    LoadoutItem = new LoadoutItem.New(transaction, id)
                    {
                        Name = file.Path.FileName,
                        LoadoutId = loadout.Id,
                        ParentId = loadoutGroup.Id,
                    },
                },
                Hash = libFile.Hash,
                Size = libFile.Size,
            };
        }

        return ValueTask.FromResult<InstallerResult>(new Success());
    }

    /// <summary>
    /// Afterburn: where each file of an archive goes (null = not installed). Public so it can be tested without a
    /// real download.
    /// </summary>
    public GamePath?[] Plan(RelativePath[] files)
    {
        if (!_isBuilt)
            throw new InvalidOperationException("The installer has not been built yet.");

        var result = new GamePath?[files.Length];

        // Files aimed at another place (e.g. Documents) are handled first and don't count for the root folder.
        var rest = new List<int>();
        for (var i = 0; i < files.Length; i++)
        {
            var path = files[i].ToString();
            if (_skip is not null && _skip.IsMatch(path)) continue;

            var other = _otherTargets.Select(t => (Match: t.Pattern.Match(path), t.Target)).FirstOrDefault(m => m.Match.Success);
            if (other.Match is { Success: true } match)
            {
                var below = match.Groups["rest"].Value;
                if (below.Length > 0)
                    result[i] = new GamePath(other.Target.LocationId, other.Target.Path / RelativePath.FromUnsanitizedInput(below));
                continue;
            }

            rest.Add(i);
        }

        var rootPrefix = ComputeEffectiveRootPrefix(rest.Select(i => files[i]).ToArray());
        var rootIsGameFolder = _gameFolders.Contains(rootPrefix);
        foreach (var i in rest)
        {
            var file = files[i];
            if (!file.InFolder(rootPrefix))
                continue;

            var relToRoot = file.RelativeTo(rootPrefix);
            var rel = StripLeadingData(relToRoot);
            GamePath targetBase;
            if (rootPrefix == _dataPrefix || relToRoot.InFolder(_dataPrefix))
                // Afterburn: a file the mod puts inside its own Data folder always goes to Data.
                targetBase = DataPath;
            else if (_engineFiles.IsMatch(rel.ToString()))
                targetBase = EnginePath;
            else if (rootIsGameFolder && !relToRoot.InFolder(_dataPrefix) && !StopMatched(relToRoot))
                // Afterburn: inside a folder named after the game ("Starfield/", "root/"), anything that isn't a Data
                // file belongs next to the game's exe.
                targetBase = EnginePath;
            else
                targetBase = DataPath;
            result[i] = new GamePath(targetBase.LocationId, targetBase.Path / rel);
        }

        return result;
    }

    private RelativePath ComputeEffectiveRootPrefix(RelativePath[] files)
    {
        var firstSegments = files
            .Select(file => file.TopParent)
            .Where(file => file != default(RelativePath))
            .Distinct()
            .ToArray();

        if (firstSegments.Length == 1)
        {
            var top = firstSegments[0];
            
            // Case A: The first segment is the game's root folder, step into it
            if (top == _dataPrefix)
                return top;
            
            // Case B: The first segment is a game folder, step into it
            if (_gameFolders.Contains(top))
                return top;
            
            if (_topLevelPaths.Contains(top))
                return RelativePath.Empty;
            
            // Case C: single top folder that's a generic wrapper (e.g. the mod's name)
            // If its children show any stop patterns: (esl/esp, fomod, common dirs), 
            // then step into the pointless wrapper
            if (FolderLikelyWrapper(files, top))
                return top;
            
            return RelativePath.Empty;
        }
        
        // Multiple Top Folders
        
        // Stop patterns at root
        if (HasStopPatternAtOrBelow(files, _dataPrefix))
            return RelativePath.Empty;
        
        // Data folder at the top level
        if (firstSegments.Any(p => p == _dataPrefix))
            return _dataPrefix;
            
        // Game folder at the top level
        if (firstSegments.Where(p => _gameFolders.Contains(p)).TryGetFirst(out var gameTop))
            return gameTop;
        
        return RelativePath.Empty;
    }

    /// <summary>
    /// Returns true if the folder is likely to be a wrapper for a mod.
    /// </summary>
    private bool FolderLikelyWrapper(RelativePath[] files, RelativePath prefix)
    {
        foreach (var file in files)
        {
            if (TryToRelativePathBelow(file, prefix, out var below) && StopMatched(below))
            {
                return true;
            }
        }
        return false;
    }

    private bool HasStopPatternAtOrBelow(RelativePath[] files, RelativePath prefix)
    {
        foreach (var file in files)
        {
            if (file == default(RelativePath) || file.InFolder(prefix))
            {
                if (StopMatched(file))
                    return true;
                
            }
        }
        return false;
    }
    
    private RelativePath StripLeadingData(RelativePath path)
    {
        if (path.InFolder(_dataPrefix))
            return path.RelativeTo(_dataPrefix);
        return path;
    }

    /// <summary>
    /// Returns true if the file's path is below the given prefix and matches any of the stop patterns.
    /// </summary>
    private bool TryToRelativePathBelow(RelativePath filePath, RelativePath prefix, out RelativePath below)
    {
        if (!filePath.InFolder(prefix))
        {
            below = default(RelativePath);
            return false;
        }
        below = filePath.RelativeTo(prefix);
        return true;
    }

    private bool StopMatched(RelativePath path)
    {
        return _stopPatterns.IsMatch(path.ToString());
    }
}
