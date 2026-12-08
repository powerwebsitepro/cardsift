using System.Buffers.Binary;

namespace Cardsift.Scanning;

/// <summary>
/// Recognizes video files by their first bytes. Videos are skipped like images: their compressed frames give
/// false positives, they are often gigabytes each, and reading text in video is not part of this version.
/// Checks are strict enough that a text file never matches by chance: most signatures start with a byte
/// below 0x20 that text doesn't start with, and the rest need several fields to agree.
/// </summary>
internal static class VideoFormats
{
    private static readonly byte[][] Signatures =
    [
        [0x1A, 0x45, 0xDF, 0xA3],                               // Matroska (MKV) and WebM
        [0x30, 0x26, 0xB2, 0x75, 0x8E, 0x66, 0xCF, 0x11],       // ASF: WMV
        [0x00, 0x00, 0x01, 0xBA],                               // MPEG program stream (MPG, VOB)
        [0x00, 0x00, 0x01, 0xB3],                               // MPEG-1/2 video stream
        [0x46, 0x4C, 0x56, 0x01],                               // FLV ("FLV" + version 1)
        [0x2E, 0x52, 0x4D, 0x46, 0x00, 0x00, 0x00],             // RealMedia (".RMF" + header size)
    ];

    // ISO base media brands of MP4, MOV, M4V and 3GP video. HEIF/AVIF image brands are left to ImageFormats;
    // audio-only brands (M4A, M4B) are not video.
    private static readonly byte[][] VideoBrandPrefixes =
        [.. new[] { "iso", "mp41", "mp42", "mp71", "avc1", "M4V", "qt  ", "3gp", "3g2", "3ge", "3gg", "mmp4", "dash", "f4v ", "MSNV", "XAVC", "NDAS", "MQT " }
            .Select(System.Text.Encoding.ASCII.GetBytes)];

    public static bool IsVideo(ReadOnlySpan<byte> start)
    {
        foreach (byte[] signature in Signatures)
        {
            if (start.StartsWith(signature))
            {
                return true;
            }
        }

        return IsIsoMedia(start) || IsOldQuickTime(start) || IsAvi(start) || IsTransportStream(start);
    }

    /// <summary>ISO base media (MP4 and relatives): a plausible box size, then "ftyp"; the major brand follows at 8.</summary>
    internal static bool IsIsoMediaHeader(ReadOnlySpan<byte> s) =>
        s.Length >= 12 && s.Slice(4, 4).SequenceEqual("ftyp"u8) && PlausibleBoxSize(s);

    private static bool IsIsoMedia(ReadOnlySpan<byte> s)
    {
        if (!IsIsoMediaHeader(s))
        {
            return false;
        }

        ReadOnlySpan<byte> brand = s.Slice(8, 4);
        foreach (byte[] prefix in VideoBrandPrefixes)
        {
            if (brand.StartsWith(prefix))
            {
                return true;
            }
        }

        return false;
    }

    // QuickTime files from before "ftyp" start straight with a movie, data or padding box.
    private static bool IsOldQuickTime(ReadOnlySpan<byte> s) =>
        s.Length >= 8 && PlausibleBoxSize(s)
        && (s.Slice(4, 4).SequenceEqual("moov"u8) || s.Slice(4, 4).SequenceEqual("mdat"u8) || s.Slice(4, 4).SequenceEqual("wide"u8));

    // A first box of 8 bytes to 16 MB: the first byte is 0, which text never starts with.
    private static bool PlausibleBoxSize(ReadOnlySpan<byte> s)
    {
        uint size = BinaryPrimitives.ReadUInt32BigEndian(s);
        return size is >= 8 and < 0x0100_0000 || size == 1; // 1: a 64-bit size follows
    }

    private static bool IsAvi(ReadOnlySpan<byte> s) =>
        s.Length >= 12 && s.StartsWith("RIFF"u8) && s.Slice(8, 4).SequenceEqual("AVI "u8);

    // MPEG transport stream (TS, M2TS, MTS): a sync byte 0x47 at the start of every 188-byte packet, or of every
    // 192-byte packet after a 4-byte timestamp. Four packets in a row must agree, and the first packet must hold
    // a 0 byte (packet headers and tables are full of them), so fixed-width text records starting with "G" don't match.
    private static bool IsTransportStream(ReadOnlySpan<byte> s) => SyncEvery(s, 0, 188) || SyncEvery(s, 4, 192);

    private static bool SyncEvery(ReadOnlySpan<byte> s, int first, int packet)
    {
        const int Packets = 4;
        if (s.Length < first + (packet * (Packets - 1)) + 1)
        {
            return false;
        }

        for (int i = 0; i < Packets; i++)
        {
            if (s[first + (packet * i)] != 0x47)
            {
                return false;
            }
        }

        return s.Slice(0, first + packet).Contains((byte)0);
    }
}
