using System.Text;
using FluentAssertions;
using Mutagen.Bethesda.Plugins;
using Mutagen.Bethesda.Plugins.Records;
using Mutagen.Bethesda.Starfield;
using Xunit;
using StarfieldGame = NexusMods.Games.CreationEngine.Starfield.Starfield;

namespace NexusMods.Games.CreationEngine.Tests;

/// <summary>
/// Reads real plugins made with Starfield's Creation Kit (from LOOT's testing-plugins), plus hand-built edge cases.
/// </summary>
public class StarfieldPluginHeaderTests
{
    private static string PluginPath(string name) => Path.Combine(AppContext.BaseDirectory, "TestPlugins", name);

    internal static IMod Read(string name, byte[]? bytes = null)
    {
        using Stream stream = bytes is null ? File.OpenRead(PluginPath(name)) : new MemoryStream(bytes);
        return StarfieldGame.ParsePluginHeader(stream, ModKey.FromFileName(name));
    }

    internal static int Flags(IMod mod) => (int)((IStarfieldModGetter)mod).ModHeader.Flags;

    [Theory]
    [InlineData("Blank.full.esm", 0x001, new string[0])]
    [InlineData("Blank.medium.esm", 0x401, new string[0])]
    [InlineData("Blank.small.esm", 0x501, new string[0])]
    [InlineData("Blank.esp", 0x000, new string[0])]
    [InlineData("Blank - Override.full.esm", 0x201, new[] { "Blank.full.esm" })]
    [InlineData("Blank - Override.medium.esm", 0x601, new[] { "Blank.full.esm" })]
    [InlineData("Blank - Override.small.esm", 0x301, new[] { "Blank.full.esm" })]
    [InlineData("Blank - Override.esp", 0x200, new[] { "Blank.full.esm" })]
    public void ReadsRealPlugins(string name, int flags, string[] masters)
    {
        var plugin = Read(name);
        plugin.ModKey.FileName.String.Should().Be(name);
        plugin.MasterReferences.Select(m => m.Master.FileName.String).Should().Equal(masters);
        // Every header flag exactly as stored (master 0x1, small 0x100, update 0x200, medium 0x400).
        Flags(plugin).Should().Be(flags);
    }

    /// <summary>
    /// Builds a plugin header byte by byte: TES4 with HEDR, CNAM, MAST entries (no DATA after them, as in Starfield)
    /// and an optional XXXX large-size entry.
    /// </summary>
    internal static byte[] MakePluginBytes(int flags, string[] masters, bool withXxxx = false)
    {
        using var body = new MemoryStream();
        using (var w = new BinaryWriter(body, Encoding.ASCII, leaveOpen: true))
        {
            void Sub(string type, byte[] data, ushort? sizeOverride = null)
            {
                w.Write(Encoding.ASCII.GetBytes(type));
                w.Write(sizeOverride ?? (ushort)data.Length);
                w.Write(data);
            }

            using (var hedr = new MemoryStream())
            using (var hw = new BinaryWriter(hedr))
            {
                hw.Write(0.96f);
                hw.Write(0);
                hw.Write(0x800u);
                hw.Flush();
                Sub("HEDR", hedr.ToArray());
            }

            Sub("CNAM", Encoding.ASCII.GetBytes("Afterburn test\0"));
            if (withXxxx)
            {
                // A 70,000-byte ONAM, too big for a 16-bit size, announced by XXXX.
                Sub("XXXX", BitConverter.GetBytes(70_000u));
                Sub("ONAM", new byte[70_000], sizeOverride: 0);
            }

            foreach (var master in masters)
                Sub("MAST", Encoding.Latin1.GetBytes(master + "\0"));
        }

        using var file = new MemoryStream();
        using (var w = new BinaryWriter(file, Encoding.ASCII, leaveOpen: true))
        {
            w.Write(Encoding.ASCII.GetBytes("TES4"));
            w.Write((uint)body.Length);
            w.Write((uint)flags);
            w.Write(0u);
            w.Write(0u);
            w.Write((ushort)559);
            w.Write((ushort)0);
            w.Write(body.ToArray());
        }

        return file.ToArray();
    }

    [Fact]
    public void HandlesLargeEntriesAndAccentedNames()
    {
        var bytes = MakePluginBytes(0x1, ["Starfield.esm", "Café Mod.esm"], withXxxx: true);
        var plugin = Read("Patch.esm", bytes);
        plugin.MasterReferences.Select(m => m.Master.FileName.String).Should().Equal("Starfield.esm", "Café Mod.esm");
    }

    [Fact]
    public void ReadsTheBlueprintFlag()
    {
        // The same change LOOT's own test makes: set the blueprint bit (0x800) in the header flags.
        var bytes = File.ReadAllBytes(PluginPath("Blank - Override.full.esm"));
        bytes[0x09] |= 0x08;
        (Flags(Read("Blank - Override.full.esm", bytes)) & 0x800).Should().Be(0x800);
    }

    [Fact]
    public void NotAPluginIsBadData()
    {
        var act = () => Read("Fake.esm", "this is not a plugin, just some text."u8.ToArray());
        act.Should().Throw<InvalidDataException>();
    }

    [Fact]
    public void CutOffPluginIsAnError()
    {
        var bytes = File.ReadAllBytes(PluginPath("Blank - Override.full.esm"));
        var act = () => Read("Cut.esm", bytes[..30]);
        act.Should().Throw<Exception>();
    }
}
