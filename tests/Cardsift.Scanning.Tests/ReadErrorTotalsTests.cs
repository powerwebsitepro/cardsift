using System.IO.Compression;
using System.Text;
using Cardsift.Pdf.Tests;
using static Cardsift.Pdf.Tests.PdfBuilder;

namespace Cardsift.Scanning.Tests;

/// <summary>
/// The totals of a ZIP, gzip or PDF file that can't be read to its end: what was scanned before the error still counts,
/// like the findings in it. See Failed in FileScanner.cs.
/// </summary>
public class ReadErrorTotalsTests
{
    private const int EntrySize = 10_000;
    private const int GoodEntries = 40;

    // How much of the entry with the bad sector can be read.
    private const int GoodPart = 4096;

    /// <summary>A ZIP of 50 uncompressed entries with a number each, and where the data of the 41st starts.</summary>
    private static byte[] FiftyEntries(out int entry41)
    {
        using var memory = new MemoryStream();
        using (var archive = new ZipArchive(memory, ZipArchiveMode.Create, leaveOpen: true))
        {
            for (int i = 1; i <= 50; i++)
            {
                using Stream s = archive.CreateEntry($"{i}.txt", CompressionLevel.NoCompression).Open();
                s.Write(Encoding.ASCII.GetBytes($"entry {i:00} card {TestCards.GeneratedVisa}\n".PadRight(EntrySize, '.')));
            }
        }

        byte[] zip = memory.ToArray();
        entry41 = zip.AsSpan().IndexOf("entry 41 "u8);
        return zip;
    }

    private static List<FileEvent> Scan(FileScanner scanner, string path, out FileScanResult result)
    {
        var events = new List<FileEvent>();
        result = scanner.ScanEvents(path, events.Add, CancellationToken.None);
        Assert.True(scanner.Buffer.IndexOfAnyExcept((byte)0) < 0, "read buffer not cleared");
        return events;
    }

    private static void AssertReadError(FileScanResult result)
    {
        Assert.Equal(FileOutcome.NotScanned, result.Outcome);
        Assert.Equal(NotScannedReason.ReadError, result.Reason);
    }

    [Fact]
    public void Entries_of_a_zip_read_before_a_bad_sector_are_counted()
    {
        byte[] zip = FiftyEntries(out int entry41);
        using var scanner = new FileScanner(_ => new BadSectorStream(zip, entry41 + GoodPart));
        List<FileEvent> events = Scan(scanner, "a.zip", out FileScanResult result);

        AssertReadError(result);
        Assert.Equal(GoodEntries + 1, events.Count(e => e.Finding is not null)); // the 41st entry's is before the bad sector
        Assert.True(result.IsOpenedArchive);
        Assert.Equal(GoodEntries, result.ArchiveEntries);
        Assert.Equal((GoodEntries * EntrySize) + GoodPart, result.Bytes);
    }

    [Fact]
    public void Summary_counts_what_was_read_of_a_zip_with_a_bad_sector()
    {
        byte[] zip = FiftyEntries(out int entry41);
        using var t = new TempFolder();
        t.WriteBytes("a.zip", zip);
        ScanResult r = Scanner.Run(new ScanOptions
        {
            Targets = [t.Data],
            BackgroundMode = false,
            OutputRoot = t.Output,
            RunModeOverride = RunMode.StandardUser,
            BackupRightsOverride = false,
            OpenFileOverride = _ => new BadSectorStream(zip, entry41 + GoodPart),
        }, null, CancellationToken.None);

        Assert.Equal(ScanStatus.Complete, r.Status);
        Assert.Equal(GoodEntries + 1, r.Findings);
        Assert.Equal((GoodEntries * EntrySize) + GoodPart, r.BytesScanned);
        Assert.Equal(1, r.ArchivesOpened);
        Assert.Equal(GoodEntries, r.ArchiveEntriesScanned);
        Assert.Equal(1, r.NotScanned);
        Assert.Equal(0, r.FilesScanned);
    }

    [Fact]
    public void Part_of_a_gzip_read_before_a_bad_sector_is_counted()
    {
        // Random hex doesn't compress to almost nothing, so there's a lot of it on each side of the bad sector.
        byte[] text = Encoding.ASCII.GetBytes($"card {TestCards.GeneratedVisa} \n"
            + Convert.ToHexString(Enumerable.Range(0, 100_000).Select(i => (byte)((i * 7919) >> 3)).ToArray()).Replace('0', 'x'));
        using var memory = new MemoryStream();
        using (var z = new GZipStream(memory, CompressionLevel.Optimal, leaveOpen: true))
        {
            z.Write(text);
        }

        byte[] gzip = memory.ToArray();
        using var scanner = new FileScanner(_ => new BadSectorStream(gzip, gzip.Length / 2));
        List<FileEvent> events = Scan(scanner, "a.gz", out FileScanResult result);

        AssertReadError(result);
        Assert.Contains(events, e => e.Finding is { ByteOffset: 5 });
        Assert.True(result.IsOpenedArchive);
        Assert.Equal(0, result.ArchiveEntries); // not read to its end
        Assert.InRange(result.Bytes, text.Length / 4, text.Length - 1);
    }

