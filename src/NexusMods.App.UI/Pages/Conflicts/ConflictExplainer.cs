using System.Text;
using System.Text.RegularExpressions;

namespace NexusMods.App.UI.Pages.Conflicts;

/// <summary>Afterburn: how serious a conflict is likely to be.</summary>
public enum ConflictSeverity
{
    Low = 0,
    Medium = 1,
    High = 2,
}

/// <summary>Afterburn: what kind of file a conflict is about, which decides what the clash means in game.</summary>
public sealed record ConflictFileKind(string Name, ConflictSeverity Severity, string Effect, string Advice);

/// <summary>
/// Afterburn: turns the raw data of a conflict into a plain-English description: what the problem is, what it
/// means in game for this kind of file, why the winning mod wins, and what to do about it.
/// </summary>
public static class ConflictExplainer
{
    // ---------------------------------------------------------------- file kinds

    private static readonly HashSet<string> DocExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".txt", ".md", ".pdf", ".rtf", ".htm", ".html", ".url", ".nfo" };

    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".png", ".jpg", ".jpeg", ".bmp", ".gif", ".webp", ".dds", ".tga", ".ico" };

    private static readonly HashSet<string> AudioExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".wem", ".bnk", ".ogg", ".wav", ".mp3", ".opus", ".flac" };

    private static readonly HashSet<string> ConfigExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".ini", ".json", ".toml", ".cfg", ".conf", ".xml", ".yaml", ".yml" };

    private static readonly HashSet<string> NativeExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".dll", ".asi", ".exe" };

    private static readonly HashSet<string> SaveDataExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".sqlite3", ".sqlite", ".db" };

    public static ConflictFileKind KindOf(string path)
    {
        var p = path.Replace('\\', '/').ToLowerInvariant();
        var ext = ConflictsCollector.ExtensionOf(p);
        var name = p[(p.LastIndexOf('/') + 1)..];

        if (DocExtensions.Contains(ext) || name.StartsWith("readme", StringComparison.Ordinal) || name.StartsWith("license", StringComparison.Ordinal) || name.StartsWith("changelog", StringComparison.Ordinal))
            return new ConflictFileKind("Readme / document", ConflictSeverity.Low,
                "This is a readme, licence or other document. The game never reads it, so the conflict has no effect in game.",
                "Nothing to do. You can ignore this one.");

        if (ext == ".archive")
            return new ConflictFileKind("Game archive (.archive)", ConflictSeverity.High,
                "Archive files are packed bundles of game assets (models, textures, meshes, sounds and so on). They can't be merged: only one copy of this file ends up in archive/pc/mod, so everything inside the hidden copies is missing from the game. If the copies are two versions of one mod, you get only the winner's version.",
                "If both mods are meant to be used together, look on their Nexus pages for a compatibility patch or a combined version. Otherwise keep the one you want and disable the other. ArchiveXL writes its log to red4ext/logs/archivexl.log if something looks wrong in game.");

        if (ext == ".xl")
            return new ConflictFileKind("ArchiveXL file (.xl)", ConflictSeverity.Medium,
                "ArchiveXL .xl files tell ArchiveXL which extra resources, appearances or localisation to load. Only one copy is used, so whatever the hidden copies add (new items, appearances, text) won't be registered and can show up as missing or invisible items in game.",
                "Check that the winning copy is from the version of the mod you actually want. ArchiveXL logs to red4ext/logs/archivexl.log.");

        if (p.StartsWith("r6/tweaks/", StringComparison.Ordinal) && (ext is ".yaml" or ".yml" or ".tweak"))
            return new ConflictFileKind("TweakXL tweak", ConflictSeverity.Medium,
                "TweakXL tweak files change game records (item stats, prices, vehicles, perks…). Each copy replaces the whole file, so none of the changes in the hidden copies are applied. Items or stats a hidden copy adds will be missing or unchanged.",
                "If you need both mods' changes, look for a patch that combines them. TweakXL logs to red4ext/logs/tweakxl.log.");

        if (ext == ".reds")
            return new ConflictFileKind("Redscript script (.reds)", ConflictSeverity.Medium,
                "Redscript files are compiled into the game's scripts when it starts. Only the winning copy is compiled; the code in the hidden copies doesn't exist in game. If the copies come from different versions of a mod, its other files may expect code that isn't there, which can stop scripts compiling and show a redscript error at start-up.",
                "Make sure all of a mod's .reds files come from the same version. If the game shows a redscript error, the details are in r6/logs/redscript_rCURRENT.log.");

        if (p.Contains("cyber_engine_tweaks/mods/", StringComparison.Ordinal))
        {
            if (SaveDataExtensions.Contains(ext) || (ext == ".json" && (name.Contains("setting") || name.Contains("config") || name.Contains("data"))))
                return new ConflictFileKind("Cyber Engine Tweaks mod settings", ConflictSeverity.Low,
                    "This looks like a Cyber Engine Tweaks mod's saved settings or data. Only one copy is used, so the mod starts with the winner's settings. That usually just means different default options.",
                    "Usually nothing to do. If the mod's options look wrong, change them again in the CET overlay.");

            if (ext == ".lua")
                return new ConflictFileKind("Cyber Engine Tweaks script (.lua)", ConflictSeverity.Medium,
                    "This is code for a Cyber Engine Tweaks mod. Only the winning copy runs. Mixing .lua files from two versions of the same CET mod is a common reason a CET mod fails to load or throws errors.",
                    "Keep all of that CET mod's files from one version. Errors are shown in the CET console and in that mod's log inside bin/x64/plugins/cyber_engine_tweaks/mods/.");

            return new ConflictFileKind("Cyber Engine Tweaks mod file", ConflictSeverity.Medium,
                "This file belongs to a Cyber Engine Tweaks mod. Only the winning copy is used, so the hidden copies' version of it is missing.",
                "Keep all of that CET mod's files from one version.");
        }

        if (NativeExtensions.Contains(ext))
        {
            var where = p.Contains("red4ext/plugins/", StringComparison.Ordinal) ? "RED4ext plugin"
                : p.Contains("cyber_engine_tweaks", StringComparison.Ordinal) ? "Cyber Engine Tweaks"
                : "native plugin";
            return new ConflictFileKind($"Native code ({ext}, {where})", ConflictSeverity.High,
                "This is compiled code the game loads directly. Only one copy can be installed, and native plugins must match both the game version and the framework (RED4ext, CET) they were built for. A wrong or old copy here is one of the most common causes of the game crashing at start-up or on loading a save.",
                "Keep only the copy built for your current game version, normally the newest one, and disable or remove the mod that brings the older one. If the game crashes, red4ext/logs shows which plugin failed to load.");
        }

        if (p.StartsWith("engine/config/", StringComparison.Ordinal) || p.StartsWith("r6/config/", StringComparison.Ordinal))
            return new ConflictFileKind("Game config file", ConflictSeverity.Medium,
                "This file changes game or engine settings (input bindings, graphics, streaming and so on). Only one copy is used, so the settings in the hidden copies don't apply.",
                "If you need settings from both mods, you'll have to combine them into one file by hand, or pick the mod whose settings matter more.");

        if (SaveDataExtensions.Contains(ext))
            return new ConflictFileKind("Saved mod data", ConflictSeverity.Low,
                "This looks like data a mod saves for itself. Only one copy is used, so the mod starts with the winner's data.",
                "Usually nothing to do.");

        if (ConfigExtensions.Contains(ext))
            return new ConflictFileKind($"Settings / data file ({ext})", ConflictSeverity.Medium,
                "This is a settings or data file a mod reads. Only one copy is used, so the hidden copies' settings or data don't apply.",
                "Check which mod's version you want. If both are needed, they may have to be combined by hand.");

        if (AudioExtensions.Contains(ext))
            return new ConflictFileKind($"Sound ({ext})", ConflictSeverity.Low,
                "This is a sound file. You'll hear the winning mod's version; the others are silent.",
                "Pick the mod whose sound you prefer.");

        if (ImageExtensions.Contains(ext))
            return new ConflictFileKind($"Image ({ext})", ConflictSeverity.Low,
                "This is an image file, usually a texture, icon or a mod's preview picture. You'll see the winning mod's version.",
                "Pick the mod whose look you prefer. If it's only a preview picture, ignore it.");

        if (ext == ".lua")
            return new ConflictFileKind("Lua script", ConflictSeverity.Medium,
                "This is a script. Only the winning copy runs; the hidden copies' code doesn't run at all.",
                "Keep all of a mod's scripts from one version.");

        return new ConflictFileKind(ext == "(no extension)" ? "File" : $"File ({ext})", ConflictSeverity.Medium,
            "Only one copy of this file can be in the game folder. The game or the mod that reads it gets the winner's copy, and the hidden copies have no effect.",
            "Check which mod's version you want.");
    }

    // ---------------------------------------------------------------- same mod twice?

    private static readonly Regex VersionNoise = new(@"(\bv(er(sion)?)?\s*\d[\w.\-]*)|(\d+)|[^\p{L}]+", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>Mod name with version numbers, punctuation and spacing removed, for spotting the same mod twice.</summary>
    public static string NormalizeName(string name) => VersionNoise.Replace(name.ToLowerInvariant(), string.Empty);

    /// <summary>True when two names look like two versions or copies of the same mod.</summary>
    public static bool LooksLikeSameMod(string a, string b)
    {
        var na = NormalizeName(a);
        var nb = NormalizeName(b);
        return na.Length >= 4 && na == nb;
    }

    // ---------------------------------------------------------------- descriptions

    public static string Describe(ConflictFile file, ConflictFileKind kind, ModPairRow? mainPair)
    {
        var winner = file.Winner;
        var losers = file.Providers.Where(p => !ReferenceEquals(p, winner)).Reverse().ToArray();
        var modCount = file.Providers.Select(p => p.GroupId).Distinct().Count();
        var loserNames = JoinNames(losers.Select(p => p.ModName).Distinct(StringComparer.Ordinal).ToArray());
        var sb = new StringBuilder();

        // Problem
        sb.Append("Problem: ");
        if (winner.IsDeletion)
        {
            sb.Append($"{winner.ModName} removes {file.Path} from the game folder, but {loserNames} provide{(losers.Length == 1 ? "s" : "")} it. Because {winner.ModName} wins, the file won't be in the game at all.");
        }
        else
        {
            var copies = file.Providers.Count;
            sb.Append(modCount == copies
                ? $"{copies} enabled mods all put a file at {file.Path}, and the game can only have one. "
                : $"{modCount} enabled mods put {copies} copies of a file at {file.Path}, and the game can only have one. ");
            sb.Append(file.DistinctContents == copies
                ? $"All {copies} copies are different."
                : $"There are {file.DistinctContents} different versions among the {copies} copies (some mods ship the same one).");

            var deleters = losers.Where(p => p.IsDeletion).Select(p => p.ModName).ToArray();
            if (deleters.Length > 0)
                sb.Append($" {JoinNames(deleters)} wanted this file removed, but {winner.ModName} puts it back.");

            var sizes = file.Providers.Where(p => !p.IsDeletion && p.Size is not null).ToArray();
            if (sizes.Length >= 2)
            {
                var min = sizes.MinBy(p => p.Size!.Value)!;
                var max = sizes.MaxBy(p => p.Size!.Value)!;
                if (min.Size == max.Size)
                    sb.Append($" The copies are all the same size ({ConflictsCollector.FormatSize(min.Size)}) but the contents differ, which usually means small edits or a slightly different version.");
                else
                    sb.Append($" Sizes range from {ConflictsCollector.FormatSize(min.Size)} ({min.ModName}) to {ConflictsCollector.FormatSize(max.Size)} ({max.ModName}).");
            }
        }

        // What it means
        sb.Append("\n\nWhat it means in game: ").Append(kind.Effect);

        // Why this one wins
        sb.Append($"\n\nWhy {winner.ModName} wins: ");
        var others = string.Join(", ", losers.Select(p => $"{p.ModName} #{p.Rank}"));
        if (winner.Rank <= 0)
            sb.Append("Afterburn's conflict rules picked its copy. ");
        else if (losers.All(p => p.Rank <= winner.Rank))
            sb.Append($"it's #{winner.Rank} in the conflict order, later than the other mods here ({others}), and the latest mod wins. ");
        else
            sb.Append($"it's #{winner.Rank} in the conflict order, earlier than some of the others ({others}), so a per-file choice made in the File Conflicts view decides this file. ");
        sb.Append("The hidden copies aren't deleted: they stay in Afterburn and come back if you change the order or disable the winner.");

        // Things worth knowing
        var notes = new List<string>();

        var sameMod = losers.FirstOrDefault(p => LooksLikeSameMod(p.ModName, winner.ModName)
                                                 || (p.Source.Length > 0 && winner.Source.Length > 0 && LooksLikeSameMod(p.Source, winner.Source)));
        if (sameMod is not null)
            notes.Add($"{sameMod.ModName} and {winner.ModName} look like two versions or copies of the same mod. Having both installed is the usual cause of this kind of conflict.");

        var hiddenCollection = losers.FirstOrDefault(p => p.Collection.Length > 0 && p.Collection != winner.Collection);
        if (hiddenCollection is not null)
            notes.Add($"The collection \"{hiddenCollection.Collection}\" expects {hiddenCollection.ModName}'s copy, but it's hidden by {winner.ModName}{(winner.Collection.Length > 0 ? $" (from \"{winner.Collection}\")" : " (not from that collection)")}. The collection may not work as its curator tested it.");

        if (mainPair is not null && mainPair.AWins > 0 && mainPair.BWins > 0)
            notes.Add($"{mainPair.ModA} and {mainPair.ModB} share {mainPair.Files:N0} files, but the winner is split: {mainPair.ModA}'s copy is used for {mainPair.AWins:N0} and {mainPair.ModB}'s for {mainPair.BWins:N0}. You end up with a mix of both mods, which often breaks them; it's usually better if one of them wins all the shared files.");
        else if (mainPair is not null && mainPair.Files > 1)
            notes.Add($"This is one of {mainPair.Files:N0} files {mainPair.ModA} and {mainPair.ModB} both provide.");

        if (notes.Count > 0)
            sb.Append("\n\nAlso: ").Append(string.Join(" ", notes));

        // How to fix
        sb.Append("\n\nHow to fix: ");
        if (kind.Severity == ConflictSeverity.Low)
        {
            sb.Append(kind.Advice);
        }
        else
        {
            if (sameMod is not null)
            {
                var older = sameMod.Rank < winner.Rank ? sameMod : winner;
                sb.Append($"Keep the version you want, normally the newest, and disable or remove the other ({older.ModName} is earlier in the order). ");
            }
            else if (hiddenCollection is not null)
            {
                sb.Append($"If you want the collection to work as intended, move {hiddenCollection.ModName} after {winner.ModName} in the conflict order, or disable {winner.ModName}. ");
            }
            else
            {
                sb.Append($"If {winner.ModName} is meant to override the others (a newer version, a patch or a replacer), there's nothing to do. If you want {losers[0].ModName}'s version instead, move it after {winner.ModName} in the File Conflicts view or disable {winner.ModName}. ");
            }
            sb.Append(kind.Advice);
        }

        return sb.ToString();
    }

    public static string DescribePair(ModPairRow pair, bool sameMod, string fileKinds)
    {
        var sb = new StringBuilder();
        sb.Append($"{pair.ModA} (#{pair.RankA}) and {pair.ModB} (#{pair.RankB}) both provide {pair.Files:N0} of the same file{(pair.Files == 1 ? "" : "s")} with different content ({fileKinds}). ");

        if (sameMod)
            sb.Append("Their names suggest they're two versions or copies of the same mod. Keep one (normally the newest) and disable or remove the other. ");

        if (pair.AWins > 0 && pair.BWins > 0)
            sb.Append($"The winner is split ({pair.ModA} for {pair.AWins:N0}, {pair.ModB} for {pair.BWins:N0}), so the game gets a mix of both mods' files. This is the riskiest kind of overlap, because mods expect all their own files together. ");
        else if (pair.BWins == pair.Files)
            sb.Append($"{pair.ModB} is later in the order and wins every shared file, so {pair.ModA}'s versions of them are hidden. That's fine if {pair.ModB} is meant to override {pair.ModA}; otherwise move {pair.ModA} after it. ");
        else if (pair.AWins == pair.Files)
            sb.Append($"{pair.ModA} wins every shared file even though it's earlier in the order, because a per-file choice or a third mod decides. {pair.ModB}'s versions are hidden. ");
        else
            sb.Append($"A third mod wins {pair.Files - pair.AWins - pair.BWins:N0} of these files. ");

        return sb.ToString().TrimEnd();
    }

    public static string DescribeMod(ConflictModRow mod)
    {
        if (mod.Losses == 0)
            return $"{mod.Name} wins every file it shares with other mods, so all of its own files are in the game.";
        if (mod.Wins == 0)
            return $"{mod.Name} loses every file it shares with other mods, so {mod.Losses:N0} of its files are hidden and the game uses other mods' versions. If {mod.Name} is meant to override them, move it later in the conflict order.";
        return $"{mod.Name} wins {mod.Wins:N0} shared file{(mod.Wins == 1 ? "" : "s")} and loses {mod.Losses:N0}, so the game gets only part of it. If it misbehaves, that's the first place to look.";
    }

    private static string JoinNames(IReadOnlyList<string> names) => names.Count switch
    {
        0 => "other mods",
        1 => names[0],
        2 => $"{names[0]} and {names[1]}",
        _ => string.Join(", ", names.Take(names.Count - 1)) + " and " + names[^1],
    };
}
