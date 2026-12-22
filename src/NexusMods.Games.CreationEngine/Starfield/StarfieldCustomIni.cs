using System.Text;
using Microsoft.Extensions.Logging;

namespace NexusMods.Games.CreationEngine.Starfield;

/// <summary>
/// Afterburn: makes sure Documents\My Games\Starfield\StarfieldCustom.ini has the setting Starfield needs to load
/// mods' loose files:
/// <code>
/// [Archive]
/// bInvalidateOlderFiles=1
/// </code>
/// Bethesda's Creation Kit documentation (18 Nov 2026) says to use only this one, and to avoid the
/// <c>sResourceDataDirsFinal=</c> line Vortex and Mod Organizer 2 also write: it is only used when the first setting is
/// off, and it can cause errors when a game update ships loose files. Afterburn 1.5.0 did write it, so that line is
/// taken out again where Afterburn added it; a line the player or another tool added is left alone.
/// Everything else in the file is kept as it is (comments too), the original is backed up once, a read-only flag is
/// cleared, and Starfield.ini is never touched. sPhotoModeFolder is deliberately not written: it breaks the in-game
/// photo gallery (Vortex removed it for that reason).
/// </summary>
public static class StarfieldCustomIni
{
    private static readonly (string Key, string Value)[] Required =
    [
        ("bInvalidateOlderFiles", "1"),
    ];

    private const string FinalDirsKey = "sResourceDataDirsFinal";
    private const string Section = "Archive";
    public const string BackupSuffix = ".afterburn-original";

    /// <summary>
    /// Marker Afterburn leaves next to the file when it created the file itself.
    /// </summary>
    public const string CreatedSuffix = ".afterburn-created";

    /// <summary>
    /// Returns the file's text with the settings in place; the same string when nothing needed changing.
    /// </summary>
    public static string Merge(string? existing)
    {
        existing ??= string.Empty;
        var newline = existing.Contains("\r\n") ? "\r\n" : existing.Contains('\n') ? "\n" : "\r\n";
        var lines = existing.Split(["\r\n", "\n"], StringSplitOptions.None).ToList();
        var hadFinalNewline = existing.Length > 0 && lines[^1].Length == 0;
        if (hadFinalNewline) lines.RemoveAt(lines.Count - 1);
        if (existing.Length == 0) lines.Clear();

        var changed = false;
        var (start, end) = FindSection(lines);
        if (start < 0)
        {
            if (lines.Count > 0 && lines[^1].Trim().Length != 0) lines.Add(string.Empty);
            lines.Add($"[{Section}]");
            foreach (var (key, value) in Required) lines.Add($"{key}={value}");
            changed = true;
        }
        else
        {
            foreach (var (key, value) in Required)
            {
                var keyLine = -1;
                for (var i = start + 1; i < end; i++)
                {
                    if (KeyOf(lines[i]) is { } k && k.Equals(key, StringComparison.OrdinalIgnoreCase)) keyLine = i;
                }

                if (keyLine >= 0)
                {
                    // The last copy of a key is the one that counts.
                    if (ValueOf(lines[keyLine]) != value)
                    {
                        lines[keyLine] = $"{key}={value}";
                        changed = true;
                    }

                    continue;
                }

                // Add it after the section's last non-empty line.
                var insertAt = end;
                while (insertAt - 1 > start && lines[insertAt - 1].Trim().Length == 0) insertAt--;
                lines.Insert(insertAt, $"{key}={value}");
                end++;
                changed = true;
            }
        }

        if (!changed) return existing;
        return string.Join(newline, lines) + newline;
    }

    /// <summary>
    /// Applies <see cref="Merge"/> to the file on disk. Returns true when the file was changed.
    /// </summary>
    public static bool Apply(string path, ILogger logger)
    {
        string? existing = null;
        var hadBom = false;
        if (File.Exists(path))
        {
            var bytes = File.ReadAllBytes(path);
            hadBom = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF;
            existing = new UTF8Encoding(false).GetString(bytes, hadBom ? 3 : 0, bytes.Length - (hadBom ? 3 : 0));
        }

        var cleaned = existing;
        if (existing is not null && AddedFinalDirs(path)) cleaned = RemoveBlankFinalDirs(existing);
        var merged = Merge(cleaned);
        if (existing is not null && merged == existing) return false;

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (existing is null)
        {
            // Remember that Afterburn made this file, so a reset can remove it again.
            File.WriteAllBytes(path + CreatedSuffix, []);
        }
        else
        {
            var backup = path + BackupSuffix;
            if (!File.Exists(backup)) File.Copy(path, backup);
            var attributes = File.GetAttributes(path);
            if (attributes.HasFlag(FileAttributes.ReadOnly)) File.SetAttributes(path, attributes & ~FileAttributes.ReadOnly);
        }

        var tmp = path + ".afterburn-tmp";
        File.WriteAllText(tmp, merged, new UTF8Encoding(encoderShouldEmitUTF8Identifier: hadBom));
        File.Move(tmp, path, overwrite: true);
        logger.LogInformation("Updated `{Path}` so Starfield loads mods' loose files", path);
        return true;
    }

