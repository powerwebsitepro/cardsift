using System.Text;
using System.Text.Json;

namespace Cardsift.Scanning.Tests;

public class ImageFormatsTests
{
    public static TheoryData<string, byte[]> Images => new()
    {
        { "jpeg", [0xFF, 0xD8, 0xFF, 0xE0, 0, 0x10] },
        { "png", [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0] },
        { "gif87a", [.. "GIF87a"u8, 1, 0] },
        { "gif89a", [.. "GIF89a"u8, 1, 0] },
        { "tiff le", [0x49, 0x49, 0x2A, 0x00, 8, 0, 0, 0] },
        { "tiff be", [0x4D, 0x4D, 0x00, 0x2A, 0, 0, 0, 8] },
        { "webp", [.. "RIFF"u8, 0x24, 0, 0, 0, .. "WEBPVP8 "u8] },
        { "bmp", Bmp(40) },
        { "bmp v5", Bmp(124) },
        { "ico", [0, 0, 1, 0, 1, 0, 16, 16, 0, 0, 1, 0, 32, 0, 0, 0, 0, 0, 22, 0, 0, 0] },
        { "cur", [0, 0, 2, 0, 1, 0, 32, 32, 0, 0, 1, 0, 1, 0, 0, 0, 0, 0, 22, 0, 0, 0] },
        { "heic", [0, 0, 0, 0x18, .. "ftypheic"u8, 0, 0, 0, 0] },
        { "avif", [0, 0, 0, 0x1C, .. "ftypavif"u8, 0, 0, 0, 0] },
        { "canon cr3", [0, 0, 0, 0x18, .. "ftypcrx "u8, 0, 0, 0, 1] },
        { "psd", [.. "8BPS"u8, 0, 1, 0, 0, 0, 0] },
        { "psb", [.. "8BPS"u8, 0, 2, 0, 0, 0, 0] },
        { "jpeg 2000", [0, 0, 0, 0x0C, .. "jP  "u8, 0x0D, 0x0A, 0x87, 0x0A, 0, 0] },
        { "jpeg 2000 codestream", [0xFF, 0x4F, 0xFF, 0x51, 0, 0x2F] },
        { "jpeg xl codestream", [0xFF, 0x0A, 0xFA, 0x7F] },
        { "jpeg xl container", [0, 0, 0, 0x0C, .. "JXL "u8, 0x0D, 0x0A, 0x87, 0x0A, 0, 0] },
        { "jpeg xr", [0x49, 0x49, 0xBC, 0x01, 8, 0, 0, 0] },
        { "olympus orf", [.. "IIRO"u8, 8, 0, 0, 0] },
        { "panasonic rw2", [.. "IIU"u8, 0, 8, 0, 0, 0] },
        { "fujifilm raf", [.. "FUJIFILMCCD-RAW 0201"u8] },
        { "dds texture", [.. "DDS "u8, 0x7C, 0, 0, 0, 7, 0x10] },
        { "openexr", [0x76, 0x2F, 0x31, 0x01, 2, 0] },
        { "icns", [.. "icns"u8, 0, 0, 0x10, 0, .. "ic08"u8] },
    };

