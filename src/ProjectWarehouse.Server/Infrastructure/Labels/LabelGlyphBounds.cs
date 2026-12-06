using System.Buffers.Binary;
using PdfSharp.Drawing;
using PdfSharp.Fonts;

namespace ProjectWarehouse.Server.Infrastructure.Labels;

internal readonly ref struct LabelGlyphBounds
{
    private readonly ReadOnlySpan<byte> _offsets;
    private readonly ReadOnlySpan<byte> _glyphs;
    private readonly bool _longOffsets;

    public LabelGlyphBounds(ReadOnlySpan<byte> fontData)
    {
        var header = FindTable(fontData, "head"u8);
        _offsets = FindTable(fontData, "loca"u8);
        _glyphs = FindTable(fontData, "glyf"u8);
        _longOffsets = header.Length >= 52 && BinaryPrimitives.ReadInt16BigEndian(header[50..]) == 1;
    }

    public (double Top, double Bottom)? MeasureLine(string line, XFont unitFont)
    {
        var size = _longOffsets ? 4 : 2;
        var above = int.MinValue;
        var below = int.MaxValue;
        foreach (var glyph in GlyphHelper.GlyphIndicesFromString(line, unitFont))
        {
            var index = glyph.GlyphIndex * size;
            if (index + 2 * size > _offsets.Length)
                return null;

            var start = ReadOffset(index);
            var end = ReadOffset(index + size);
            if (start == end)
                continue;
            if (start > end || end > _glyphs.Length || end - start < 10)
                return null;

            var bounds = _glyphs[(int)start..(int)end];
            below = Math.Min(below, BinaryPrimitives.ReadInt16BigEndian(bounds[4..]));
            above = Math.Max(above, BinaryPrimitives.ReadInt16BigEndian(bounds[8..]));
        }

        var units = (double)unitFont.Metrics.UnitsPerEm;
        return above > below ? (-above / units, -below / units) : null;
    }

    private uint ReadOffset(int index) => _longOffsets
        ? BinaryPrimitives.ReadUInt32BigEndian(_offsets[index..])
        : 2u * BinaryPrimitives.ReadUInt16BigEndian(_offsets[index..]);

    private static ReadOnlySpan<byte> FindTable(ReadOnlySpan<byte> fontData, ReadOnlySpan<byte> tag)
    {
        if (fontData.Length < 12)
            return default;

        var count = BinaryPrimitives.ReadUInt16BigEndian(fontData[4..]);
        for (var offset = 12; offset < 12 + 16 * count && offset + 16 <= fontData.Length; offset += 16)
        {
            var entry = fontData.Slice(offset, 16);
            if (!entry[..4].SequenceEqual(tag))
                continue;

            var start = BinaryPrimitives.ReadUInt32BigEndian(entry[8..]);
            var length = BinaryPrimitives.ReadUInt32BigEndian(entry[12..]);
            if (start <= fontData.Length && length <= fontData.Length - start)
                return fontData.Slice((int)start, (int)length);
        }

        return default;
    }
}
