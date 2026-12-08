namespace Cardsift.Scanning.Tests;

/// <summary>
/// Edge cases for the file-type checks, found by mutation testing: the shortest input each check accepts, every
/// shorter input (which must be rejected, never read past its end), and values just outside the accepted ranges.
/// </summary>
public class FormatBoundaryTests
{
    private static bool Detect(string kind, ReadOnlySpan<byte> s) => kind switch
    {
        "image" => ImageFormats.IsImage(s),
        "video" => VideoFormats.IsVideo(s),
        "audio" => AudioFormats.IsAudio(s),
        "font" => FontFormats.IsFont(s),
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    /// <summary>The shortest input each check accepts.</summary>
    public static TheoryData<string, string, byte[]> Shortest => new()
    {
        { "audio", "id3 v2.2", [.. "ID3"u8, 2, 0, 0, 0, 0, 0, 0] },
        { "audio", "wav", [.. "RIFF"u8, 0, 0, 0, 0, .. "WAVE"u8] },
        { "audio", "aiff", [.. "FORM"u8, 0, 0, 0, 0, .. "AIFF"u8] },
        { "audio", "aifc", [.. "FORM"u8, 0, 0, 0, 0, .. "AIFC"u8] },
        { "audio", "flac", [.. "fLaC"u8, 0, 0, 0, 34] },
        { "audio", "ogg", [.. "OggS"u8, 0] },
        { "audio", "midi", [.. "MThd"u8, 0, 0, 0, 6] },
        { "audio", "m4a", [0, 0, 0, 0x14, .. "ftypM4A "u8] },
        { "audio", "m4b", [0, 0, 0, 0x14, .. "ftypM4B "u8] },
        { "audio", "m4p", [0, 0, 0, 0x14, .. "ftypM4P "u8] },
        { "font", "truetype", [0, 1, 0, 0, 0, 1, 0, 16, 0, 0, 0, 0] },
        { "font", "collection", [.. "ttcf"u8, 0, 1, 0, 0, 0, 0, 0, 1] },
        { "font", "woff", [.. "wOFF"u8, 0, 1, 0, 0] },
        { "font", "woff2", [.. "wOF2"u8, .. "OTTO"u8] },
        { "font", "eot", Eot() },
        { "image", "icns", [.. "icns"u8, 0, 0, 0, 8] },
        { "image", "webp", [.. "RIFF"u8, 0, 0, 0, 0, .. "WEBP"u8] },
        { "image", "bmp", [.. "BM"u8, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 40, 0, 0, 0] },
        { "image", "heic", [0, 0, 0, 0x18, .. "ftypheic"u8] },
        { "video", "avi", [.. "RIFF"u8, 0, 0, 0, 0, .. "AVI "u8] },
        { "video", "mp4", [0, 0, 0, 0x14, .. "ftypisom"u8] },
        { "video", "old quicktime", [0, 0, 0, 8, .. "moov"u8] },
        { "video", "transport stream", TransportStream(0, 188) },
        { "video", "transport stream with timestamps", TransportStream(4, 192) },
    };

    [Theory]
    [MemberData(nameof(Shortest))]
    public void Shortest_input_is_recognized_and_anything_shorter_is_not(string kind, string name, byte[] sample)
    {
        Assert.True(Detect(kind, sample), name);
        for (int n = 0; n < sample.Length; n++)
        {
            Assert.False(Detect(kind, sample.AsSpan(0, n)), $"{name}, first {n} bytes");
        }
    }

    public static TheoryData<string> ImageBrands =>
        new("heic", "heix", "hevc", "heim", "heis", "mif1", "msf1", "avif", "avis", "crx ");

    [Theory]
    [MemberData(nameof(ImageBrands))]
    public void Every_image_brand_is_an_image(string brand)
    {
        byte[] start = [0, 0, 0, 0x18, .. "ftyp"u8, .. System.Text.Encoding.ASCII.GetBytes(brand), 0, 0, 0, 0];
        Assert.True(ImageFormats.IsImage(start), brand);
        Assert.False(VideoFormats.IsVideo(start), brand);
    }

    public static TheoryData<string, string, byte[]> JustOutside => new()
    {
        { "audio", "id3 version 5", [.. "ID3"u8, 5, 0, 0, 0, 0, 0, 0] },
        { "audio", "id3 version 1", [.. "ID3"u8, 1, 0, 0, 0, 0, 0, 0] },
        { "audio", "adts with sampling index 13", [0xFF, 0xF1, 13 << 2, 0, 0, 0, 0] },
        { "audio", "mpeg layer I (could be a UTF-16 byte order mark)", [0xFF, 0xFF, 0x90, 0] },
        { "video", "box of exactly 16 MB", [1, 0, 0, 0, .. "ftypisom"u8] },
        { "video", "box of 7 bytes", [0, 0, 0, 7, .. "ftypisom"u8] },
        { "image", "icns shorter than its header", [.. "icns"u8, 0, 0, 0, 7] },
        { "font", "no tables", [0, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0] },
        { "font", "256 tables", [0, 1, 0, 0, 1, 0, 0, 0, 0, 8, 0, 0] },
        { "video", "transport stream missing the fourth sync byte", TransportStream(0, 188, packets: 3) },
    };

    [Theory]
    [MemberData(nameof(JustOutside))]
    public void Values_just_outside_the_accepted_range_are_rejected(string kind, string name, byte[] sample)
    {
        Assert.False(Detect(kind, sample), name);
    }

    private static byte[] Eot()
    {
        var b = new byte[36];
        b[10] = 1;      // version 0x00010000, little-endian at 8
        b[34] = 0x4C;   // "LP"
        b[35] = 0x50;
        return b;
    }

    private static byte[] TransportStream(int first, int packet, int packets = 4)
    {
        var b = new byte[first + (packet * 3) + 1];
        for (int i = 0; i < packets; i++)
        {
            b[first + (packet * i)] = 0x47;
        }

        return b;
    }
}