    public static TheoryData<string, byte[]> NotImages => new()
    {
        { "text starting with BM", Encoding.ASCII.GetBytes("BMW,4111111111111111,2025-01-01\r\n") },
        { "bmp with bad header size", Bmp(41) },
        { "short bmp", [.. "BM"u8, 0, 0] },
        { "wave audio", [.. "RIFF"u8, 0x24, 0, 0, 0, .. "WAVEfmt "u8] },
        { "mp4 video", [0, 0, 0, 0x18, .. "ftypisom"u8, 0, 0, 0, 0] },
        { "binary starting 00 00 01 00 with no images", [0, 0, 1, 0, 0, 0, 16, 16, 0, 0, 1, 0, 32, 0, 0, 0, 0, 0, 22, 0, 0, 0] },
        { "ico-like with bad entry", [0, 0, 1, 0, 1, 0, 16, 16, 0, 7, 1, 0, 32, 0, 0, 0, 0, 0, 22, 0, 0, 0] },
        { "short ico", [0, 0, 1, 0, 1, 0] },
        { "zip", [.. "PK"u8, 3, 4, 0, 0] },
        { "jpeg prefix only", [0xFF, 0xD8] },
        { "text starting with 8BPS", Encoding.ASCII.GetBytes($"8BPS order, {TestCards.Visa}") },
        { "text starting with DDS", Encoding.ASCII.GetBytes($"DDS |{TestCards.Visa}") },
        { "text starting with icns", Encoding.ASCII.GetBytes($"icns are small, {TestCards.Visa}") },
        { "text starting with FUJIFILM", Encoding.ASCII.GetBytes($"FUJIFILM receipt {TestCards.Visa}") },
        { "utf-16 le text (BOM FF FE)", [0xFF, 0xFE, .. Encoding.Unicode.GetBytes($"card {TestCards.Visa}")] },
        { "empty", [] },
    };

    private static byte[] Bmp(uint headerSize)
    {
        var b = new byte[54];
        "BM"u8.CopyTo(b);
        BitConverter.GetBytes(54u).CopyTo(b, 2);
        BitConverter.GetBytes(54u).CopyTo(b, 10);
        BitConverter.GetBytes(headerSize).CopyTo(b, 14);
        return b;
    }

    [Theory]
    [MemberData(nameof(Images))]
    public void Recognizes_images(string name, byte[] start)
    {
        Assert.True(ImageFormats.IsImage(start), name);
    }

    [Theory]
    [MemberData(nameof(NotImages))]
    public void Does_not_mistake_other_files_for_images(string name, byte[] start)
    {
        Assert.False(ImageFormats.IsImage(start), name);
    }

    [Fact]
    public void Bmp_with_nonzero_reserved_bytes_is_not_an_image()
    {
        byte[] b = Bmp(40);
        b[7] = 1;
        Assert.False(ImageFormats.IsImage(b));
    }

    [Fact]
    public void Image_is_skipped_counted_and_not_listed()
    {
        using var t = new TempFolder();
        // Card-number-like digits inside an image are not reported: images aren't scanned in this version.
        t.WriteBytes("photo.png", [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, .. Encoding.ASCII.GetBytes($" {TestCards.Visa} ")]);
        t.WriteBytes("photo.jpg.txt", [.. Encoding.ASCII.GetBytes($"not an image {TestCards.Amex}")]);
        ScanResult r = Scanner.Run(new ScanOptions
        {
            Targets = [t.Data],
            BackgroundMode = false,
            OutputRoot = t.Output,
            RunModeOverride = RunMode.StandardUser,
            BackupRightsOverride = false,
        }, null, CancellationToken.None);

        Assert.Equal(ScanStatus.Complete, r.Status);
        Assert.Equal(1, r.ImagesSkipped);
        Assert.Equal(1, r.FilesScanned);
        Assert.Equal(1, r.Findings);
        List<JsonElement> records = [.. File.ReadAllLines(r.ReportPath).Select(l => JsonElement.Parse(l))];
        Assert.Equal(1, records[^1].GetProperty("images_skipped").GetInt64());
        Assert.DoesNotContain(records, e => e.GetProperty("type").GetString() == "not_scanned");
        Assert.Equal(new FileInfo(Path.Join(t.Data, "photo.jpg.txt")).Length, r.BytesScanned);
    }

    [Fact]
    public void Image_bytes_are_never_fed_and_the_buffer_is_cleared()
    {
        using var t = new TempFolder();
        string path = t.WriteBytes("a.gif", [.. "GIF89a"u8, .. Encoding.ASCII.GetBytes($" {TestCards.Visa} ")]);
        using var scanner = new FileScanner();
        int findings = 0;
        FileScanResult result = scanner.Scan(path, _ => findings++, CancellationToken.None);
        Assert.Equal(MediaKind.Image, result.Media);
        Assert.Equal(0, findings);
        Assert.True(scanner.Buffer.IndexOfAnyExcept((byte)0) < 0);
    }
}
