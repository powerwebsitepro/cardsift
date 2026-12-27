using System.Text;
using Cardsift.Pdf.Tests;
using static Cardsift.Pdf.Tests.PdfBuilder;

namespace Cardsift.Scanning.Tests;

/// <summary>PDFs whose streams are in LZW or ASCII85, or in ASCII85 around LZW or Flate.</summary>
public class PdfFiltersTests
{
    private const string LzwFilter = "/LZWDecode";
    private const string Ascii85Filter = "/ASCII85Decode";
    private const string Ascii85Lzw = "[/ASCII85Decode /LZWDecode]";
    private const string Ascii85Flate = "[/ASCII85Decode /FlateDecode]";

    private static byte[] Encode(string filter, byte[] data) => filter switch
    {
        LzwFilter => Lzw(data),
        Ascii85Filter => Ascii85(data),
        Ascii85Lzw => Ascii85(Lzw(data)),
        Ascii85Flate => Ascii85(Flate(data)),
        _ => throw new ArgumentException(filter),
    };

    private static readonly string Page = $"BT /F1 12 Tf 72 720 Td (Card: {TestCards.GeneratedVisa}) Tj ET";

    /// <summary>A one-page PDF whose content is already encoded as <paramref name="filter"/> says.</summary>
    private static byte[] OnePage(byte[] encoded, string filter, Action<PdfBuilder>? more = null)
    {
        var b = new PdfBuilder();
        b.Helvetica();
        int c = b.AddStream("", encoded, filter);
        more?.Invoke(b);
        return b.Build(b.Pages("<</Font <</F1 1 0 R>>>>", c));
    }

    private static List<FileEvent> Events(byte[] pdf, out FileScanResult result, Func<FileScanner>? create = null)
    {
        using var t = new TempFolder();
        string path = t.WriteBytes("doc.pdf", pdf);
        using FileScanner scanner = create?.Invoke() ?? new FileScanner();
        var events = new List<FileEvent>();
        result = scanner.ScanEvents(path, events.Add, CancellationToken.None);
        Assert.True(scanner.Buffer.IndexOfAnyExcept((byte)0) < 0, "locked memory not cleared");
        return events;
    }

    [Theory]
    [InlineData(LzwFilter)]
    [InlineData(Ascii85Filter)]
    [InlineData(Ascii85Lzw)]
    [InlineData(Ascii85Flate)]
    public void Page_is_read(string filter)
    {
        List<FileEvent> events = Events(OnePage(Encode(filter, Latin1(Page)), filter), out FileScanResult result);
        FileEvent e = Assert.Single(events);
        Assert.NotNull(e.Finding);
        Assert.Equal("page 1", e.Entry);
        Assert.Equal(1, result.PdfPages);
    }

    [Fact]
    public void Page_in_lzw_without_early_change_is_read()
    {
        // Long enough for the codes to get longer, where the two kinds differ.
        string content = string.Concat(Enumerable.Range(0, 2000).Select(i => $"BT ({i * 7919 % 1009}) Tj ET\n")) + Page;
        byte[] encoded = Lzw(Latin1(content), early: 0);
        foreach (string dict in new[] { "/DecodeParms <</EarlyChange 0>>", "/DecodeParms [<</EarlyChange 0>>]" })
        {
            var b = new PdfBuilder();
            b.Helvetica();
            int c = b.AddStream(dict, encoded, LzwFilter);
            Assert.NotNull(Assert.Single(Events(b.Build(b.Pages("<</Font <</F1 1 0 R>>>>", c)), out _)).Finding);
        }
    }

    [Fact]
    public void Page_in_ascii85_around_deflate_without_a_zlib_header_is_read()
    {
        using var memory = new MemoryStream();
        using (var d = new System.IO.Compression.DeflateStream(memory, System.IO.Compression.CompressionLevel.Optimal, leaveOpen: true))
        {
            d.Write(Latin1(Page));
        }

        byte[] encoded = Ascii85(memory.ToArray());
        Assert.Equal("page 1", Assert.Single(Events(OnePage(encoded, Ascii85Flate), out _)).Entry);

        // Read in the third pass, which looks at the first bytes instead of trying both.
        int attached = 0;
        byte[] pdf = OnePage(Latin1("~>"), Ascii85Filter, b => attached = b.AddStream("/Type /EmbeddedFile", encoded, Ascii85Flate));
        FileEvent e = Assert.Single(Events(pdf, out _));
        Assert.NotNull(e.Finding);
        Assert.Equal($"object {attached}", e.Entry);
    }

    public static TheoryData<string, string, int> Boundaries()
    {
        var data = new TheoryData<string, string, int>();
        foreach (string filter in new[] { LzwFilter, Ascii85Filter, Ascii85Lzw, Ascii85Flate })
        {
            foreach (string encoding in new[] { "utf-8", "utf-16LE", "utf-16BE" })
            {
                foreach (int boundary in new[] { 4096, 64 << 10, 128 << 10 }) // a read, and blocks passed to the detector
                {
                    data.Add(filter, encoding, boundary);
                }
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Boundaries))]
    public void Number_across_a_boundary_is_found_at_its_offset(string filter, string encoding, int boundary)
    {
        Encoding e = Encoding.GetEncoding(encoding);
        int unit = e.GetByteCount("1");
        int start = boundary - (8 * unit);
        string before = string.Concat(Enumerable.Range(0, (start / unit / 5) + 1).Select(i => $"{(char)('a' + (i * 7 % 26))}{(char)('a' + (i % 23))}xy "))[..((start / unit) - 1)];
        byte[] text = e.GetBytes($"{before} {TestCards.GeneratedVisa} {new string('x', 3000)}");
        int attached = 0;
        byte[] pdf = OnePage(Latin1("~>"), Ascii85Filter, b => attached = b.AddStream("/Type /EmbeddedFile", Encode(filter, text), filter));

        FileEvent found = Assert.Single(Events(pdf, out _));
        Assert.Equal($"object {attached}", found.Entry);
        Assert.Equal(start, found.Finding!.ByteOffset);
    }

