using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using System.Text.Json;

namespace Cardsift.Scanning.Tests;

/// <summary>Reading the entries of ZIP files (and DOCX, XLSX, ...), see FileScanner.Zip.cs.</summary>
public class ZipTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);

    private static byte[] Text(string s) => Encoding.UTF8.GetBytes(s);

    /// <summary>A ZIP made by .NET; each entry stored or compressed as asked.</summary>
    private static byte[] Zip(params (string Name, byte[] Data, bool Compress)[] entries)
    {
        using var memory = new MemoryStream();
        using (var archive = new ZipArchive(memory, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach ((string name, byte[] data, bool compress) in entries)
            {
                using Stream s = archive.CreateEntry(name, compress ? CompressionLevel.Optimal : CompressionLevel.NoCompression).Open();
                s.Write(data);
            }
        }

        return memory.ToArray();
    }

    private static int CentralHeader(byte[] zip) => zip.AsSpan().IndexOf("PK\u0001\u0002"u8);

    /// <summary>
    /// Sets the compression method of the entries at <paramref name="indexes"/> (in order) in both their local and
    /// central headers. Only for stored entries whose data has no "PK".
    /// </summary>
    private static byte[] WithMethod(byte[] zip, ushort method, params int[] indexes)
    {
        foreach ((byte[] signature, int field) in new[] { ("PK\u0003\u0004"u8.ToArray(), 8), ("PK\u0001\u0002"u8.ToArray(), 10) })
        {
            int at = -1;
            for (int i = 0; ; i++)
            {
                int next = zip.AsSpan(at + 1).IndexOf(signature);
                if (next < 0)
                {
                    break;
                }

                at += 1 + next;
                if (indexes.Contains(i))
                {
                    BinaryPrimitives.WriteUInt16LittleEndian(zip.AsSpan(at + field), method);
                }
            }
        }

        return zip;
    }

    private static ScanResult Run(TempFolder t) => Scanner.Run(new ScanOptions
    {
        Targets = [t.Data],
        BackgroundMode = false,
        OutputRoot = t.Output,
        RunModeOverride = RunMode.StandardUser,
        BackupRightsOverride = false,
    }, null, CancellationToken.None);

    private static List<JsonElement> Records(ScanResult r, string type) =>
        [.. File.ReadAllLines(r.ReportPath).Select(l => JsonElement.Parse(l)).Where(e => e.GetProperty("type").GetString() == type)];

    private static JsonElement Summary(ScanResult r) => Records(r, "summary").Single();

    [Fact]
    public void Entries_are_read_stored_or_compressed_with_their_entry_and_line()
    {
        using var t = new TempFolder();
        string zip = t.WriteBytes("backup.zip", Zip(
            ("docs/orders.csv", Text($"id,card\n1,{TestCards.GeneratedVisa}\n"), true),
            ("notes.txt", Text($"call back\n\n{TestCards.GeneratedMastercard}\n"), false)));
        ScanResult r = Run(t);

        Assert.Equal(ScanStatus.Complete, r.Status);
        Assert.Equal(2, r.Findings);
        Assert.Equal(2, r.HighConfidenceFindings);
        Assert.Equal(1, r.FilesScanned);
        Assert.Equal(1, r.FilesWithFindings);
        Assert.Equal(1, r.ArchivesOpened);
        Assert.Equal(2, r.ArchiveEntriesScanned);
        Assert.Equal(0, r.Containers);
        Assert.Equal(0, r.NotScanned);

        List<JsonElement> findings = Records(r, "finding");
        Assert.All(findings, f => Assert.Equal(zip, f.GetProperty("path").GetString()));
        Assert.Equal(["docs/orders.csv", "notes.txt"], findings.Select(f => f.GetProperty("entry").GetString()));
        Assert.Equal([2L, 3L], findings.Select(f => f.GetProperty("line").GetInt64())); // lines count from each entry's start
        JsonElement summary = Summary(r);
        Assert.Equal(1, summary.GetProperty("archives_opened").GetInt64());
        Assert.Equal(2, summary.GetProperty("archive_entries_scanned").GetInt64());

        FileWithFindings file = Assert.Single(r.FindingFiles);
        Assert.Equal("docs/orders.csv", file.FirstEntry);
    }

    [Fact]
    public void Card_number_in_a_word_document_is_found()
    {
        using var t = new TempFolder();
        t.WriteBytes("letter.docx", Zip(
            ("[Content_Types].xml", Text("<?xml version=\"1.0\"?><Types/>"), true),
            ("word/document.xml", Text($"<w:document><w:body><w:p><w:r><w:t>Card {TestCards.GeneratedVisa} exp 12/29</w:t></w:r></w:p></w:body></w:document>"), true)));
        ScanResult r = Run(t);
        Assert.Equal("word/document.xml", Assert.Single(Records(r, "finding")).GetProperty("entry").GetString());
    }

    [Fact]
    public void A_number_never_runs_from_one_entry_into_the_next()
    {
        using var t = new TempFolder();
        t.WriteBytes("split.zip", Zip(
            ("a.txt", Text(TestCards.GeneratedVisa[..8]), false),
            ("b.txt", Text(TestCards.GeneratedVisa[8..]), false)));
        ScanResult r = Run(t);
        Assert.Equal(0, r.Findings);
        Assert.Equal(2, r.ArchiveEntriesScanned);
    }

    [Fact]
    public void Folders_and_empty_zips_are_fine()
    {
        using var t = new TempFolder();
        t.WriteBytes("folders.zip", Zip(("empty/", [], false), ("empty/sub/", [], false)));
        t.WriteBytes("none.zip", Zip());
        ScanResult r = Run(t);
        Assert.Equal(ScanStatus.Complete, r.Status);
        Assert.Equal(2, r.ArchivesOpened);
        Assert.Equal(0, r.ArchiveEntriesScanned);
        Assert.Empty(Records(r, "not_scanned"));
    }

    [Fact]
    public void Encrypted_entry_is_listed_and_the_rest_is_scanned()
    {
        byte[] zip = Zip(("secret.txt", Text($"card {TestCards.GeneratedVisa}"), false), ("open.txt", Text($"card {TestCards.GeneratedMastercard}"), false));
        // Set the "encrypted" flag of the first entry, in its local header and its central directory record.
        zip[6] |= 1;
        zip[CentralHeader(zip) + 8] |= 1;
        using var t = new TempFolder();
        t.WriteBytes("a.zip", zip);
        ScanResult r = Run(t);

        Assert.Equal(ScanStatus.Complete, r.Status);
        Assert.Equal(1, r.Findings);
        Assert.Equal(1, r.NotScanned);
        JsonElement skipped = Assert.Single(Records(r, "not_scanned"));
        Assert.Equal("encrypted", skipped.GetProperty("reason").GetString());
        Assert.Equal("secret.txt", skipped.GetProperty("entry").GetString());
        Assert.Equal("open.txt", Assert.Single(Records(r, "finding")).GetProperty("entry").GetString());
    }

    [Fact]
    public void Entry_with_an_unsupported_compression_method_is_listed()
    {
        byte[] zip = Zip(("lzma.txt", Text($"card {TestCards.GeneratedVisa}"), false), ("ok.txt", Text($"card {TestCards.GeneratedMastercard}"), false));
        // Mark the first entry as LZMA (method 14), which .NET can't decompress.
        BinaryPrimitives.WriteUInt16LittleEndian(zip.AsSpan(8), 14);
        BinaryPrimitives.WriteUInt16LittleEndian(zip.AsSpan(CentralHeader(zip) + 10), 14);
        using var t = new TempFolder();
        t.WriteBytes("a.zip", zip);
        ScanResult r = Run(t);

        Assert.Equal(ScanStatus.Complete, r.Status);
        JsonElement skipped = Assert.Single(Records(r, "not_scanned"));
        Assert.Equal("unsupported_compression", skipped.GetProperty("reason").GetString());
        Assert.Equal("lzma.txt", skipped.GetProperty("entry").GetString());
        Assert.Equal(1, skipped.GetProperty("entries").GetInt32());
        Assert.Equal(1, r.Findings);
    }

    [Fact]
    public void Entries_with_an_unsupported_compression_method_are_listed_once_per_zip()
    {
        // Like the game data some apps keep in ZIPs of thousands of entries in their own method.
        byte[] zip = WithMethod(Zip(
            ("data/a.bin", Text("aaaa"), false),
            ("data/b.bin", Text("bbbb"), false),
            ("ok.txt", Text($"card {TestCards.GeneratedMastercard}"), false),
            ("data/c.bin", Text("cccc"), false),
            ("bad.txt", Text(new string('x', 2000) + TestCards.GeneratedVisa), true)), 34, 0, 1, 3);
        int data = CentralHeader(zip); // break the Deflate data of bad.txt, the last entry: a damaged entry is still listed by itself
        int badLocal = zip.AsSpan(0, data).LastIndexOf("PK\u0003\u0004"u8);
        zip[badLocal + 30 + BinaryPrimitives.ReadUInt16LittleEndian(zip.AsSpan(badLocal + 26)) + BinaryPrimitives.ReadUInt16LittleEndian(zip.AsSpan(badLocal + 28))] = 0x07;
        using var t = new TempFolder();
        t.WriteBytes("game.archive", zip);
        ScanResult r = Run(t);

        Assert.Equal(ScanStatus.Complete, r.Status);
        Assert.Equal("ok.txt", Assert.Single(Records(r, "finding")).GetProperty("entry").GetString());
        List<JsonElement> skipped = Records(r, "not_scanned");
        Assert.Equal(["damaged", "unsupported_compression"], skipped.Select(e => e.GetProperty("reason").GetString()));
        Assert.Equal("bad.txt", skipped[0].GetProperty("entry").GetString());
        Assert.False(skipped[0].TryGetProperty("entries", out _));
        Assert.Equal("data/a.bin", skipped[1].GetProperty("entry").GetString());
        Assert.Equal(3, skipped[1].GetProperty("entries").GetInt32());
        Assert.Equal(2, r.NotScanned);
        Assert.Equal(2, Summary(r).GetProperty("not_scanned").GetInt64());
    }

    [Fact]
    public void Unsupported_entries_of_a_zip_inside_are_listed_once_for_that_zip()
    {
        byte[] inner = WithMethod(Zip(("a.bin", Text("aaaa"), false), ("b.bin", Text("bbbb"), false)), 14, 0, 1);
        byte[] outer = Zip(("inner.zip", inner, false), ("c.bin", Text("cccc"), false));
        // Mark c.bin in the outer ZIP too, so each ZIP gets its own record. The inner ZIP's headers are inside the
        // outer one's data, so c.bin's are found from the end: the last local header and the last central one.
        BinaryPrimitives.WriteUInt16LittleEndian(outer.AsSpan(outer.AsSpan().LastIndexOf("PK\u0003\u0004"u8) + 8), 14);
        BinaryPrimitives.WriteUInt16LittleEndian(outer.AsSpan(outer.AsSpan().LastIndexOf("PK\u0001\u0002"u8) + 10), 14);
        using var t = new TempFolder();
        t.WriteBytes("outer.zip", outer);
        ScanResult r = Run(t);

        Assert.Equal(ScanStatus.Complete, r.Status);
        List<JsonElement> skipped = Records(r, "not_scanned");
        Assert.All(skipped, e => Assert.Equal("unsupported_compression", e.GetProperty("reason").GetString()));
        Assert.Equal(["inner.zip > a.bin", "c.bin"], skipped.Select(e => e.GetProperty("entry").GetString()));
        Assert.Equal([2, 1], skipped.Select(e => e.GetProperty("entries").GetInt32()));
    }

    [Fact]
    public void Corrupt_entry_is_listed_as_damaged_and_the_next_entry_is_still_read()
    {
        byte[] zip = Zip(("bad.txt", Text(new string('x', 2000) + TestCards.GeneratedVisa), true), ("good.txt", Text($"card {TestCards.GeneratedMastercard}"), true));
        // First byte of the compressed data: final block of type 3, which doesn't exist.
        int data = 30 + BinaryPrimitives.ReadUInt16LittleEndian(zip.AsSpan(26)) + BinaryPrimitives.ReadUInt16LittleEndian(zip.AsSpan(28));
        zip[data] = 0x07;
        using var t = new TempFolder();
        t.WriteBytes("a.zip", zip);
        ScanResult r = Run(t);

        Assert.Equal(ScanStatus.Complete, r.Status);
        JsonElement skipped = Assert.Single(Records(r, "not_scanned"));
        Assert.Equal("damaged", skipped.GetProperty("reason").GetString());
        Assert.Equal("bad.txt", skipped.GetProperty("entry").GetString());
        Assert.Equal("good.txt", Assert.Single(Records(r, "finding")).GetProperty("entry").GetString());
    }

    [Fact]
    public void Zip_cut_short_is_listed_as_damaged()
    {
        byte[] zip = Zip(("a.txt", Text($"card {TestCards.GeneratedVisa}"), false));
        using var t = new TempFolder();
        string path = t.WriteBytes("cut.zip", zip[..(CentralHeader(zip) + 10)]); // no end of central directory
        t.WriteBytes("fake.zip", [.. "PK\u0003\u0004"u8, .. Text($" {TestCards.GeneratedVisa} ")]);
        ScanResult r = Run(t);

        Assert.Equal(ScanStatus.Complete, r.Status);
        Assert.Equal(0, r.Findings);
        Assert.Equal(2, r.NotScanned);
        Assert.Equal(0, r.ArchivesOpened);
        Assert.Equal(0, r.BytesScanned);
        List<JsonElement> skipped = Records(r, "not_scanned");
        Assert.All(skipped, e => Assert.Equal("damaged", e.GetProperty("reason").GetString()));
        Assert.All(skipped, e => Assert.False(e.TryGetProperty("entry", out _)));
        Assert.Contains(skipped, e => e.GetProperty("path").GetString() == path);
    }

    [Fact]
    public void Pdf_inside_a_zip_is_opened_like_on_disk()
    {
        // No pages: the raw pass finds the number. See PdfInArchiveTests for the rest.
        using var t = new TempFolder();
        t.WriteBytes("a.zip", Zip(("statement.pdf", Text($"%PDF-1.4\n(card {TestCards.GeneratedVisa})"), true)));
        ScanResult r = Run(t);
        Assert.Equal("statement.pdf", Assert.Single(Records(r, "finding")).GetProperty("entry").GetString());
        Assert.Equal(0, r.Containers);
        Assert.Equal(1, r.ArchiveEntriesScanned);
        Assert.Equal(1, r.PdfsOpened);
        Assert.Empty(Records(r, "not_scanned"));
    }

    [Fact]
    public void Images_inside_a_zip_are_skipped()
    {
        byte[] png = [0x89, .. "PNG\r\n\u001A\n"u8, .. Text($" {TestCards.GeneratedVisa} ")];
        using var t = new TempFolder();
        t.WriteBytes("a.zip", Zip(("photo.png", png, false)));
        ScanResult r = Run(t);
        Assert.Equal(0, r.Findings);
        Assert.Equal(0, r.ArchiveEntriesScanned);
        Assert.Empty(Records(r, "not_scanned"));
    }

    [Fact]
    public void Entry_names_and_paths_with_card_numbers_are_masked()
    {
        using var t = new TempFolder();
        t.WriteBytes("a.zip", Zip(($"cards/{TestCards.GeneratedVisa}.txt", Text($"card {TestCards.GeneratedMastercard}"), true)));
        ScanResult r = Run(t);
        string report = File.ReadAllText(r.ReportPath);
        Assert.DoesNotContain(TestCards.GeneratedVisa, report, StringComparison.Ordinal);
        Assert.DoesNotContain(TestCards.GeneratedMastercard, report, StringComparison.Ordinal);
        Assert.Equal("cards/400012******9017.txt", Assert.Single(Records(r, "finding")).GetProperty("entry").GetString());
        Assert.DoesNotContain(TestCards.GeneratedVisa, Assert.Single(r.FindingFiles).FirstEntry, StringComparison.Ordinal);
    }

    [Fact]
    public void Read_buffer_is_cleared_after_a_zip()
    {
        using var t = new TempFolder();
        string path = t.WriteBytes("a.zip", Zip(("a.txt", Text($"card {TestCards.GeneratedVisa}"), true), ("b.txt", Text($"card {TestCards.GeneratedMastercard}"), false)));
        using var scanner = new FileScanner();
        var events = new List<FileEvent>();
        FileScanResult result = scanner.ScanEvents(path, events.Add, CancellationToken.None);
        Assert.True(result.IsOpenedArchive);
        Assert.Equal(2, result.ArchiveEntries);
        Assert.Equal(2, events.Count(e => e.Finding is not null));
        Assert.True(scanner.Buffer.IndexOfAnyExcept((byte)0) < 0);
    }

    [Fact]
    public void Read_buffer_is_cleared_after_reading_the_central_directory()
    {
        // An unsupported method makes the scanner read the end of the file into the buffer to find out why.
        byte[] zip = Zip(("a.txt", Text($"card {TestCards.GeneratedVisa}"), false));
        BinaryPrimitives.WriteUInt16LittleEndian(zip.AsSpan(8), 14);
        BinaryPrimitives.WriteUInt16LittleEndian(zip.AsSpan(CentralHeader(zip) + 10), 14);
        using var t = new TempFolder();
        string path = t.WriteBytes("a.zip", zip);
        using var scanner = new FileScanner();
        var events = new List<FileEvent>();
        scanner.ScanEvents(path, events.Add, CancellationToken.None);
        Assert.Equal(NotScannedReason.UnsupportedCompression, Assert.Single(events).Reason);
        Assert.True(scanner.Buffer.IndexOfAnyExcept((byte)0) < 0);
    }

    [Fact]
    public void Reading_stops_at_the_expansion_limit()
    {
        // Compresses about 1,000 to 1, so a limit of 10 times the file size stops it early.
        byte[] zeros = new byte[4 * FileScanner.BufferSize];
        byte[] tail = Text($" {TestCards.GeneratedVisa}");
        using var t = new TempFolder();
        string path = t.WriteBytes("bomb.zip", Zip(("zeros.bin", [.. zeros, .. tail], true), ("after.txt", Text($"card {TestCards.GeneratedMastercard}"), false)));
        using var scanner = new FileScanner { ExpansionLimit = 10 };
        var events = new List<FileEvent>();
        FileScanResult result = scanner.ScanEvents(path, events.Add, CancellationToken.None);

        Assert.Equal(FileOutcome.Scanned, result.Outcome);
        FileEvent stop = Assert.Single(events);
        Assert.Equal(NotScannedReason.ArchiveTooLarge, stop.Reason);
        Assert.Null(stop.Entry);
        Assert.True(result.Bytes <= new FileInfo(path).Length * 10);
        Assert.True(scanner.Buffer.IndexOfAnyExcept((byte)0) < 0);
    }

    [Fact]
    public void Real_zip_of_zeros_stays_under_the_default_limit()
    {
        // About the most a single Deflate stream can expand; the default limit is set above it.
        byte[] zeros = new byte[32 * FileScanner.BufferSize];
        using var t = new TempFolder();
        string path = t.WriteBytes("zeros.zip", Zip(("zeros.bin", [.. zeros, .. Text($" {TestCards.GeneratedVisa}")], true)));
        using var scanner = new FileScanner();
        var events = new List<FileEvent>();
        FileScanResult result = scanner.ScanEvents(path, events.Add, CancellationToken.None);
        Assert.NotNull(Assert.Single(events).Finding);
        Assert.Equal(zeros.Length + 17, result.Bytes);
    }

    [Fact]
    public void Cancelling_inside_a_zip_stops_the_scan()
    {
        using var t = new TempFolder();
        string path = t.WriteBytes("a.zip", Zip(("big.bin", new byte[3 * FileScanner.BufferSize], false)));
        using var scanner = new FileScanner();
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        Assert.Throws<OperationCanceledException>(() => scanner.ScanEvents(path, _ => { }, cancel.Token));
        Assert.True(scanner.Buffer.IndexOfAnyExcept((byte)0) < 0);
    }

    [Fact]
    public async Task Paused_scan_waits_inside_a_zip()
    {
        using var t = new TempFolder();
        string path = t.WriteBytes("a.zip", Zip(("big.bin", new byte[3 * FileScanner.BufferSize], true)));
        using var pause = new ScanPause();
        pause.Pause();
        using var scanner = new FileScanner();
        Task<FileScanResult> scan = Task.Run(() => scanner.ScanEvents(path, _ => { }, CancellationToken.None, pause));
        await Task.Delay(300);
        Assert.False(scan.IsCompleted);
        pause.Resume();
        FileScanResult r = await scan.WaitAsync(Wait);
        Assert.Equal(3 * FileScanner.BufferSize, r.Bytes);
    }

    [Fact]
    public void Damaged_zips_never_crash_the_scanner()
    {
        // 10,000 ZIPs with random bytes changed or cut short. Each must end as scanned or not scanned, never as
        // an unexpected error (a scan_error), and the read buffer must be clear afterwards. (Run with 300,000 locally;
        // it found a checksum failure and wrong entry sizes leaving decompressed data in the buffer.)
        byte[] good = Zip(
            ("a.txt", Text($"card {TestCards.GeneratedVisa}\n" + new string('x', 3000)), true),
            ("b/c.csv", Text($"1,{TestCards.GeneratedMastercard}\n"), false),
            ("d.bin", [.. Enumerable.Range(0, 5000).Select(i => (byte)(i * 7))], true));
        byte[] current = good;
        using var scanner = new FileScanner(_ => new MemoryStream(current, writable: false)); // from memory: no antivirus check per file
        var random = new Random(2026);
        var errors = new List<string>();
        for (int i = 0; i < 10000; i++)
        {
            byte[] zip = (byte[])good.Clone();
            if (random.Next(4) == 0)
            {
                zip = zip[..random.Next(4, zip.Length)];
            }

            for (int k = random.Next(1, 6); k > 0; k--)
            {
                zip[random.Next(zip.Length)] = (byte)random.Next(256);
            }

            current = zip;
            FileScanResult r = scanner.ScanEvents("m.zip", _ => { }, CancellationToken.None);
            if (r.Outcome == FileOutcome.Error)
            {
                errors.Add($"{i}: {r.Error!.GetType().Name}: {r.Error.Message}");
            }

            Assert.True(scanner.Buffer.IndexOfAnyExcept((byte)0) < 0,
                $"buffer not cleared after case {i}: {r.Outcome} {r.Reason} zip={r.IsOpenedArchive} entries={r.ArchiveEntries} bytes={r.Bytes} first dirty={scanner.Buffer.IndexOfAnyExcept((byte)0)} last dirty={scanner.Buffer.LastIndexOfAnyExcept((byte)0)} length={zip.Length}");
        }

        Assert.True(errors.Count == 0, string.Join("\n", errors.Distinct().Take(20)));
    }
}
