using System.Text;
using NexusMods.Sdk.Games;

namespace NexusMods.Games.CreationEngine.Starfield;

/// <summary>
/// Afterburn: what Starfield itself says about the load order, read from disk just before Apply:
/// the current Plugins.txt, plugins listed in Starfield.ccc, and any sTestFile settings (which make the game ignore
/// Plugins.txt completely). Rules from LOOT's libloadorder (18.8.2).
/// </summary>
public sealed record StarfieldLoadOrderState(string? PluginsText, IReadOnlySet<string> CccPlugins, IReadOnlyList<string> TestFiles)
{
    public static readonly StarfieldLoadOrderState Empty = new(null, new HashSet<string>(StringComparer.OrdinalIgnoreCase), []);

    /// <summary>
    /// Plugins.txt and Starfield.ccc use the Windows-1252 code page.
    /// </summary>
    public static readonly Encoding FileEncoding = CreateEncoding();

    private static Encoding CreateEncoding()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        return Encoding.GetEncoding(1252, EncoderFallback.ExceptionFallback, DecoderFallback.ReplacementFallback);
    }

    /// <summary>
    /// True when sTestFile settings name plugins, so the game ignores Plugins.txt.
    /// </summary>
    public bool TestFilesActive => TestFiles.Count > 0;

    public static StarfieldLoadOrderState Read(GameLocations locations)
    {
        string? pluginsText = null;
        var pluginsPath = locations.ToAbsolutePath(StarfieldKnownPaths.PluginsFile);
        if (pluginsPath.FileExists)
            pluginsText = DecodeText(File.ReadAllBytes(pluginsPath.ToString()));

        return new StarfieldLoadOrderState(pluginsText, ReadCcc(locations), ReadTestFiles(locations));
    }

    private static readonly System.Text.Encoding StrictUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>
    /// Plugins.txt is normally Windows-1252, but Vortex writes UTF-8. Text that is valid UTF-8 is read as UTF-8 (plain
    /// English names read the same either way); anything else as Windows-1252. A byte order mark is dropped.
    /// </summary>
    public static string DecodeText(byte[] bytes)
    {
        var span = bytes.AsSpan();
        if (span.StartsWith(new byte[] { 0xEF, 0xBB, 0xBF })) span = span[3..];
        try
        {
            return StrictUtf8.GetString(span);
        }
        catch (DecoderFallbackException)
        {
            return FileEncoding.GetString(span);
        }
    }

    /// <summary>
    /// The My Games copy of Starfield.ccc replaces the install copy, even when it is empty.
    /// </summary>
    private static IReadOnlySet<string> ReadCcc(GameLocations locations)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var gamePath in new[] { StarfieldKnownPaths.MyGamesCcc, StarfieldKnownPaths.GameCcc })
        {
            var path = locations.ToAbsolutePath(gamePath);
            if (!path.FileExists) continue;
            foreach (var line in DecodeText(File.ReadAllBytes(path.ToString())).Split('\n'))
            {
                var name = line.Trim();
                if (name.Length > 0 && !name.StartsWith('#')) result.Add(name);
            }

            break;
        }

        return result;
    }

    /// <summary>
    /// sTestFile1..10 in [General], read from Starfield.ini (install), then Starfield_&lt;language&gt;.ini, then
    /// StarfieldCustom.ini; a later file replaces an earlier one's entry with the same number. Only entries naming a
    /// plugin that exists in Data count.
    /// </summary>
    private static IReadOnlyList<string> ReadTestFiles(GameLocations locations)
    {
        var entries = new Dictionary<int, string>();
        var files = new List<string> { locations.ToAbsolutePath(StarfieldKnownPaths.GameIni).ToString() };
        foreach (var dir in new[] { locations.ToAbsolutePath(new GamePath(LocationId.Game, "")), locations.ToAbsolutePath(new GamePath(LocationId.Preferences, "")) })
        {
            if (!dir.DirectoryExists()) continue;
            files.AddRange(Directory.EnumerateFiles(dir.ToString(), "Starfield_*.ini").Order(StringComparer.OrdinalIgnoreCase));
        }
        files.Add(locations.ToAbsolutePath(StarfieldKnownPaths.CustomIni).ToString());

        foreach (var file in files)
        {
            if (!File.Exists(file)) continue;
            foreach (var (index, value) in ParseTestFiles(File.ReadAllText(file)))
                entries[index] = value;
        }

        var data = locations.ToAbsolutePath(KnownPaths.Data).ToString();
        return entries.OrderBy(e => e.Key)
            .Select(e => e.Value)
            .Where(v => v.Length > 0 && File.Exists(Path.Combine(data, v)))
            .ToList();
    }

    public static IEnumerable<(int Index, string Value)> ParseTestFiles(string iniText)
    {
        var inGeneral = false;
        foreach (var rawLine in iniText.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.StartsWith('[') && line.EndsWith(']'))
            {
                inGeneral = line[1..^1].Trim().Equals("General", StringComparison.OrdinalIgnoreCase);
                continue;
            }

            if (!inGeneral || line.StartsWith(';') || line.StartsWith('#')) continue;
            var eq = line.IndexOf('=');
            if (eq <= 0) continue;
            var key = line[..eq].Trim();
            if (!key.StartsWith("sTestFile", StringComparison.OrdinalIgnoreCase)) continue;
            if (!int.TryParse(key["sTestFile".Length..], out var index) || index is < 1 or > 10) continue;
            yield return (index, line[(eq + 1)..].Trim());
        }
    }
}