    [Theory]
    [InlineData(LzwFilter)]
    [InlineData(Ascii85Filter)]
    [InlineData(Ascii85Lzw)]
    [InlineData(Ascii85Flate)]
    public void Object_stream_is_read(string filter)
    {
        // The page itself is in the object stream, so without it there's nothing to read.
        string page = "<</Type /Page /Contents 2 0 R /Resources <</Font <</F1 1 0 R>>>>>>";
        var b = new PdfBuilder();
        b.Helvetica();
        b.AddStream("", Latin1(Page));
        b.AddStream("/Type /ObjStm /N 1 /First 5", Encode(filter, Latin1("90 0 " + page)), filter);
        byte[] pdf = b.Build(b.Add("<</Type /Catalog /Pages 90 0 R>>"));
        Assert.Equal("page 1", Assert.Single(Events(pdf, out _)).Entry);
    }

    [Theory]
    [InlineData(LzwFilter)]
    [InlineData(Ascii85Filter)]
    [InlineData(Ascii85Lzw)]
    [InlineData(Ascii85Flate)]
    public void Font_map_is_read(string filter)
    {
        string text = $"Card {TestCards.GeneratedVisa}";
        var b = new PdfBuilder();
        int font = b.ChromeStyleFont(new string([.. text.Distinct()]), map => b.AddStream("", Encode(filter, map), filter));
        int content = b.AddStream("", ChromeStyleContent(text));
        Assert.Equal("page 1", Assert.Single(Events(b.Build(b.Pages($"<</Font <</F4 {font} 0 R>>>>", content)), out _)).Entry);
    }

    [Theory]
    [InlineData(LzwFilter)]
    [InlineData(Ascii85Filter)]
    [InlineData(Ascii85Lzw)]
    public void Text_before_the_damage_is_read(string filter)
    {
        // Random letters keep LZW codes short of the last ones in the table, so 0xFF bytes hold a code not in it yet.
        var random = new Random(3);
        string content = Page + "\n" + string.Concat(Enumerable.Range(0, 300).Select(_ => (char)random.Next('a', 'z')));
        byte[] damage = filter == LzwFilter ? [0xFF, 0xFF, 0xFF, 0xFF] : Latin1("{{{{");
        byte[] good = Encode(filter, Latin1(content));
        List<FileEvent> events = Events(OnePage([.. good.AsSpan(0, good.Length - 20), .. damage], filter), out _);
        Assert.Equal("page 1", Assert.Single(events, e => e.Finding is not null).Entry);
        FileEvent listed = Assert.Single(events, e => e.Finding is null);
        Assert.Equal(NotScannedReason.Damaged, listed.Reason);
        Assert.Equal("page 1", listed.Entry);
    }

    [Theory]
    [InlineData("[/LZWDecode /ASCII85Decode]")]
    [InlineData("[/ASCII85Decode /RunLengthDecode]")]
    [InlineData("/RunLengthDecode")]
    public void Page_in_another_filter_or_chain_is_listed(string filter)
    {
        FileEvent e = Assert.Single(Events(OnePage(Latin1(Page), filter), out FileScanResult result));
        Assert.Equal(NotScannedReason.UnsupportedCompression, e.Reason);
        Assert.Equal(0, result.PdfPages);
    }

    [Theory]
    [InlineData(LzwFilter)]
    [InlineData(Ascii85Lzw)]
    [InlineData(Ascii85Flate)]
    public void Expansion_limit_stops_a_bomb(string filter)
    {
        byte[] pdf = OnePage(Encode(filter, Latin1("BT ET " + new string(' ', 400_000))), filter);
        List<FileEvent> events = Events(pdf, out _, () => new FileScanner { ExpansionLimit = 2 });
        Assert.Equal(NotScannedReason.ArchiveTooLarge, Assert.Single(events).Reason);
    }

    [Fact]
    public void Randomly_damaged_streams_never_stop_the_scan()
    {
        var random = new Random(11);
        byte[] pdf = [];
        using var scanner = new FileScanner(_ => new MemoryStream(pdf));
        for (int i = 0; i < 2000; i++)
        {
            string filter = new[] { LzwFilter, Ascii85Filter, Ascii85Lzw, Ascii85Flate }[i % 4];
            byte[] encoded = Encode(filter, Latin1(Page + new string(' ', i % 50) + Page));
            for (int k = 0; k <= i % 3; k++)
            {
                encoded[random.Next(encoded.Length)] = (byte)random.Next(256);
            }

            pdf = OnePage(encoded, filter);
            FileScanResult result = scanner.ScanEvents("doc.pdf", _ => { }, CancellationToken.None);
            Assert.Equal(FileOutcome.Scanned, result.Outcome);
            Assert.True(scanner.Buffer.IndexOfAnyExcept((byte)0) < 0, $"locked memory not cleared after case {i}");
        }
    }
}
