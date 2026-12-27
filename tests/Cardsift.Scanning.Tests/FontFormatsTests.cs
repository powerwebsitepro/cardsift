using System.Buffers.Binary;
using System.Text;
using System.Text.Json;

namespace Cardsift.Scanning.Tests;

public class FontFormatsTests
{
    // A table directory that agrees with itself: numTables, searchRange, entrySelector, rangeShift.
    private static byte[] Sfnt(ReadOnlySpan<byte> tag, ushort tables)
    {
        var b = new byte[16];
        tag.CopyTo(b);
        int log2 = 31 - int.LeadingZeroCount(tables);
        int range = (1 << log2) * 16;
        BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(4), tables);
        BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(6), (ushort)range);
        BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(8), (ushort)log2);
        BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(10), (ushort)((tables * 16) - range));
        return b;
    }

    private static byte[] Eot(uint version)
    {
        var b = new byte[40];
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(8), version);
        b[34] = 0x4C;
        b[35] = 0x50;
        return b;
    }

    public static TheoryData<string, byte[]> Fonts => new()
    {
        { "truetype", Sfnt([0, 1, 0, 0], 15) },
        { "truetype, 1 table", Sfnt([0, 1, 0, 0], 1) },
        { "truetype with wrong search fields (as in corbel.ttf)", [0, 1, 0, 0, 0, 0x14, 1, 0, 0, 4, 0, 0x30, 0, 0, 0, 0] },
        { "opentype cff", Sfnt("OTTO"u8, 12) },
        { "apple truetype", Sfnt("true"u8, 16) },
        { "collection v1", [.. "ttcf"u8, 0, 1, 0, 0, 0, 0, 0, 4] },
        { "collection v2", [.. "ttcf"u8, 0, 2, 0, 0, 0, 0, 0, 2] },
        { "woff", [.. "wOFF"u8, 0, 1, 0, 0, 0, 0, 0x40, 0] },
        { "woff2 cff", [.. "wOF2"u8, .. "OTTO"u8, 0, 0, 0x40, 0] },
        { "eot", Eot(0x00020001) },
        { "type 1 pfb", [0x80, 0x01, 0x10, 0x18, 0, 0, .. "%!PS-AdobeFont-1.0: X"u8] },
    };

    public static TheoryData<string, byte[]> NotFonts => new()
    {
        { "truetype tag, entrySelector disagrees", [0, 1, 0, 0, 0, 15, 0, 0x80, 0, 5, 0, 0x70, 0, 0, 0, 0] },
        { "truetype tag, 256 tables", [0, 1, 0, 0, 1, 0, 0x10, 0, 0, 8, 0, 0, 0, 0, 0, 0] },
        { "truetype tag, no tables", Sfnt([0, 1, 0, 0], 0) },
        { "text starting with OTTO", Encoding.ASCII.GetBytes($"OTTO GmbH, {TestCards.Visa}") },
        { "text starting with true", Encoding.ASCII.GetBytes($"true,{TestCards.Visa},false") },
        { "text starting with ttcf", Encoding.ASCII.GetBytes($"ttcf {TestCards.Visa}") },
        { "text starting with wOFF", Encoding.ASCII.GetBytes($"wOFF the record {TestCards.Visa}") },
        { "eot marker, unknown version", Eot(0x00030000) },
        { "pfb marker without a font header", [0x80, 0x01, 0x10, 0x18, 0, 0, .. "hello world, not a font"u8] },
        { "utf-16 le text (BOM FF FE)", [0xFF, 0xFE, .. Encoding.Unicode.GetBytes($"card {TestCards.Visa}")] },
        { "zip", [.. "PK"u8, 3, 4, 0, 0, 0, 0, 0, 0, 0, 0] },
        { "empty", [] },
    };

    [Theory]
    [MemberData(nameof(Fonts))]
    public void Recognizes_fonts(string name, byte[] start)
    {
        Assert.True(FontFormats.IsFont(start), name);
    }

    [Theory]
    [MemberData(nameof(NotFonts))]
    public void Does_not_mistake_other_files_for_fonts(string name, byte[] start)
    {
        Assert.False(FontFormats.IsFont(start), name);
    }

    [Fact]
    public void Recognizes_the_fonts_installed_with_windows()
    {
        string fonts = Environment.GetFolderPath(Environment.SpecialFolder.Fonts);
        string[] files = Directory.Exists(fonts)
            ? [.. Directory.EnumerateFiles(fonts).Where(f => Path.GetExtension(f).ToUpperInvariant() is ".TTF" or ".OTF" or ".TTC")]
            : [];
        if (files.Length == 0)
        {
            return; // no fonts folder on this machine
        }

        var buffer = new byte[64];
        Assert.All(files, f =>
        {
            int n;
            using (FileStream stream = File.OpenRead(f))
            {
                n = stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
            }

            Assert.True(FontFormats.IsFont(buffer.AsSpan(0, n)), Path.GetFileName(f));
        });
    }

    [Fact]
    public void Font_is_skipped_counted_and_not_listed()
    {
        using var t = new TempFolder();
        t.WriteBytes("glyphs.ttf", [.. Sfnt([0, 1, 0, 0], 15), .. Encoding.ASCII.GetBytes($" {TestCards.Visa} ")]);
        t.WriteBytes("glyphs.ttf.txt", [.. Encoding.ASCII.GetBytes($"not a font {TestCards.Amex}")]);
        ScanResult r = Scanner.Run(new ScanOptions
        {
            Targets = [t.Data],
            BackgroundMode = false,
            OutputRoot = t.Output,
            RunModeOverride = RunMode.StandardUser,
            BackupRightsOverride = false,
        }, null, CancellationToken.None);

        Assert.Equal(ScanStatus.Complete, r.Status);
        Assert.Equal(1, r.FontsSkipped);
        Assert.Equal(1, r.FilesScanned);
        Assert.Equal(1, r.Findings);
        List<JsonElement> records = [.. File.ReadAllLines(r.ReportPath).Select(l => JsonElement.Parse(l))];
        Assert.Equal(1, records[^1].GetProperty("fonts_skipped").GetInt64());
        Assert.DoesNotContain(records, e => e.GetProperty("type").GetString() == "not_scanned");
    }

    [Fact]
    public void Font_bytes_are_never_fed_and_the_buffer_is_cleared()
    {
        using var t = new TempFolder();
        string path = t.WriteBytes("a.otf", [.. Sfnt("OTTO"u8, 12), .. Encoding.ASCII.GetBytes($" {TestCards.Visa} ")]);
        using var scanner = new FileScanner();
        int findings = 0;
        FileScanResult result = scanner.Scan(path, _ => findings++, CancellationToken.None);
        Assert.Equal(MediaKind.Font, result.Media);
        Assert.Equal(0, findings);
        Assert.True(scanner.Buffer.IndexOfAnyExcept((byte)0) < 0);
    }
}
