using System.Text;
using System.Text.Json;

namespace Cardsift.Scanning.Tests;

public class AudioFormatsTests
{
    public static TheoryData<string, byte[]> Audio => new()
    {
        { "mp3 with id3v2.3", [.. "ID3"u8, 3, 0, 0, 0, 0, 0x1F, 0x76] },
        { "mp3 with id3v2.4", [.. "ID3"u8, 4, 0, 0, 0, 0, 0, 0] },
        { "mp3 frame, mpeg1 layer III", [0xFF, 0xFB, 0x90, 0x64] },
        { "mp3 frame, mpeg2 layer III", [0xFF, 0xF3, 0x48, 0xC4] },
        { "mp2 frame, layer II", [0xFF, 0xFD, 0x94, 0x00] },
        { "aac adts", [0xFF, 0xF1, 0x50, 0x80, 0x02, 0x1F, 0xFC] },
        { "wav", [.. "RIFF"u8, 0x24, 0, 0, 0, .. "WAVEfmt "u8] },
        { "aiff", [.. "FORM"u8, 0, 0, 0x10, 0, .. "AIFFCOMM"u8] },
        { "flac", [.. "fLaC"u8, 0x00, 0, 0, 34, 0x10, 0] },
        { "flac, last block", [.. "fLaC"u8, 0x80, 0, 0, 34, 0x10, 0] },
        { "ogg", [.. "OggS"u8, 0, 2, 0, 0] },
        { "midi", [.. "MThd"u8, 0, 0, 0, 6, 0, 1] },
        { "amr", [.. "#!AMR\n"u8, 0x3C] },
        { "amr-wb", [.. "#!AMR-WB\n"u8, 0x24] },
        { "m4a", [0, 0, 0, 0x20, .. "ftypM4A "u8, 0, 0, 0, 0] },
        { "m4b", [0, 0, 0, 0x20, .. "ftypM4B "u8, 0, 0, 0, 0] },
    };

    public static TheoryData<string, byte[]> NotAudio => new()
    {
        { "utf-16 le text (BOM FF FE)", [0xFF, 0xFE, .. Encoding.Unicode.GetBytes($"card {TestCards.Visa}")] },
        { "utf-8 text with BOM", [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes($"card {TestCards.Visa}")] },
        { "jpeg", [0xFF, 0xD8, 0xFF, 0xE0, 0, 0x10] },
        { "mpeg frame, invalid bitrate", [0xFF, 0xFB, 0xF0, 0x64] },
        { "mpeg frame, reserved sample rate", [0xFF, 0xFB, 0x9C, 0x64] },
        { "mpeg frame, reserved version", [0xFF, 0xEB, 0x90, 0x64] },
        { "text starting with ID3", Encoding.ASCII.GetBytes($"ID3 tag list, {TestCards.Visa}") },
        { "text starting with fLaC", Encoding.ASCII.GetBytes($"fLaC notes {TestCards.Visa}") },
        { "text starting with OggS", Encoding.ASCII.GetBytes($"OggS and more {TestCards.Visa}") },
        { "text starting with MThd", Encoding.ASCII.GetBytes($"MThd header {TestCards.Visa}") },
        { "shell script, not amr", Encoding.ASCII.GetBytes("#!/bin/sh\necho hi\n") },
        { "mp4 video", [0, 0, 0, 0x18, .. "ftypisom"u8, 0, 0, 0, 0] },
        { "avi video", [.. "RIFF"u8, 0x24, 0, 0, 0, .. "AVI LIST"u8] },
        { "empty", [] },
    };

    [Theory]
    [MemberData(nameof(Audio))]
    public void Recognizes_audio(string name, byte[] start)
    {
        Assert.True(AudioFormats.IsAudio(start), name);
    }

    [Theory]
    [MemberData(nameof(NotAudio))]
    public void Does_not_mistake_other_files_for_audio(string name, byte[] start)
    {
        Assert.False(AudioFormats.IsAudio(start), name);
    }

    [Theory]
    [MemberData(nameof(Audio))]
    public void Audio_is_neither_image_nor_video(string name, byte[] start)
    {
        Assert.False(ImageFormats.IsImage(start), name);
        Assert.False(VideoFormats.IsVideo(start), name);
    }

    [Fact]
    public void Utf16_text_with_a_byte_order_mark_is_still_scanned()
    {
        using var t = new TempFolder();
        t.WriteBytes("notes.txt", [0xFF, 0xFE, .. Encoding.Unicode.GetBytes($"card {TestCards.Visa}\r\n")]);
        ScanResult r = Run(t);
        Assert.Equal(0, r.AudioSkipped);
        Assert.Equal(1, r.Findings);
    }

    [Fact]
    public void Audio_is_skipped_counted_and_not_listed()
    {
        using var t = new TempFolder();
        // Card-number-like digits inside a recording are not reported: audio isn't scanned in this version.
        t.WriteBytes("call.mp3", [.. "ID3"u8, 3, 0, 0, 0, 0, 0, 0, .. Encoding.ASCII.GetBytes($" {TestCards.Visa} ")]);
        t.WriteBytes("call.mp3.txt", [.. Encoding.ASCII.GetBytes($"not audio {TestCards.Amex}")]);
        ScanResult r = Run(t);

        Assert.Equal(ScanStatus.Complete, r.Status);
        Assert.Equal(1, r.AudioSkipped);
        Assert.Equal(0, r.VideosSkipped);
        Assert.Equal(1, r.FilesScanned);
        Assert.Equal(1, r.Findings);
        List<JsonElement> records = [.. File.ReadAllLines(r.ReportPath).Select(l => JsonElement.Parse(l))];
        Assert.Equal(1, records[^1].GetProperty("audio_skipped").GetInt64());
        Assert.DoesNotContain(records, e => e.GetProperty("type").GetString() == "not_scanned");
    }

    [Fact]
    public void Audio_bytes_are_never_fed_and_the_buffer_is_cleared()
    {
        using var t = new TempFolder();
        string path = t.WriteBytes("a.flac", [.. "fLaC"u8, 0, 0, 0, 34, .. Encoding.ASCII.GetBytes($" {TestCards.Visa} ")]);
        using var scanner = new FileScanner();
        int findings = 0;
        FileScanResult result = scanner.Scan(path, _ => findings++, CancellationToken.None);
        Assert.Equal(MediaKind.Audio, result.Media);
        Assert.Equal(0, findings);
        Assert.True(scanner.Buffer.IndexOfAnyExcept((byte)0) < 0);
    }

    private static ScanResult Run(TempFolder t) => Scanner.Run(new ScanOptions
    {
        Targets = [t.Data],
        BackgroundMode = false,
        OutputRoot = t.Output,
        RunModeOverride = RunMode.StandardUser,
        BackupRightsOverride = false,
    }, null, CancellationToken.None);
}
