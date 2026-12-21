using System.Buffers.Binary;
using System.Text;
using Mutagen.Bethesda.Plugins;
using Mutagen.Bethesda.Plugins.Records;
using Mutagen.Bethesda.Starfield;

namespace NexusMods.Games.CreationEngine.Starfield;

/// <summary>
/// Afterburn: reads only what Afterburn needs from a Starfield plugin's header record (TES4): its flags and the
/// plugins it depends on (MAST). Mutagen's full reader can't open a Starfield plugin that has masters unless it is
/// first told whether each master is a full, medium or small plugin, which would mean reading every master first.
/// The header itself doesn't need that.
/// </summary>
public static class StarfieldPluginHeaderReader
{
    private const int RecordHeaderSize = 24;
    private const int MaxHeaderSize = 16 * 1024 * 1024;

    // Plugin names in headers use the Windows-1252 code page.
    private static readonly Encoding StringEncoding = CreateEncoding();

    private static Encoding CreateEncoding()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        return Encoding.GetEncoding(1252);
    }

    public static IMod Read(Stream stream, ModKey key)
    {
        Span<byte> header = stackalloc byte[RecordHeaderSize];
        stream.ReadExactly(header);

        if (!header[..4].SequenceEqual("TES4"u8))
            throw new InvalidDataException($"`{key}` is not a plugin file (no TES4 header)");

        var dataSize = BinaryPrimitives.ReadUInt32LittleEndian(header[4..]);
        var flags = BinaryPrimitives.ReadUInt32LittleEndian(header[8..]);
        if (dataSize > MaxHeaderSize)
            throw new InvalidDataException($"`{key}` has an impossible header size ({dataSize} bytes)");

        var data = new byte[dataSize];
        stream.ReadExactly(data);

        var mod = new StarfieldMod(key, StarfieldRelease.Starfield);
        mod.ModHeader.Flags = (StarfieldModHeader.HeaderFlag)flags;

        var pos = 0;
        uint? bigSize = null;
        while (pos + 6 <= data.Length)
        {
            var type = Encoding.ASCII.GetString(data, pos, 4);
            int size = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(pos + 4));
            pos += 6;

            if (bigSize is { } big)
            {
                // The XXXX entry before this one held the real size.
                size = checked((int)big);
                bigSize = null;
            }

            if (pos + size > data.Length)
                throw new InvalidDataException($"`{key}` has a damaged header ({type} runs past the end)");

            if (type == "XXXX")
            {
                if (size < 4) throw new InvalidDataException($"`{key}` has a damaged header (bad XXXX)");
                bigSize = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(pos));
            }
            else if (type == "MAST")
            {
                // Stop at the first null; names are Windows-1252.
                var raw = data.AsSpan(pos, size);
                var end = raw.IndexOf((byte)0);
                var name = StringEncoding.GetString(end >= 0 ? raw[..end] : raw);
                mod.ModHeader.MasterReferences.Add(new MasterReference { Master = ModKey.FromFileName(name) });
            }

            pos += size;
        }

        return mod;
    }
}
