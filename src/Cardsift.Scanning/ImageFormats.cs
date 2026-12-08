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
        [0x49, 0x49, 0xBC, 0x01],                               // JPEG XR (HD Photo)
        [.. "8BPS"u8, 0x00, 0x01],                              // Photoshop (PSD)
        [.. "8BPS"u8, 0x00, 0x02],                              // Photoshop large document (PSB)
        [0x00, 0x00, 0x00, 0x0C, .. "jP  "u8, 0x0D, 0x0A, 0x87, 0x0A],  // JPEG 2000 (JP2, JPX)
        [0xFF, 0x4F, 0xFF, 0x51],                               // JPEG 2000 codestream (J2K)
        [0xFF, 0x0A],                                           // JPEG XL codestream
        [0x00, 0x00, 0x00, 0x0C, .. "JXL "u8, 0x0D, 0x0A, 0x87, 0x0A],  // JPEG XL container
        [.. "IIRO"u8, 0x08, 0x00],                              // Olympus raw (ORF)
        [.. "IIRS"u8, 0x08, 0x00],
        [.. "IIU"u8, 0x00, 0x08, 0x00, 0x00, 0x00],             // Panasonic raw (RW2)
        "FUJIFILMCCD-RAW "u8.ToArray(),                         // Fujifilm raw (RAF)
        [.. "DDS "u8, 0x7C, 0x00, 0x00, 0x00],                  // DirectDraw surface (game and app textures)
        [0x76, 0x2F, 0x31, 0x01],                               // OpenEXR
    ];

    // ISO base media brands used by HEIC, HEIF and AVIF images (not video), and Canon CR3 raw files.
    private static readonly byte[][] ImageBrands =
        [.. new[] { "heic", "heix", "hevc", "heim", "heis", "mif1", "msf1", "avif", "avis", "crx " }.Select(System.Text.Encoding.ASCII.GetBytes)];

    public static bool IsImage(ReadOnlySpan<byte> start)
    {
        foreach (byte[] signature in Signatures)
        {
            if (start.StartsWith(signature))
            {
                return true;
            }
        }

        return IsWebP(start) || IsBmp(start) || IsIcon(start) || IsHeifOrAvif(start) || IsAppleIcon(start);
    }

    // macOS icon (ICNS): "icns" and the file length, big-endian; a first length byte of 0 rules out text.
    private static bool IsAppleIcon(ReadOnlySpan<byte> s) =>
        s.Length >= 8 && s.StartsWith("icns"u8) && s[4] == 0 && BinaryPrimitives.ReadUInt32BigEndian(s.Slice(4, 4)) >= 8;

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
