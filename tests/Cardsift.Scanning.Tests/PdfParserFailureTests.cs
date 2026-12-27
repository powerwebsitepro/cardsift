using System.IO.Compression;
using System.Text.Json;
using Cardsift.Pdf.Tests;
using static Cardsift.Pdf.Tests.PdfBuilder;

namespace Cardsift.Scanning.Tests;

/// <summary>
/// A bug in the PDF reader costs one PDF, whether it shows while the PDF is loaded or while it's read: the PDF is listed
/// as damaged, the exception is logged, and the rest of the ZIP it's in is still read. See PdfScan in FileScanner.Pdf.cs.
/// </summary>
public class PdfParserFailureTests
{
    // Decoded content starts in a buffer of this size. Only the content the tests make fail needs a larger one.
    private const int FirstBuffer = 64 << 10;

    private static readonly string Padding = new(' ', 2 * FirstBuffer);

    /// <summary>A scanner whose PDF reader fails on decoded content of more than <see cref="FirstBuffer"/> bytes.</summary>
    private static FileScanner Failing(Func<string, Stream> open, string message = "boom") => new(open)
    {
        CreateLockedBuffer = size => size > FirstBuffer ? throw new InvalidOperationException(message) : LockedBuffer.TryCreate(size),
    };

    private static byte[] Zip(params (string Name, byte[] Data)[] entries)
    {
        using var memory = new MemoryStream();
        using (var archive = new ZipArchive(memory, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach ((string name, byte[] data) in entries)
            {
                using Stream s = archive.CreateEntry(name).Open();
                s.Write(data);
            }
        }

        return memory.ToArray();
    }

    /// <summary><paramref name="pdf"/> as a.pdf, and a text file with a number after it.</summary>
    private static byte[] ZipWith(byte[] pdf) => Zip(("a.pdf", pdf), ("after.txt", Latin1($"card {TestCards.GeneratedMastercard}\n")));

    /// <summary>Two pages with a number each; <see cref="Failing"/> fails on the second.</summary>
    private static byte[] FailsOnPage2()
    {
        var b = new PdfBuilder();
        int font = b.Helvetica();
        int first = b.AddStream("", Latin1($"BT /F1 12 Tf 72 720 Td ({TestCards.GeneratedVisa}) Tj ET"));
        int second = b.AddStream("", Latin1($"BT /F1 12 Tf 72 720 Td ({TestCards.GeneratedMastercard}) Tj ET{Padding}"));
        return b.Build(b.Pages($"<</Font <</F1 {font} 0 R>>>>", first, second));
    }

    /// <summary>A form field with a number, uncompressed, and an object stream that <see cref="Failing"/> fails on.</summary>
    private static byte[] FailsWhileLoading()
    {
        var b = new PdfBuilder();
        b.Add($"<</FT /Tx /V ({TestCards.GeneratedVisa})>>");
        b.AddStream("/Type /ObjStm /N 1 /First 5", Latin1("90 0 <</A 1>>" + Padding));
        return b.Build(b.Pages("<<>>"));
    }

    private static List<FileEvent> Scan(byte[] file, out FileScanResult result)
    {
        using FileScanner scanner = Failing(_ => new MemoryStream(file, writable: false));
        var events = new List<FileEvent>();
        result = scanner.ScanEvents("a", events.Add, CancellationToken.None);
        Assert.True(scanner.Buffer.IndexOfAnyExcept((byte)0) < 0, "read buffer not cleared");
        return events;
    }

    private static void AssertFailed(FileEvent e, string? entry)
    {
        Assert.Null(e.Finding);
        Assert.Equal(NotScannedReason.Damaged, e.Reason);
        Assert.Equal(entry, e.Entry);
        Assert.Equal("boom", Assert.IsType<InvalidOperationException>(e.Error).Message);
    }

    [Fact]
    public void Failure_on_a_page_stops_that_pdf_but_not_the_zip()
    {
        List<FileEvent> events = Scan(ZipWith(FailsOnPage2()), out FileScanResult result);

        Assert.Equal(["a.pdf > page 1", "a.pdf", "after.txt"], events.Select(e => e.Entry));
        Assert.NotNull(events[0].Finding);
        AssertFailed(events[1], "a.pdf");
        Assert.NotNull(events[2].Finding);
        Assert.Equal(FileOutcome.Scanned, result.Outcome);
        Assert.Equal(2, result.ArchiveEntries);
        Assert.Equal(1, result.PdfsInside);
        Assert.Equal(1, result.PdfPages);
    }

    [Fact]
    public void Failure_on_a_page_of_a_pdf_on_disk_is_listed_the_same_way()
    {
        List<FileEvent> events = Scan(FailsOnPage2(), out FileScanResult result);

        Assert.Equal(["page 1", null], events.Select(e => e.Entry));
        AssertFailed(events[1], null);
        Assert.Equal(FileOutcome.Scanned, result.Outcome);
        Assert.True(result.IsPdf);
        Assert.Equal(1, result.PdfPages);
    }

    [Fact]
    public void Failure_on_another_stream_stops_that_pdf_but_not_the_zip()
    {
        var b = new PdfBuilder();
        int attached = b.AddStream("/Type /EmbeddedFile", Latin1($"card {TestCards.GeneratedVisa}\n"));
        byte[] zip = ZipWith(b.Build(b.Pages("<<>>")));
        using var scanner = new FileScanner(_ => new MemoryStream(zip, writable: false));
        var events = new List<FileEvent>();
        FileScanResult result = scanner.ScanEvents("a.zip",
            e =>
            {
                if (e.Entry == $"a.pdf > object {attached}")
                {
                    throw new InvalidOperationException("boom"); // stands in for a bug while the stream is read
                }

                events.Add(e);
            },
            CancellationToken.None);

        Assert.Equal(["a.pdf", "after.txt"], events.Select(e => e.Entry));
        AssertFailed(events[0], "a.pdf");
        Assert.NotNull(events[1].Finding);
        Assert.Equal(FileOutcome.Scanned, result.Outcome);
        Assert.True(scanner.Buffer.IndexOfAnyExcept((byte)0) < 0, "read buffer not cleared");
    }

    [Fact]
    public void Failure_while_loading_keeps_its_exception_and_the_pdf_is_read_raw()
    {
        List<FileEvent> events = Scan(ZipWith(FailsWhileLoading()), out FileScanResult result);

        Assert.Equal(["a.pdf", "a.pdf", "after.txt"], events.Select(e => e.Entry));
        Assert.NotNull(events[0].Finding);
        AssertFailed(events[1], "a.pdf");
        Assert.NotNull(events[2].Finding);
        Assert.Equal(FileOutcome.Scanned, result.Outcome);
        Assert.Equal(0, result.PdfsInside);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void Failure_is_logged_redacted_and_doesnt_make_the_scan_incomplete(bool loading, bool inZip)
    {
        byte[] pdf = loading ? FailsWhileLoading() : FailsOnPage2();
        using var t = new TempFolder();
        string path = t.WriteBytes(inZip ? "a.zip" : "a.pdf", inZip ? ZipWith(pdf) : pdf);
        ScanResult r = Scanner.Run(new ScanOptions
        {
            Targets = [t.Data],
            BackgroundMode = false,
            OutputRoot = t.Output,
            RunModeOverride = RunMode.StandardUser,
            BackupRightsOverride = false,
            CreateScannerOverride = () => Failing(File.OpenRead, $"near {TestCards.GeneratedVisa}"),
        }, null, CancellationToken.None);

        Assert.Equal(ScanStatus.Complete, r.Status);
        Assert.Equal(0, r.ScanErrors);
        Assert.Equal(1, r.NotScanned);
        JsonElement listed = Assert.Single(File.ReadAllLines(r.ReportPath).Select(l => JsonElement.Parse(l)),
            e => e.GetProperty("type").GetString() == "not_scanned");
        Assert.Equal("damaged", listed.GetProperty("reason").GetString());

        string log = File.ReadAllText(r.LogPath);
        Assert.Contains($"PDF reader failed on {path}{(inZip ? " > a.pdf" : "")}: {typeof(InvalidOperationException).FullName}: near ",
            log, StringComparison.Ordinal);
        Assert.Contains(nameof(FileScanner), log, StringComparison.Ordinal); // where it failed
        Assert.DoesNotContain(TestCards.GeneratedVisa, log, StringComparison.Ordinal);
    }

    [Fact]
    public void Pdf_with_a_damaged_page_logs_nothing()
    {
        byte[] content = Flate(Latin1(string.Concat(Enumerable.Range(0, 3000).Select(i => $"BT ({i * 7919 % 1009}) Tj ET\n"))));
        content.AsSpan(content.Length / 2, 8).Fill(0xFF);
        var b = new PdfBuilder();
        int page = b.AddStream("/Filter /FlateDecode", content, filter: null);
        List<FileEvent> events = Scan(b.Build(b.Pages("<<>>", page)), out _);

        FileEvent listed = Assert.Single(events);
        Assert.Equal(NotScannedReason.Damaged, listed.Reason);
        Assert.Null(listed.Error);
    }
}