    /// <summary>
    /// Takes Afterburn's setting out again: the saved original copy when nothing else changed since, or only
    /// Afterburn's own line when the player or another tool edited the file in the meantime, so their edits are kept.
    /// A file Afterburn created is removed if nothing else is left in it. Returns true when something changed.
    /// </summary>
    public static bool Restore(string path, ILogger logger)
    {
        var backup = path + BackupSuffix;
        var created = path + CreatedSuffix;
        var hasBackup = File.Exists(backup);
        if (!hasBackup && !File.Exists(created)) return false;

        if (File.Exists(path))
        {
            var attributes = File.GetAttributes(path);
            if (attributes.HasFlag(FileAttributes.ReadOnly)) File.SetAttributes(path, attributes & ~FileAttributes.ReadOnly);

            var current = File.ReadAllText(path);
            var original = hasBackup ? File.ReadAllText(backup) : null;
            var restored = Unmerge(current, original);
            if (original is not null && restored == original)
            {
                File.Copy(backup, path, overwrite: true);
            }
            else if (original is null && string.IsNullOrWhiteSpace(restored))
            {
                File.Delete(path);
            }
            else if (restored != current)
            {
                var bytes = File.ReadAllBytes(path);
                var hadBom = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF;
                var tmp = path + ".afterburn-tmp";
                File.WriteAllText(tmp, restored, new UTF8Encoding(encoderShouldEmitUTF8Identifier: hadBom));
                File.Move(tmp, path, overwrite: true);
            }
        }

        if (hasBackup) File.Delete(backup);
        if (File.Exists(created)) File.Delete(created);
        logger.LogInformation("Took Afterburn's setting out of `{Path}`", path);
        return true;
    }

    /// <summary>
    /// The text without Afterburn's changes. <paramref name="original"/> is the text before Afterburn first changed the
    /// file, or null when Afterburn created it.
    /// </summary>
    public static string Unmerge(string current, string? original)
    {
        if (original is not null && (current == Merge(original) || current == original)) return original;

        var newline = current.Contains("\r\n") ? "\r\n" : current.Contains('\n') ? "\n" : "\r\n";
        var lines = current.Split(["\r\n", "\n"], StringSplitOptions.None).ToList();
        foreach (var key in new[] { Required[0].Key, FinalDirsKey })
        {
            var i = FindKey(lines, key);
            if (i < 0) continue;
            var before = original is null ? null : ReadValue(original, key);
            if (key == FinalDirsKey && ValueOf(lines[i]).Length != 0) continue;
            if (before is null) lines.RemoveAt(i);
            else if (ValueOf(lines[i]) != before) lines[i] = $"{key}={before}";
        }

        // Drop the section heading too when Afterburn added it and nothing else is in it.
        var (start, end) = FindSection(lines);
        if (start >= 0 && (original is null || FindSection(SplitLines(original)).Start < 0)
                       && lines.Skip(start + 1).Take(end - start - 1).All(string.IsNullOrWhiteSpace))
        {
            var from = start > 0 && lines[start - 1].Trim().Length == 0 ? start - 1 : start;
            lines.RemoveRange(from, start + 1 - from);
        }

        var text = string.Join(newline, lines);
        return original is not null && text == original ? original : text;
    }

    /// <summary>
    /// True when the blank sResourceDataDirsFinal line can only have come from Afterburn 1.5.0: Afterburn created the
    /// file, or the copy saved before its first change doesn't have the setting.
    /// </summary>
    private static bool AddedFinalDirs(string path)
    {
        if (File.Exists(path + CreatedSuffix)) return true;
        var backup = path + BackupSuffix;
        return File.Exists(backup) && ReadValue(File.ReadAllText(backup), FinalDirsKey) is null;
    }

    /// <summary>
    /// Removes a blank sResourceDataDirsFinal line; one with a value is the player's own and stays.
    /// </summary>
    public static string RemoveBlankFinalDirs(string text)
    {
        var newline = text.Contains("\r\n") ? "\r\n" : "\n";
        var lines = SplitLines(text);
        var i = FindKey(lines, FinalDirsKey);
        if (i < 0 || ValueOf(lines[i]).Length != 0) return text;
        lines.RemoveAt(i);
        return string.Join(newline, lines);
    }

    private static List<string> SplitLines(string text) => text.Split(["\r\n", "\n"], StringSplitOptions.None).ToList();

    private static int FindKey(List<string> lines, string key)
    {
        var (start, end) = FindSection(lines);
        if (start < 0) return -1;
        for (var i = end - 1; i > start; i--)
            if (KeyOf(lines[i]) is { } k && k.Equals(key, StringComparison.OrdinalIgnoreCase)) return i;
        return -1;
    }

    private static string? ReadValue(string text, string key)
    {
        var lines = SplitLines(text);
        var i = FindKey(lines, key);
        return i < 0 ? null : ValueOf(lines[i]);
    }

    private static (int Start, int End) FindSection(List<string> lines)
    {
        // The last [Archive] section is used if there are several.
        var found = (Start: -1, End: -1);
        for (var i = 0; i < lines.Count; i++)
        {
            if (!IsSectionHeader(lines[i], out var name) || !name.Equals(Section, StringComparison.OrdinalIgnoreCase)) continue;
            var end = i + 1;
            while (end < lines.Count && !IsSectionHeader(lines[end], out _)) end++;
            found = (i, end);
        }

        return found;
    }

    private static bool IsSectionHeader(string line, out string name)
    {
        var t = line.Trim();
        if (t.StartsWith('[') && t.EndsWith(']'))
        {
            name = t[1..^1].Trim();
            return true;
        }

        name = string.Empty;
        return false;
    }

    private static string? KeyOf(string line)
    {
        var t = line.TrimStart();
        if (t.StartsWith(';') || t.StartsWith('#')) return null;
        var eq = t.IndexOf('=');
        return eq <= 0 ? null : t[..eq].Trim();
    }

    private static string ValueOf(string line)
    {
        var eq = line.IndexOf('=');
        return eq < 0 ? string.Empty : line[(eq + 1)..].Trim();
    }
}
