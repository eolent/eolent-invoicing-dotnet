using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace Eolent.Invoicing.Pdf;

/// <summary>
/// A TrueType font cut down to some glyphs: the glyph numbers stay, so the character map and the metrics stay right, and every other glyph is left without an outline. The layout tables are dropped: nothing shapes
/// with them. The format is the one of the OpenType specification (tables <c>glyf</c>, <c>loca</c>, <c>head</c>, <c>post</c>).
/// </summary>
internal static class TrueTypeSubset
{
    private static readonly string[] Kept = ["OS/2", "cmap", "cvt ", "fpgm", "glyf", "head", "hhea", "hmtx", "loca", "maxp", "name", "post", "prep"];

    /// <summary>The subset, or null for a font without TrueType outlines (OpenType CFF, a collection) or one that cannot be read, which is then embedded as it is.</summary>
    internal static byte[]? Of(byte[] font, IReadOnlySet<ushort> glyphs)
    {
        try
        {
            return Cut(font, glyphs);
        }
        catch (Exception e) when (e is ArgumentOutOfRangeException or IndexOutOfRangeException or OverflowException)
        {
            return null;
        }
    }

    private static byte[]? Cut(byte[] font, IReadOnlySet<ushort> glyphs)
    {
        if (U32(font, 0) is not (0x00010000u or 0x74727565u))
        {
            return null;
        }

        var tables = new SortedDictionary<string, byte[]>(StringComparer.Ordinal);
        for (var i = 0; i < U16(font, 4); i++)
        {
            var record = 12 + (16 * i);
            var tag = Encoding.ASCII.GetString(font, record, 4);
            if (Kept.Contains(tag, StringComparer.Ordinal))
            {
                tables[tag] = font.AsSpan((int)U32(font, record + 8), (int)U32(font, record + 12)).ToArray();
            }
        }

        if (!tables.TryGetValue("glyf", out var glyf) || !tables.TryGetValue("loca", out var loca) || !tables.TryGetValue("head", out var head) || !tables.TryGetValue("maxp", out var maxp))
        {
            return null;
        }

        var count = U16(maxp, 4);
        var isLong = U16(head, 50) != 0;
        int Offset(int glyph) => isLong ? (int)U32(loca, glyph * 4) : U16(loca, glyph * 2) * 2;

        // The missing-glyph outline, the glyphs asked for, and the parts of those that are put together from other glyphs.
        var used = new HashSet<int>();
        var wanted = new Stack<int>(glyphs.Select(static g => (int)g).Append(0));
        while (wanted.TryPop(out var glyph))
        {
            if (glyph >= count || !used.Add(glyph))
            {
                continue;
            }

            var at = Offset(glyph);
            if (Offset(glyph + 1) - at < 10 || (short)U16(glyf, at) >= 0)
            {
                continue;
            }

            var part = at + 10;
            int flags;
            do
            {
                flags = U16(glyf, part);
                wanted.Push(U16(glyf, part + 2));
                part += 4 + ((flags & 0x0001) != 0 ? 4 : 2) + ((flags & 0x0008) != 0 ? 2 : (flags & 0x0040) != 0 ? 4 : (flags & 0x0080) != 0 ? 8 : 0);
            }
            while ((flags & 0x0020) != 0);
        }

        var outlines = new List<byte>();
        var offsets = new byte[(count + 1) * 4];
        for (var glyph = 0; glyph < count; glyph++)
        {
            BinaryPrimitives.WriteUInt32BigEndian(offsets.AsSpan(glyph * 4), (uint)outlines.Count);
            if (used.Contains(glyph))
            {
                outlines.AddRange(glyf.AsSpan(Offset(glyph), Offset(glyph + 1) - Offset(glyph)));
                while (outlines.Count % 4 != 0)
                {
                    outlines.Add(0);
                }
            }
        }

        BinaryPrimitives.WriteUInt32BigEndian(offsets.AsSpan(count * 4), (uint)outlines.Count);
        tables["glyf"] = [.. outlines];
        tables["loca"] = offsets;
        BinaryPrimitives.WriteUInt16BigEndian(head.AsSpan(50), 1);
        BinaryPrimitives.WriteUInt32BigEndian(head.AsSpan(8), 0);

        // post version 3.0: the header without the list of glyph names.
        if (tables.TryGetValue("post", out var post))
        {
            var header = post.AsSpan(0, 32).ToArray();
            BinaryPrimitives.WriteUInt32BigEndian(header, 0x00030000);
            tables["post"] = header;
        }

        return Write(tables);
    }

    private static byte[] Write(SortedDictionary<string, byte[]> tables)
    {
        var directory = 12 + (16 * tables.Count);
        var output = new byte[directory + tables.Values.Sum(static t => Padded(t.Length))];
        var power = 1 << (int)Math.Log2(tables.Count);
        BinaryPrimitives.WriteUInt32BigEndian(output, 0x00010000);
        BinaryPrimitives.WriteUInt16BigEndian(output.AsSpan(4), (ushort)tables.Count);
        BinaryPrimitives.WriteUInt16BigEndian(output.AsSpan(6), (ushort)(power * 16));
        BinaryPrimitives.WriteUInt16BigEndian(output.AsSpan(8), (ushort)Math.Log2(power));
        BinaryPrimitives.WriteUInt16BigEndian(output.AsSpan(10), (ushort)((tables.Count - power) * 16));

        var at = directory;
        var record = 12;
        var headAt = 0;
        foreach (var (tag, table) in tables)
        {
            table.CopyTo(output, at);
            Encoding.ASCII.GetBytes(tag, output.AsSpan(record, 4));
            BinaryPrimitives.WriteUInt32BigEndian(output.AsSpan(record + 4), Checksum(output.AsSpan(at, Padded(table.Length))));
            BinaryPrimitives.WriteUInt32BigEndian(output.AsSpan(record + 8), (uint)at);
            BinaryPrimitives.WriteUInt32BigEndian(output.AsSpan(record + 12), (uint)table.Length);
            headAt = tag == "head" ? at : headAt;
            at += Padded(table.Length);
            record += 16;
        }

        BinaryPrimitives.WriteUInt32BigEndian(output.AsSpan(headAt + 8), unchecked(0xB1B0AFBAu - Checksum(output)));
        return output;
    }

    private static int Padded(int length) => (length + 3) & ~3;

    private static uint Checksum(ReadOnlySpan<byte> data)
    {
        var sum = 0u;
        for (var i = 0; i + 4 <= data.Length; i += 4)
        {
            sum = unchecked(sum + BinaryPrimitives.ReadUInt32BigEndian(data[i..]));
        }

        return sum;
    }

    private static ushort U16(byte[] data, int at) => BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(at));

    private static uint U32(byte[] data, int at) => BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(at));
}
