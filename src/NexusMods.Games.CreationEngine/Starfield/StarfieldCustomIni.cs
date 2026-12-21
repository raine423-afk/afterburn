using System.Text;
using Microsoft.Extensions.Logging;

namespace NexusMods.Games.CreationEngine.Starfield;

/// <summary>
/// Afterburn: makes sure Documents\My Games\Starfield\StarfieldCustom.ini has the two settings Starfield needs to
/// load mods' loose files, the same ones Vortex and Mod Organizer 2 write:
/// <code>
/// [Archive]
/// bInvalidateOlderFiles=1
/// sResourceDataDirsFinal=
/// </code>
/// Everything else in the file is kept as it is (comments too), the original is backed up once, a read-only flag is
/// cleared, and Starfield.ini is never touched. sPhotoModeFolder is deliberately not written: it breaks the in-game
/// photo gallery (Vortex removed it for that reason).
/// </summary>
public static class StarfieldCustomIni
{
    private static readonly (string Key, string Value)[] Required =
    [
        ("bInvalidateOlderFiles", "1"),
        ("sResourceDataDirsFinal", ""),
    ];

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

        var merged = Merge(existing);
        if (existing is not null && ReferenceEquals(merged, existing)) return false;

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
    /// Puts the file back the way it was before Afterburn changed it: the saved original copy, or no file at all when
    /// Afterburn created it. Returns true when something changed.
    /// </summary>
    public static bool Restore(string path, ILogger logger)
    {
        var backup = path + BackupSuffix;
        var created = path + CreatedSuffix;
        if (File.Exists(backup))
        {
            if (File.Exists(path))
            {
                var attributes = File.GetAttributes(path);
                if (attributes.HasFlag(FileAttributes.ReadOnly)) File.SetAttributes(path, attributes & ~FileAttributes.ReadOnly);
            }

            File.Copy(backup, path, overwrite: true);
            File.Delete(backup);
            if (File.Exists(created)) File.Delete(created);
            logger.LogInformation("Put `{Path}` back the way it was before Afterburn", path);
            return true;
        }

        if (File.Exists(created))
        {
            if (File.Exists(path)) File.Delete(path);
            File.Delete(created);
            logger.LogInformation("Removed `{Path}`, which Afterburn had created", path);
            return true;
        }

        return false;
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
