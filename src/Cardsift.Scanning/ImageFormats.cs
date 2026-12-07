using System.Buffers.Binary;

namespace Cardsift.Scanning;

/// <summary>
/// Recognizes image files by their first bytes. Images are skipped: their compressed pixel data
/// gives false positives, and reading text in pictures (OCR) is not part of this version.
/// Checks are strict enough that a text file never matches by chance.
/// </summary>
internal static class ImageFormats
{
    private static readonly byte[][] Signatures =
    [
        [0xFF, 0xD8, 0xFF],                                     // JPEG
        [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A],       // PNG
        "GIF87a"u8.ToArray(),                                   // GIF
        "GIF89a"u8.ToArray(),
        [0x49, 0x49, 0x2A, 0x00],                               // TIFF (and camera raw files built on it)
        [0x4D, 0x4D, 0x00, 0x2A],
    ];

    // ISO base media brands used by HEIC, HEIF and AVIF images (not video).
    private static readonly byte[][] ImageBrands =
        [.. new[] { "heic", "heix", "hevc", "heim", "heis", "mif1", "msf1", "avif", "avis" }.Select(System.Text.Encoding.ASCII.GetBytes)];

    public static bool IsImage(ReadOnlySpan<byte> start)
    {
        foreach (byte[] signature in Signatures)
        {
            if (start.StartsWith(signature))
            {
                return true;
            }
        }

        return IsWebP(start) || IsBmp(start) || IsIcon(start) || IsHeifOrAvif(start);
    }

    private static bool IsWebP(ReadOnlySpan<byte> s) =>
        s.Length >= 12 && s.StartsWith("RIFF"u8) && s.Slice(8, 4).SequenceEqual("WEBP"u8);

    // "BM" alone could start a text file, so also check the reserved bytes and the size of the header that follows.
    private static bool IsBmp(ReadOnlySpan<byte> s)
    {
        if (s.Length < 18 || !s.StartsWith("BM"u8) || BinaryPrimitives.ReadUInt32LittleEndian(s.Slice(6, 4)) != 0)
        {
            return false;
        }

        uint header = BinaryPrimitives.ReadUInt32LittleEndian(s.Slice(14, 4));
        return header is 12 or 40 or 52 or 56 or 64 or 108 or 124;
    }

    // ICO and CUR: reserved 0, type 1 or 2, at least one image, and the first entry's reserved byte is 0.
    private static bool IsIcon(ReadOnlySpan<byte> s) =>
        s.Length >= 22
        && s[0] == 0 && s[1] == 0 && (s[2] == 1 || s[2] == 2) && s[3] == 0
        && BinaryPrimitives.ReadUInt16LittleEndian(s.Slice(4, 2)) > 0
        && s[9] == 0;

    private static bool IsHeifOrAvif(ReadOnlySpan<byte> s)
    {
        if (s.Length < 12 || !s.Slice(4, 4).SequenceEqual("ftyp"u8))
        {
            return false;
        }

        foreach (byte[] brand in ImageBrands)
        {
            if (s.Slice(8, 4).SequenceEqual(brand))
            {
                return true;
            }
        }

        return false;
    }
}
