using System.Buffers.Binary;

namespace Cardsift.Scanning;

/// <summary>
/// Recognizes audio files by their first bytes. Audio is skipped like images and video: compressed sound gives
/// false positives, and card numbers in recordings would need speech recognition. Checks are strict enough that
/// a text file never matches by chance: each needs a byte text doesn't start with (0xFF, which UTF-8 never
/// uses, or a byte below 0x20) or several fields to agree.
/// </summary>
internal static class AudioFormats
{
    // ISO base media brands of audio-only MP4 files: M4A, M4B (audiobooks), M4P (protected).
    private static readonly byte[][] AudioBrands = [.. new[] { "M4A ", "M4B ", "M4P " }.Select(System.Text.Encoding.ASCII.GetBytes)];

    public static bool IsAudio(ReadOnlySpan<byte> start) =>
        IsId3(start) || IsMpegAudioFrame(start) || IsAdts(start) || IsWave(start) || IsAiff(start) || IsFlac(start)
        || IsOgg(start) || IsMidi(start) || IsAmr(start) || IsIsoAudio(start);

    // MP3 with an ID3v2 tag: "ID3", major version 2 to 4, revision 0.
    private static bool IsId3(ReadOnlySpan<byte> s) =>
        s.Length >= 10 && s.StartsWith("ID3"u8) && s[3] is >= 2 and <= 4 && s[4] == 0;

    // MP3 (or MP2) without a tag: an MPEG audio frame header. Layer I is left out because its header can be
    // FF FE, the UTF-16 byte order mark.
    private static bool IsMpegAudioFrame(ReadOnlySpan<byte> s)
    {
        if (s.Length < 4 || s[0] != 0xFF || (s[1] & 0xE0) != 0xE0)
        {
            return false;
        }

        int version = (s[1] >> 3) & 3;     // 01 is reserved
        int layer = (s[1] >> 1) & 3;       // 01 layer III, 10 layer II
        int bitrate = s[2] >> 4;           // 0000 free format, 1111 invalid
        int sampleRate = (s[2] >> 2) & 3;  // 11 reserved
        return version != 1 && layer is 1 or 2 && bitrate is not 0 and not 15 && sampleRate != 3;
    }

    // AAC in ADTS frames: 12-bit sync, layer 00, and a valid sampling frequency index.
    private static bool IsAdts(ReadOnlySpan<byte> s) =>
        s.Length >= 7 && s[0] == 0xFF && (s[1] & 0xF6) == 0xF0 && ((s[2] >> 2) & 0x0F) < 13;

    private static bool IsWave(ReadOnlySpan<byte> s) =>
        s.Length >= 12 && s.StartsWith("RIFF"u8) && s.Slice(8, 4).SequenceEqual("WAVE"u8);

    private static bool IsAiff(ReadOnlySpan<byte> s) =>
        s.Length >= 12 && s.StartsWith("FORM"u8) && (s.Slice(8, 4).SequenceEqual("AIFF"u8) || s.Slice(8, 4).SequenceEqual("AIFC"u8));

    // FLAC: "fLaC", then the STREAMINFO block header (type 0, length 34).
    private static bool IsFlac(ReadOnlySpan<byte> s) =>
        s.Length >= 8 && s.StartsWith("fLaC"u8) && (s[4] & 0x7F) == 0 && s[5] == 0 && s[6] == 0 && s[7] == 34;

    // Ogg (Vorbis, Opus, and also Theora video): "OggS", stream version 0.
    private static bool IsOgg(ReadOnlySpan<byte> s) => s.Length >= 5 && s.StartsWith("OggS"u8) && s[4] == 0;

    // MIDI: "MThd" and a header length of 6.
    private static bool IsMidi(ReadOnlySpan<byte> s) =>
        s.Length >= 8 && s.StartsWith("MThd"u8) && BinaryPrimitives.ReadUInt32BigEndian(s.Slice(4, 4)) == 6;

    // AMR voice recordings (phones): "#!AMR\n" or "#!AMR-WB\n".
    private static bool IsAmr(ReadOnlySpan<byte> s) => s.StartsWith("#!AMR\n"u8) || s.StartsWith("#!AMR-WB\n"u8);

    private static bool IsIsoAudio(ReadOnlySpan<byte> s)
    {
        if (!VideoFormats.IsIsoMediaHeader(s))
        {
            return false;
        }

        foreach (byte[] brand in AudioBrands)
        {
            if (s.Slice(8, 4).SequenceEqual(brand))
            {
                return true;
            }
        }

        return false;
    }
}