    [Fact]
    public void Zip_whose_directory_cant_be_read_is_not_counted_as_opened()
    {
        // A directory of more than a few KB: .NET reports a read error in the last few as damaged data.
        using var memory = new MemoryStream();
        using (var archive = new ZipArchive(memory, ZipArchiveMode.Create, leaveOpen: true))
        {
            for (int i = 1; i <= 500; i++)
            {
                using Stream s = archive.CreateEntry($"{i}.txt", CompressionLevel.NoCompression).Open();
                s.Write("text"u8);
            }
        }

        byte[] zip = memory.ToArray();
        using var scanner = new FileScanner(_ => new BadSectorStream(zip, zip.AsSpan().IndexOf("PK\u0001\u0002"u8)));
        Assert.Empty(Scan(scanner, "a.zip", out FileScanResult result));

        AssertReadError(result);
        Assert.False(result.IsOpenedArchive);
        Assert.Equal(0, result.Bytes);
    }

    [Fact]
    public void Totals_of_one_file_never_count_for_the_next()
    {
        byte[] zip = FiftyEntries(out int entry41);
        byte[] pdf = TwoPages();
        byte[] text = new byte[FileScanner.BufferSize + 1000];
        text.AsSpan().Fill((byte)'.');
        using var scanner = new FileScanner(path => path switch
        {
            "a.zip" => new BadSectorStream(zip, entry41),
            "a.pdf" => new MemoryStream(pdf, writable: false),
            _ => new BadSectorStream(text, FileScanner.BufferSize),
        });

        foreach (string before in new[] { "a.zip", "a.pdf" })
        {
            Scan(scanner, before, out _);
            Scan(scanner, "a.txt", out FileScanResult result);
            AssertReadError(result);
            Assert.Equal(new FileScanResult(FileOutcome.NotScanned, FileScanner.BufferSize, NotScannedReason.ReadError), result);
        }
    }

    private static byte[] TwoPages()
    {
        var b = new PdfBuilder();
        int font = b.Helvetica();
        int first = b.AddStream("", Latin1($"BT /F1 12 Tf 72 720 Td ({TestCards.GeneratedVisa}) Tj ET"));
        int second = b.AddStream("", Latin1($"BT /F1 12 Tf 72 720 Td ({TestCards.GeneratedMastercard}) Tj ET"));
        return b.Build(b.Pages($"<</Font <</F1 {font} 0 R>>>>", first, second));
    }

    [Fact]
    public void Pdf_with_a_bad_sector_has_nothing_to_count()
    {
        // A PDF on disk is read whole before any of it is scanned.
        byte[] pdf = TwoPages();
        using var scanner = new FileScanner(_ => new BadSectorStream(pdf, pdf.Length / 2));
        Assert.Empty(Scan(scanner, "a.pdf", out FileScanResult result));

        AssertReadError(result);
        Assert.False(result.IsPdf);
        Assert.Equal(0, result.Bytes);
    }

    [Fact]
    public void Pages_of_a_pdf_read_before_a_failure_are_counted()
    {
        byte[] pdf = TwoPages();
        using var scanner = new FileScanner(_ => new MemoryStream(pdf, writable: false));
        FileScanResult result = scanner.ScanEvents("a.pdf",
            e =>
            {
                if (e.Entry == "page 2")
                {
                    throw new NotSupportedException("boom"); // stands in for a failure that isn't the PDF parser's
                }
            },
            CancellationToken.None);

        Assert.Equal(FileOutcome.Error, result.Outcome);
        Assert.IsType<NotSupportedException>(result.Error);
        Assert.True(result.IsPdf);
        Assert.Equal(1, result.PdfPages);
        Assert.True(result.Bytes >= pdf.Length);
        Assert.True(scanner.Buffer.IndexOfAnyExcept((byte)0) < 0);
    }

    /// <summary>A file on a disk with a bad sector at <paramref name="bad"/>: a read stops before it, and one that starts there fails.</summary>
    private sealed class BadSectorStream(byte[] data, int bad) : MemoryStream(data, writable: false)
    {
        private const int SectorSize = 512;

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (Position >= bad && Position < bad + SectorSize)
            {
                throw new IOException("bad sector");
            }

            return base.Read(buffer, offset, Position < bad ? (int)Math.Min(count, bad - Position) : count);
        }

        public override int Read(Span<byte> buffer)
        {
            byte[] part = new byte[buffer.Length];
            int n = Read(part, 0, part.Length);
            part.AsSpan(0, n).CopyTo(buffer);
            return n;
        }
    }
}
