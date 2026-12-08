using System.Text;
using System.Text.Json;

namespace Cardsift.Scanning.Tests;

public class VideoFormatsTests
{
    public static TheoryData<string, byte[]> Videos => new()
    {
        { "mp4 isom", [0, 0, 0, 0x18, .. "ftypisom"u8, 0, 0, 2, 0] },
        { "mp4 mp42", [0, 0, 0, 0x20, .. "ftypmp42"u8, 0, 0, 0, 0] },
        { "m4v", [0, 0, 0, 0x1C, .. "ftypM4V "u8, 0, 0, 0, 1] },
        { "mov", [0, 0, 0, 0x14, .. "ftypqt  "u8, 0, 0, 2, 0] },
        { "3gp", [0, 0, 0, 0x18, .. "ftyp3gp5"u8, 0, 0, 0, 0] },
        { "old quicktime moov", [0, 0, 0x10, 0, .. "moov"u8, 0, 0, 0, 0x6C] },
        { "old quicktime wide", [0, 0, 0, 8, .. "wide"u8, 0, 0, 0, 0] },
        { "mkv / webm", [0x1A, 0x45, 0xDF, 0xA3, 0x9F, 0x42, 0x86, 0x81] },
        { "wmv", [0x30, 0x26, 0xB2, 0x75, 0x8E, 0x66, 0xCF, 0x11, 0xA6, 0xD9] },
        { "mpeg program stream", [0, 0, 1, 0xBA, 0x44, 0, 4, 0] },
        { "mpeg video stream", [0, 0, 1, 0xB3, 0x14, 0, 0xF0, 0x13] },
        { "avi", [.. "RIFF"u8, 0x24, 0, 0, 0, .. "AVI LIST"u8] },
        { "flv", [.. "FLV"u8, 1, 5, 0, 0, 0, 9] },
        { "realmedia", [.. ".RMF"u8, 0, 0, 0, 0x12, 0, 0] },
        { "transport stream", Packets(188, 0) },
        { "m2ts", Packets(192, 4) },
    };

    public static TheoryData<string, byte[]> NotVideos => new()
    {
        { "heic image", [0, 0, 0, 0x18, .. "ftypheic"u8, 0, 0, 0, 0] },
        { "m4a audio (counted as audio)", [0, 0, 0, 0x20, .. "ftypM4A "u8, 0, 0, 0, 0] },
        { "text with ftyp at offset 4", Encoding.ASCII.GetBytes("abc ftypisom 4111111111111111") },
        { "text with moov at offset 4", Encoding.ASCII.GetBytes("1234moov,4111111111111111") },
        { "ftyp with box size 0", [0, 0, 0, 0, .. "ftypisom"u8, 0, 0, 0, 0] },
        { "wave audio", [.. "RIFF"u8, 0x24, 0, 0, 0, .. "WAVEfmt "u8] },
        { "webp image", [.. "RIFF"u8, 0x24, 0, 0, 0, .. "WEBPVP8 "u8] },
        { "fixed-width text records starting with G", FixedWidthText(188) },
        { "fixed-width text records of 192 with G after 4", FixedWidthText(192, "0001G") },
        { "short transport stream", Packets(188, 0)[..400] },
        { "zip", [.. "PK"u8, 3, 4, 0, 0] },
        { "flv prefix only", [.. "FLV"u8] },
        { "empty", [] },
    };

    // Four or more packets with the sync byte at each packet start and binary headers (PID 0, a 0 byte).
    private static byte[] Packets(int size, int first)
    {
        var b = new byte[size * 5];
        for (int p = first; p < b.Length; p += size)
        {
            b[p] = 0x47;
            b[p + 1] = 0x40;
            b[p + 3] = 0x10;
        }

        return b;
    }

    private static byte[] FixedWidthText(int record, string start = "G")
    {
        var text = new StringBuilder();
        for (int i = 0; i < 6; i++)
        {
            string line = $"{start}ARCIA,{TestCards.Visa},2025-01-0{i}";
            text.Append(line.PadRight(record - 2)).Append("\r\n");
        }

        return Encoding.ASCII.GetBytes(text.ToString());
    }

    [Theory]
    [MemberData(nameof(Videos))]
    public void Recognizes_videos(string name, byte[] start)
    {
        Assert.True(VideoFormats.IsVideo(start), name);
    }

    [Theory]
    [MemberData(nameof(NotVideos))]
    public void Does_not_mistake_other_files_for_videos(string name, byte[] start)
    {
        Assert.False(VideoFormats.IsVideo(start), name);
    }

    [Fact]
    public void Video_is_skipped_counted_and_not_listed()
    {
        using var t = new TempFolder();
        // Card-number-like digits inside a video are not reported: videos aren't scanned in this version.
        t.WriteBytes("clip.mp4", [0, 0, 0, 0x18, .. "ftypisom"u8, .. Encoding.ASCII.GetBytes($" {TestCards.Visa} ")]);
        t.WriteBytes("clip.mp4.txt", [.. Encoding.ASCII.GetBytes($"not a video {TestCards.Amex}")]);
        ScanResult r = Scanner.Run(new ScanOptions
        {
            Targets = [t.Data],
            BackgroundMode = false,
            OutputRoot = t.Output,
            RunModeOverride = RunMode.StandardUser,
            BackupRightsOverride = false,
        }, null, CancellationToken.None);

        Assert.Equal(ScanStatus.Complete, r.Status);
        Assert.Equal(1, r.VideosSkipped);
        Assert.Equal(0, r.ImagesSkipped);
        Assert.Equal(1, r.FilesScanned);
        Assert.Equal(1, r.Findings);
        List<JsonElement> records = [.. File.ReadAllLines(r.ReportPath).Select(l => JsonElement.Parse(l))];
        Assert.Equal(1, records[^1].GetProperty("videos_skipped").GetInt64());
        Assert.DoesNotContain(records, e => e.GetProperty("type").GetString() == "not_scanned");
        Assert.Equal(new FileInfo(Path.Join(t.Data, "clip.mp4.txt")).Length, r.BytesScanned);
    }

    [Fact]
    public void Video_bytes_are_never_fed_and_the_buffer_is_cleared()
    {
        using var t = new TempFolder();
        string path = t.WriteBytes("a.mkv", [0x1A, 0x45, 0xDF, 0xA3, .. Encoding.ASCII.GetBytes($" {TestCards.Visa} ")]);
        using var scanner = new FileScanner();
        int findings = 0;
        FileScanResult result = scanner.Scan(path, _ => findings++, CancellationToken.None);
        Assert.True(result.IsVideo);
        Assert.False(result.IsImage);
        Assert.Equal(0, findings);
        Assert.True(scanner.Buffer.IndexOfAnyExcept((byte)0) < 0);
    }
}
