using System.Buffers.Binary;

namespace Cardsift.Scanning;

/// <summary>
/// Recognizes font files by their first bytes. Fonts are skipped: they hold glyph outlines and tables, never
/// text a person typed, and their binary tables give false positives. Checks are strict enough that a text file
/// never matches by chance: each needs a binary version number or table count after the signature.
/// </summary>
internal static class FontFormats
{
    // The version tag that starts a TrueType font (1.0).
    private static ReadOnlySpan<byte> TrueTypeTag => [0x00, 0x01, 0x00, 0x00];

    public static bool IsFont(ReadOnlySpan<byte> s) =>
        IsSfnt(s) || IsCollection(s) || IsWoff(s) || IsEmbeddedOpenType(s) || IsType1(s);

    // TrueType and OpenType: a version tag, then the table count and binary search fields that must agree.
    private static bool IsSfnt(ReadOnlySpan<byte> s)
    {
        if (s.Length < 12)
        {
            return false;
        }

        ReadOnlySpan<byte> tag = s[..4];
        bool knownTag = tag.SequenceEqual(TrueTypeTag) || tag.SequenceEqual("OTTO"u8) || tag.SequenceEqual("true"u8);
        return knownTag && TableDirectoryAgrees(s.Slice(4, 8));
    }

    // numTables, then (after searchRange) entrySelector, which is log2 of the largest power of two not above
    // numTables. Both are big-endian with a 0 high byte, which text never has. searchRange and rangeShift are
    // derived too, but some fonts that ship with Windows (Corbel, for one) have them wrong, so they're not checked.
    private static bool TableDirectoryAgrees(ReadOnlySpan<byte> d)
    {
        int tables = BinaryPrimitives.ReadUInt16BigEndian(d);
        return tables is > 0 and < 256 && BinaryPrimitives.ReadUInt16BigEndian(d[4..]) == 31 - int.LeadingZeroCount(tables);
    }

    // Font collection (TTC, OTC): "ttcf", version 1.0 or 2.0.
    private static bool IsCollection(ReadOnlySpan<byte> s) =>
        s.Length >= 12 && s.StartsWith("ttcf"u8) && s[4] == 0 && s[5] is 1 or 2 && s[6] == 0 && s[7] == 0;

    // WOFF and WOFF2 (web fonts): signature, then the flavor of the font inside.
    private static bool IsWoff(ReadOnlySpan<byte> s)
    {
        if (s.Length < 8 || !(s.StartsWith("wOFF"u8) || s.StartsWith("wOF2"u8)))
        {
            return false;
        }

        ReadOnlySpan<byte> flavor = s.Slice(4, 4);
        return flavor.SequenceEqual(TrueTypeTag) || flavor.SequenceEqual("OTTO"u8)
            || flavor.SequenceEqual("true"u8) || flavor.SequenceEqual("ttcf"u8);
    }

    // Embedded OpenType (EOT, old Internet Explorer web fonts): a little-endian version at 8 and "LP" at 34.
    private static bool IsEmbeddedOpenType(ReadOnlySpan<byte> s)
    {
        if (s.Length < 36 || s[34] != 0x4C || s[35] != 0x50)
        {
            return false;
        }

        uint version = BinaryPrimitives.ReadUInt32LittleEndian(s.Slice(8, 4));
        return version is 0x00010000 or 0x00020001 or 0x00020002;
    }

    // PostScript Type 1 in binary form (PFB): segment marker 0x80 0x01, a 4-byte length, then the font's header.
    private static bool IsType1(ReadOnlySpan<byte> s) =>
        s.Length >= 16 && s[0] == 0x80 && s[1] == 0x01
        && (s[6..].StartsWith("%!PS-AdobeFont"u8) || s[6..].StartsWith("%!FontType1"u8));
}
