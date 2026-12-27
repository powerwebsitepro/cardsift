using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Cardsift.Detection;
using Cardsift.Pdf.Tests;
using static Cardsift.Pdf.Tests.PdfBuilder;

namespace Cardsift.Scanning.Tests;

/// <summary>PDFs inside ZIP, DOCX, XLSX and gzip files, opened like a PDF on disk; see FileScanner.Pdf.cs.</summary>
public class PdfInArchiveTests
{
    private const string F1 = "<</Font <</F1 1 0 R>>>>";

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

    private static byte[] Gzip(byte[] data)
    {
        using var memory = new MemoryStream();
        using (var gzip = new GZipStream(memory, CompressionLevel.Optimal, leaveOpen: true))
        {
            gzip.Write(data);
        }

        return memory.ToArray();
    }

    /// <summary>
    /// A one-page PDF: <see cref="TestCards.GeneratedVisa"/> in the page's compressed text, so only the page text pass
    /// finds it, and anything <paramref name="more"/> adds.
    /// </summary>
    private static byte[] OnePage(Action<PdfBuilder>? more = null, string content = $"BT /F1 12 Tf 72 720 Td (Card: {TestCards.GeneratedVisa}) Tj ET",
        string resources = F1)
    {
        var b = new PdfBuilder();
        b.Helvetica();
        int c = b.AddStream("", Latin1(content));
        more?.Invoke(b);
        return b.Build(b.Pages(resources, c));
    }

    /// <summary>A PDF with a ZIP attached, as an embedded file stream; its number is that object's.</summary>
    private static byte[] WithAttachedZip(out int attached)
    {
        int n = 0;
        byte[] pdf = OnePage(b => n = b.AddStream("/Type /EmbeddedFile", Zip(("a.txt", Latin1($"card {TestCards.GeneratedMastercard}\n"), true))));
        attached = n;
        return pdf;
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

    private static string? Entry(JsonElement e) => e.TryGetProperty("entry", out JsonElement v) ? v.GetString() : null;

    /// <summary>A scanner reading <paramref name="file"/> from memory, remembering every locked buffer it creates.</summary>
    private static (FileScanner Scanner, List<LockedBuffer> Buffers) Tracked(byte[] file, int pdfLimit = FileScanner.MaxPdf,
        long expansion = FileScanner.MaxExpansion, Func<int, int, bool>? allow = null)
    {
        var buffers = new List<LockedBuffer>();
        var scanner = new FileScanner(_ => new MemoryStream(file, writable: false))
        {
            PdfLimit = pdfLimit,
            ExpansionLimit = expansion,
            CreateLockedBuffer = size =>
            {
                if (allow is not null && !allow(buffers.Count + 1, size))
                {
                    return null;
                }

                LockedBuffer? b = LockedBuffer.TryCreate(size);
                if (b is not null)
                {
                    buffers.Add(b);
                }

                return b;
            },
        };
        return (scanner, buffers);
    }

    /// <summary>Scans <paramref name="file"/> and checks every buffer was cleared and freed afterwards.</summary>
    private static List<FileEvent> Events(byte[] file, out FileScanResult result, int pdfLimit = FileScanner.MaxPdf,
        long expansion = FileScanner.MaxExpansion, Func<int, int, bool>? allow = null)
    {
        (FileScanner scanner, List<LockedBuffer> buffers) = Tracked(file, pdfLimit, expansion, allow);
        using (scanner)
        {
            var events = new List<FileEvent>();
            result = scanner.ScanEvents("a.zip", events.Add, CancellationToken.None);
            AssertCleared(scanner, buffers);
            return events;
        }
    }

    private static void AssertCleared(FileScanner scanner, List<LockedBuffer> buffers)
    {
        Assert.True(scanner.Buffer.IndexOfAnyExcept((byte)0) < 0, "read buffer not cleared");
        Assert.All(buffers, b =>
        {
            Assert.True(b.IsDisposed, "locked buffer not freed");
            Assert.True(b.Storage.IndexOfAnyExcept((byte)0) < 0, "locked buffer not cleared");
        });
    }

    private static List<FileEvent> Findings(List<FileEvent> events) => [.. events.Where(e => e.Finding is not null)];

    private static List<FileEvent> Skipped(List<FileEvent> events) => [.. events.Where(e => e.Finding is null)];

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Pdf_in_a_zip_is_opened_and_its_page_text_scanned(bool compress)
    {
        byte[] pdf = OnePage(b => b.Add($"<</FT /Tx /V ({TestCards.GeneratedMastercard})>>")); // a form field: found raw
        using var t = new TempFolder();
        string path = t.WriteBytes("backup.zip", Zip(("docs/statement.pdf", pdf, compress), ("notes.txt", Latin1("nothing"), true)));
        ScanResult r = Run(t);

        Assert.Equal(ScanStatus.Complete, r.Status);
        List<JsonElement> findings = Records(r, "finding");
        Assert.All(findings, f => Assert.Equal(path, f.GetProperty("path").GetString()));
        Assert.Equal(["docs/statement.pdf", "docs/statement.pdf > page 1"], findings.Select(Entry)); // the raw pass comes first
        Assert.Equal(["541234******1232", "400012******9017"], findings.Select(f => f.GetProperty("masked").GetString()));
        Assert.Equal(1, findings[1].GetProperty("line").GetInt64());
        Assert.Equal(1, r.PdfsOpened);
        Assert.Equal(1, r.PdfPagesScanned);
        Assert.Equal(1, r.ArchivesOpened);
        Assert.Equal(2, r.ArchiveEntriesScanned); // the PDF and notes.txt
        Assert.Equal(0, r.Containers);
        Assert.Equal(0, r.NotScanned);
        Assert.Equal("docs/statement.pdf", Assert.Single(r.FindingFiles).FirstEntry);

        JsonElement summary = Assert.Single(Records(r, "summary"));
        Assert.Equal(1, summary.GetProperty("pdfs_opened").GetInt64());
        Assert.Equal(1, summary.GetProperty("pdf_pages_scanned").GetInt64());
    }

    [Fact]
    public void Each_pdf_in_a_zip_is_counted()
    {
        byte[] twoPages;
        {
            var b = new PdfBuilder();
            b.Helvetica();
            int one = b.AddStream("", Latin1("BT ET"));
            int two = b.AddStream("", Latin1("BT ET"));
            twoPages = b.Build(b.Pages(F1, one, two));
        }

        List<FileEvent> events = Events(Zip(("a.pdf", OnePage(), true), ("b.pdf", twoPages, true)), out FileScanResult result);

        Assert.Equal("a.pdf > page 1", Assert.Single(events).Entry);
        Assert.Equal(2, result.PdfsInside);
        Assert.Equal(3, result.PdfPages);
        Assert.Equal(2, result.ArchiveEntries);
        Assert.True(result.IsOpenedArchive);
        Assert.False(result.IsPdf); // the file on disk is a ZIP
    }

    [Theory]
    [InlineData("report.docx", "word/embeddings/statement.pdf")]
    [InlineData("book.xlsx", "xl/embeddings/statement.pdf")]
    public void Pdf_in_an_office_file_is_opened(string file, string part)
    {
        byte[] office = Zip(
            ("[Content_Types].xml", Latin1("<?xml version=\"1.0\"?><Types/>"), true),
            (part, OnePage(), true));
        using var t = new TempFolder();
        t.WriteBytes(file, office);
        ScanResult r = Run(t);

        Assert.Equal($"{part} > page 1", Entry(Assert.Single(Records(r, "finding"))));
        Assert.Equal(1, r.PdfsOpened);
        Assert.Equal(0, r.Containers);
    }

    [Fact]
    public void Pdf_in_a_gzip_file_is_opened_with_its_pages_as_entries()
    {
        using var t = new TempFolder();
        string path = t.WriteBytes("statement.pdf.gz", Gzip(OnePage(b => b.Add($"<</FT /Tx /V ({TestCards.GeneratedMastercard})>>"))));
        ScanResult r = Run(t);

        List<JsonElement> findings = Records(r, "finding");
        Assert.Equal(new string?[] { null, "page 1" }, findings.Select(Entry)); // a gzip file adds no name
        Assert.All(findings, f => Assert.Equal(path, f.GetProperty("path").GetString()));
        Assert.Equal(1, r.PdfsOpened);
        Assert.Equal(1, r.PdfPagesScanned);
        Assert.Equal(1, r.ArchivesOpened);
        Assert.Equal(0, r.Containers);
    }

    [Fact]
    public void Zip_attached_to_a_pdf_in_a_zip_is_opened_like_a_zip_inside()
    {
        byte[] pdf = WithAttachedZip(out int attached);
        List<FileEvent> events = Events(Zip(("doc.pdf", pdf, true)), out FileScanResult result);

        Assert.Equal(["doc.pdf > page 1", $"doc.pdf > object {attached} > a.txt"], events.Select(e => e.Entry));
        Assert.Equal(1, result.NestedArchives);
        Assert.Equal(1, result.PdfsInside);
    }

    [Fact]
    public void Pdf_in_a_zip_inside_at_the_depth_limit_is_opened_but_a_zip_attached_to_it_is_not()
    {
        // A PDF isn't an archive level: it's opened wherever an entry is read. What's attached to it is in the archive
        // the PDF is in, so a ZIP attached to a PDF in a ZIP inside would be a third level, and is listed instead.
        byte[] pdf = WithAttachedZip(out int attached);
        using var t = new TempFolder();
        t.WriteBytes("outer.zip", Zip(("inner.zip", Zip(("doc.pdf", pdf, true)), true)));
        ScanResult r = Run(t);

        Assert.Equal("inner.zip > doc.pdf > page 1", Entry(Assert.Single(Records(r, "finding"))));
        JsonElement listed = Assert.Single(Records(r, "not_scanned"));
        Assert.Equal("container", listed.GetProperty("reason").GetString());
        Assert.Equal($"inner.zip > doc.pdf > object {attached}", Entry(listed));
        Assert.Equal(2, r.ArchivesOpened); // outer.zip and inner.zip
        Assert.Equal(1, r.ArchiveEntriesScanned); // the PDF
        Assert.Equal(1, r.PdfsOpened);
        Assert.Equal(1, r.PdfPagesScanned);
    }

    [Fact]
    public void Pdf_attached_to_a_pdf_in_a_zip_is_scanned_raw_and_listed()
    {
        int attached = 0;
        byte[] inner = Latin1($"%PDF-1.4\n<</V ({TestCards.GeneratedMastercard})>>");
        byte[] pdf = OnePage(b => attached = b.AddStream("/Type /EmbeddedFile", inner));
        List<FileEvent> events = Events(Zip(("doc.pdf", pdf, true)), out FileScanResult result);

        string part = $"doc.pdf > object {attached}";
        Assert.Equal(["doc.pdf > page 1", part], Findings(events).Select(e => e.Entry));
        FileEvent listed = Assert.Single(Skipped(events));
        Assert.Equal(NotScannedReason.Container, listed.Reason);
        Assert.Equal(part, listed.Entry);
        Assert.Equal(1, result.PdfsInside);
    }

    [Theory]
    [InlineData("rc4-128")]
    [InlineData("aes-256")]
    public void Encrypted_pdf_in_a_zip_that_opens_without_a_password_is_read(string kind)
    {
        List<FileEvent> events = Events(Zip(("doc.pdf", EncryptedPdf(Encryption(kind)), true)), out FileScanResult result);

        Assert.Empty(Skipped(events));
        Assert.Contains(events, e => e.Entry == "doc.pdf > page 1" && e.Finding!.MaskedPan.EndsWith("9017", StringComparison.Ordinal));
        Assert.Contains(events, e => e.Entry == "doc.pdf" && e.Finding!.MaskedPan.EndsWith("1232", StringComparison.Ordinal)); // the field, decrypted
        Assert.Equal(1, result.PdfsInside);
        Assert.Equal(1, result.PdfPages);
    }

    [Fact]
    public void Encrypted_pdf_in_a_zip_that_needs_a_password_is_scanned_raw_and_listed()
    {
        List<FileEvent> events = Events(Zip(("doc.pdf", EncryptedPdf(Encryption("aes-128", "secret")), true)), out FileScanResult result);

        FileEvent listed = Assert.Single(Skipped(events));
        Assert.Equal(NotScannedReason.Encrypted, listed.Reason);
        Assert.Equal("doc.pdf", listed.Entry);
        Assert.Empty(Findings(events)); // both numbers are encrypted
        Assert.Equal(0, result.PdfsInside);
        Assert.Equal(1, result.ArchiveEntries);
    }

    private static PdfEncryption Encryption(string kind, string password = "") => kind switch
    {
        "rc4-128" => PdfEncryption.Rc4(3, 128, password),
        "aes-128" => PdfEncryption.Aes128(userPassword: password),
        _ => PdfEncryption.Aes256(password),
    };

    /// <summary>As in PdfTests: a card number in the page's text, and another in a form field's value.</summary>
    private static byte[] EncryptedPdf(PdfEncryption e)
    {
        var b = new PdfBuilder();
        b.Helvetica();
        int c = b.Reserve();
        b.SetRaw(c, e.Stream(c, "", Latin1($"BT /F1 12 Tf 72 720 Td ({TestCards.GeneratedVisa}) Tj ET")));
        int field = b.Reserve();
        b.Set(field, $"<</FT /Tx /T {e.String(field, "card")} /V {e.String(field, TestCards.GeneratedMastercard)}>>");
        int encrypt = b.Add($"<<{e.Dict}>>");
        return b.Build(b.Pages(F1, c), PdfEncryption.Trailer(encrypt));
    }

    [Fact]
    public void Damaged_page_in_a_pdf_in_a_zip_is_listed_under_the_pdf()
    {
        byte[] good = Flate(Latin1($"BT /F1 12 Tf 72 720 Td ({TestCards.GeneratedVisa}) Tj ET\n" + string.Concat(Enumerable.Range(0, 3000).Select(i => $"BT ({i * 7919 % 1009}) Tj ET\n"))));
        byte[] cut = [.. good];
        cut.AsSpan(good.Length / 2, 8).Fill(0xFF);
        var b = new PdfBuilder();
        b.Helvetica();
        int c = b.Reserve();
        b.SetRaw(c, [.. Latin1($"<</Filter /FlateDecode /Length {cut.Length}>>\nstream\n"), .. cut, .. Latin1("\nendstream")]);
        List<FileEvent> events = Events(Zip(("doc.pdf", b.Build(b.Pages(F1, c)), true)), out FileScanResult result);

        Assert.Equal("doc.pdf > page 1", Assert.Single(Findings(events)).Entry); // the start was still read
        FileEvent listed = Assert.Single(Skipped(events));
        Assert.Equal(NotScannedReason.Damaged, listed.Reason);
        Assert.Equal("doc.pdf > page 1", listed.Entry);
        Assert.Equal(1, listed.Entries);
        Assert.Equal(1, result.PdfsInside);
    }

    [Fact]
    public void Page_that_needs_a_zlib_dictionary_doesnt_stop_the_zip()
    {
        var b = new PdfBuilder();
        b.Helvetica();
        int bad = b.AddStream("", FlateWithDictionary(Latin1("BT /F1 12 Tf (text) Tj ET")), "/Fl");
        int good = b.AddStream("", Latin1($"BT /F1 12 Tf ({TestCards.GeneratedVisa}) Tj ET"));
        List<FileEvent> events = Events(Zip(("doc.pdf", b.Build(b.Pages(F1, bad, good)), true),
            ("after.txt", Latin1($"card {TestCards.GeneratedMastercard}\n"), true)), out FileScanResult result);

        Assert.Equal(["doc.pdf > page 2", "after.txt"], Findings(events).Select(e => e.Entry));
        FileEvent listed = Assert.Single(Skipped(events));
        Assert.Equal(NotScannedReason.Damaged, listed.Reason);
        Assert.Equal("doc.pdf > page 1", listed.Entry);
        Assert.Equal(2, result.ArchiveEntries);
        Assert.Equal(1, result.PdfsInside);
    }

    [Fact]
    public void Damaged_entry_data_in_a_pdf_is_listed_and_the_part_before_it_read()
    {
        // A gzip file whose Deflate data turns invalid after the first 1 MB of the PDF, in a ZIP: the PDF is copied up
        // to the damage, which holds the page (the filler comes last), and opened.
        var b = new PdfBuilder();
        b.Helvetica();
        int c = b.AddStream("", Latin1($"BT /F1 12 Tf 72 720 Td ({TestCards.GeneratedVisa}) Tj ET"));
        int root = b.Pages(F1, c);
        b.Add($"<</Filler ({new string('x', 2 * FileScanner.BufferSize)})>>");
        byte[] pdf = b.Build(root);
        byte[] gzip = DamagedGzip(pdf[..(FileScanner.BufferSize + 5000)], pdf[(FileScanner.BufferSize + 5000)..]);
        List<FileEvent> events = Events(Zip(("doc.pdf.gz", gzip, false), ("after.txt", Latin1($"card {TestCards.GeneratedMastercard}\n"), false)),
            out FileScanResult result);

        Assert.Equal(["doc.pdf.gz > page 1", "after.txt"], Findings(events).Select(e => e.Entry)); // a gzip file adds no name
        FileEvent listed = Assert.Single(Skipped(events));
        Assert.Equal(NotScannedReason.Damaged, listed.Reason);
        Assert.Equal("doc.pdf.gz", listed.Entry);
        Assert.Equal(1, result.PdfsInside);
        Assert.Equal(1, result.ArchiveEntries); // after.txt: a damaged entry isn't counted as scanned
        Assert.Equal(0, result.NestedArchives); // nor is a damaged gzip file opened
    }

    [Fact]
    public void Pdf_in_a_zip_whose_object_streams_are_a_bomb_is_read_raw_and_stops_the_zip()
    {
        // The object stream expands past the limit while the PDF is parsed, so the whole PDF is read raw first, as
        // on disk, and then the ZIP stops: the limit is the ZIP's.
        byte[] pdf = OnePage(b =>
        {
            b.AddStream("/Type /ObjStm /N 1 /First 5", Latin1("9 0  <</A 1>>" + new string(' ', 2_000_000)));
            b.Add($"<</FT /Tx /V ({TestCards.GeneratedMastercard})>>");
        });
        List<FileEvent> events = Events(Zip(("doc.pdf", pdf, true), ("after.txt", Latin1($"card {TestCards.GeneratedVisa}\n"), true)),
            out FileScanResult result, expansion: 100);

        Assert.Equal("doc.pdf", Assert.Single(Findings(events)).Entry);
        FileEvent stop = Assert.Single(Skipped(events));
        Assert.Equal(NotScannedReason.ArchiveTooLarge, stop.Reason);
        Assert.Null(stop.Entry);
        Assert.Equal(0, result.PdfsInside);
        Assert.Equal(0, result.ArchiveEntries);
    }

    [Fact]
    public void Pdf_in_a_zip_whose_pages_expand_too_much_stops_the_zip()
    {
        byte[] pdf = OnePage(content: "BT ET " + new string(' ', 2_000_000));
        byte[] zip = Zip(("doc.pdf", pdf, true), ("after.txt", Latin1($"card {TestCards.GeneratedVisa}\n"), true));
        List<FileEvent> events = Events(zip, out FileScanResult result, expansion: 100);

        FileEvent stop = Assert.Single(events);
        Assert.Equal(NotScannedReason.ArchiveTooLarge, stop.Reason);
        Assert.Null(stop.Entry);
        Assert.Equal(1, result.PdfsInside);
        Assert.True(result.Bytes <= zip.Length * 100L, $"{result.Bytes} bytes");
    }

    [Fact]
    public void Pdf_entry_past_the_expansion_limit_while_copied_stops_the_zip()
    {
        // Its first 1 MB fits the limit; the rest doesn't.
        byte[] pdf = OnePage(b => b.Add($"<</Filler ({new string(' ', 3 * FileScanner.BufferSize)})>>"));
        byte[] zip = Zip(("doc.pdf", pdf, true));
        List<FileEvent> events = Events(zip, out FileScanResult result, expansion: 2L * FileScanner.BufferSize / zip.Length);

        FileEvent stop = Assert.Single(events);
        Assert.Equal(NotScannedReason.ArchiveTooLarge, stop.Reason);
        Assert.Equal(0, result.PdfsInside);
        Assert.InRange(result.Bytes, 1, 2L * FileScanner.BufferSize); // the first read was within the limit
    }

    [Fact]
    public void Pdf_in_a_zip_larger_than_the_limit_is_scanned_raw_and_listed()
    {
        byte[] plain = OnePage(b => b.Add($"<</FT /Tx /V ({TestCards.GeneratedMastercard})>>"));
        List<FileEvent> events = Events(Zip(("big.pdf", plain, true), ("small.pdf", Latin1("%PDF-1.4\n"), true)), out FileScanResult result,
            pdfLimit: plain.Length - 1);

        Assert.Equal(["big.pdf"], Findings(events).Select(e => e.Entry)); // the field, raw; the page text isn't read
        FileEvent listed = Assert.Single(Skipped(events));
        Assert.Equal(NotScannedReason.Container, listed.Reason);
        Assert.Equal("big.pdf", listed.Entry);
        Assert.Equal(1, result.PdfsInside); // small.pdf
        Assert.Equal(2, result.ArchiveEntries);
        Assert.Equal(0, result.NestedNotLocked);
    }

    [Fact]
    public void Pdf_in_a_zip_is_scanned_raw_and_listed_when_memory_cant_be_locked()
    {
        byte[] pdf = OnePage(b => b.Add($"<</FT /Tx /V ({TestCards.GeneratedMastercard})>>"));
        List<FileEvent> events = Events(Zip(("doc.pdf", pdf, true)), out FileScanResult result, allow: (_, _) => false);

        Assert.Equal("doc.pdf", Assert.Single(Findings(events)).Entry);
        FileEvent listed = Assert.Single(Skipped(events));
        Assert.Equal(NotScannedReason.Container, listed.Reason);
        Assert.Equal("doc.pdf", listed.Entry);
        Assert.Equal(1, result.NestedNotLocked);
        Assert.Equal(0, result.PdfsInside);
        Assert.Equal(1, result.ArchiveEntries);
    }

    [Fact]
    public void Pdf_in_a_gzip_whose_buffer_cant_grow_is_scanned_raw_from_start_to_end()
    {
        // A gzip file doesn't say how large the PDF is, so its buffer starts small; here it can't grow.
        byte[] pdf = OnePage(b =>
        {
            b.Add($"<</A ({TestCards.GeneratedMastercard})>>");
            b.Add($"<</Filler ({Letters(3 * FileScanner.BufferSize)})>>");
            b.Add($"<</B ({TestCards.Mastercard})>>");
        });
        List<FileEvent> events = Events(Gzip(pdf), out FileScanResult result, allow: (count, _) => count == 1);

        Assert.Equal(["541234******1232", "555555******4444"], Findings(events).Select(e => e.Finding!.MaskedPan));
        Assert.All(Findings(events), e => Assert.Null(e.Entry));
        FileEvent listed = Assert.Single(Skipped(events));
        Assert.Equal(NotScannedReason.Container, listed.Reason);
        Assert.Null(listed.Entry);
        Assert.Equal(1, result.NestedNotLocked);
        Assert.Equal(pdf.Length, result.Bytes);
    }

    /// <summary>Letters that don't compress much, with no digits to find.</summary>
    private static string Letters(int length)
    {
        var random = new Random(7);
        return string.Create(length, random, (span, r) =>
        {
            for (int i = 0; i < span.Length; i++)
            {
                span[i] = (char)('a' + r.Next(26));
            }
        });
    }

    /// <summary>
    /// A PDF whose card numbers (in <paramref name="encoding"/>) start <paramref name="before"/> bytes before each offset
    /// in <paramref name="at"/>, so each runs across that offset, in plain objects the raw pass reads.
    /// </summary>
    private static byte[] NumbersAcross(Encoding encoding, int before, params int[] at)
    {
        byte[] number = encoding.GetBytes($" {TestCards.GeneratedVisa} ");
        int lead = encoding.GetByteCount(" ");
        byte[] pdf = [];
        int[] fillers = new int[at.Length];
        for (int attempt = 0; attempt < 2; attempt++)
        {
            var b = new PdfBuilder();
            b.Helvetica();
            int c = b.AddStream("", Latin1("BT ET"));
            for (int i = 0; i < at.Length; i++)
            {
                int n = b.Reserve();
                b.SetRaw(n, [.. Latin1($"<</F ({new string('x', fillers[i])}) /V ("), .. number, .. Latin1(")>>")]);
            }

            pdf = b.Build(b.Pages(F1, c));
            int from = 0;
            int shift = 0; // a longer filler moves every number after it too
            for (int i = 0; i < at.Length; i++)
            {
                int found = pdf.AsSpan(from).IndexOf(number) + from + lead;
                int delta = at[i] - before - (found + shift);
                fillers[i] += delta;
                shift += delta;
                from = found + number.Length;
            }
        }

        return pdf;
    }

    [Theory]
    [InlineData("utf-8")]
    [InlineData("utf-16le")]
    public void Numbers_across_read_boundaries_in_a_pdf_in_a_zip_are_found(string encoding)
    {
        // The raw pass reads the copy of the PDF 1 MB at a time.
        Encoding e = encoding == "utf-8" ? Encoding.UTF8 : Encoding.Unicode;
        int before = e.GetByteCount(TestCards.GeneratedVisa) / 2;
        byte[] pdf = NumbersAcross(e, before, FileScanner.BufferSize, 2 * FileScanner.BufferSize);
        List<FileEvent> events = Events(Zip(("doc.pdf", pdf, true)), out _);

        List<FileEvent> found = Findings(events);
        Assert.Equal([FileScanner.BufferSize - before, (2L * FileScanner.BufferSize) - before], found.Select(f => f.Finding!.ByteOffset));
        Assert.All(found, f => Assert.Equal("doc.pdf", f.Entry));
        Assert.All(found, f => Assert.Equal(encoding, f.Finding!.Encoding.ToReportName()));
    }

    [Theory]
    [InlineData("utf-8")]
    [InlineData("utf-16le")]
    public void Numbers_across_the_end_of_the_copy_of_a_pdf_too_large_to_open_are_found(string encoding)
    {
        // Stored, so the ZIP gives the PDF in full reads: the copy stops at the limit, the next 4 KB are in the read
        // buffer, and the rest is read after them, 1 MB at a time. A number runs across each of those points.
        Encoding e = encoding == "utf-8" ? Encoding.UTF8 : Encoding.Unicode;
        int before = e.GetByteCount(TestCards.GeneratedVisa) / 2;
        int limit = FileScanner.BufferSize + (64 << 10);
        byte[] pdf = NumbersAcross(e, before, limit, limit + 4096, limit + 4096 + FileScanner.BufferSize);
        List<FileEvent> events = Events(Zip(("doc.pdf", pdf, false)), out FileScanResult result, pdfLimit: limit);

        List<FileEvent> found = Findings(events);
        Assert.Equal([limit - before, limit + 4096 - before, limit + 4096L + FileScanner.BufferSize - before],
            found.Select(f => f.Finding!.ByteOffset));
        Assert.All(found, f => Assert.Equal("doc.pdf", f.Entry));
        Assert.All(found, f => Assert.Equal(encoding, f.Finding!.Encoding.ToReportName()));
        Assert.Equal(NotScannedReason.Container, Assert.Single(Skipped(events)).Reason);
        Assert.Equal(pdf.Length, result.Bytes);
    }

    /// <summary>A gzip of <paramref name="start"/> and then <paramref name="rest"/>, with invalid data where the rest starts.</summary>
    private static byte[] DamagedGzip(byte[] start, byte[] rest)
    {
        using var memory = new MemoryStream();
        int damage;
        using (var z = new GZipStream(memory, CompressionLevel.Optimal, leaveOpen: true))
        {
            z.Write(start);
            z.Flush(); // ends the block: what follows starts a new one
            damage = (int)memory.Length;
            z.Write(rest);
        }

        byte[] gzip = memory.ToArray();
        gzip[damage] = 0x07; // a last block of type 3, which doesn't exist
        return gzip;
    }

    [Fact]
    public void Numbers_well_before_damaged_data_in_a_pdf_are_found()
    {
        // .NET throws away all that a read produced when it runs into corrupt data, and data this repetitive comes out
        // of a single large read: so the copy has to be made in small reads.
        int mb = FileScanner.BufferSize;
        byte[] pdf = NumbersAcross(Encoding.UTF8, 0, (3 * mb) / 2, (5 * mb) / 2, (7 * mb / 2) - 5000);
        int damage = 7 * mb / 2;
        pdf = [.. pdf, .. Latin1(new string('x', mb))];
        List<FileEvent> events = Events(DamagedGzip(pdf[..damage], pdf[damage..]), out FileScanResult result);

        Assert.Equal([(3L * mb) / 2, (5L * mb) / 2, (7L * mb / 2) - 5000], Findings(events).Select(e => e.Finding!.ByteOffset));
        Assert.Equal(NotScannedReason.Damaged, Assert.Single(Skipped(events)).Reason);
        Assert.InRange(result.Bytes, damage - 4096, damage);
    }

    [Theory]
    [InlineData("%PDF-1.4\n")]
    [InlineData("PK\u0003\u0004")]
    public void Entry_that_claims_to_be_large_only_gets_a_buffer_for_what_it_holds(string start)
    {
        // The central directory says 64 MB; the entry holds a few bytes.
        byte[] zip = Zip(("a.bin", Latin1(start + " card"), true));
        int header = zip.AsSpan().IndexOf("PK\u0001\u0002"u8);
        BinaryPrimitives.WriteInt32LittleEndian(zip.AsSpan(header + 24), FileScanner.MaxPdf);
        var sizes = new List<int>();
        Events(zip, out _, allow: (_, size) =>
        {
            sizes.Add(size);
            return true;
        });

        Assert.NotEmpty(sizes);
        Assert.All(sizes, size => Assert.InRange(size, 1, 64 << 10));
    }

    [Fact]
    public void Part_of_a_pdf_copied_before_the_expansion_limit_is_scanned_raw()
    {
        // One number in the first read, one in the part copied after it, and one past the limit.
        int mb = FileScanner.BufferSize;
        byte[] pdf = NumbersAcross(Encoding.UTF8, 0, 2000, (3 * mb) / 2, 3 * mb);
        byte[] zip = Zip(("doc.pdf", pdf, true));
        List<FileEvent> events = Events(zip, out FileScanResult result, expansion: 2L * mb / zip.Length);

        Assert.Equal([2000L, (3L * mb) / 2], Findings(events).Select(e => e.Finding!.ByteOffset));
        Assert.All(Findings(events), e => Assert.Equal("doc.pdf", e.Entry));
        FileEvent stop = Assert.Single(Skipped(events));
        Assert.Equal(NotScannedReason.ArchiveTooLarge, stop.Reason);
        Assert.Null(stop.Entry);
        Assert.Equal(0, result.PdfsInside);
    }

    [Fact]
    public void Number_at_the_end_of_the_copied_part_is_found()
    {
        // The limit falls right after the number, so nothing follows it in what was copied.
        int at = FileScanner.BufferSize + 4096;
        byte[] pdf = NumbersAcross(Encoding.UTF8, TestCards.GeneratedVisa.Length, at);
        pdf = [.. pdf, .. Latin1(new string('x', 3 * FileScanner.BufferSize))];
        using var gzip = new FailingStream(pdf, at); // ends the copy exactly there
        (List<FileEvent> events, _) = ScanFailing(gzip, pdf);
        Assert.Equal(at - TestCards.GeneratedVisa.Length, Assert.Single(Findings(events)).Finding!.ByteOffset);
    }

    [Fact]
    public void Part_of_a_pdf_copied_before_a_read_error_is_scanned_raw_and_the_error_reported()
    {
        int mb = FileScanner.BufferSize;
        byte[] pdf = NumbersAcross(Encoding.UTF8, 0, 2000, (3 * mb) / 2, 3 * mb);
        using var stream = new FailingStream(pdf, 2 * mb);
        (List<FileEvent> events, FileScanResult result) = ScanFailing(stream, pdf);

        Assert.Equal([2000L, (3L * mb) / 2], Findings(events).Select(e => e.Finding!.ByteOffset));
        Assert.Equal(FileOutcome.NotScanned, result.Outcome);
        Assert.Equal(NotScannedReason.ReadError, result.Reason);
    }

    /// <summary>
    /// Scans a ZIP with the stored entry <c>doc.pdf</c> (<paramref name="pdf"/>) whose file can't be read past the
    /// point <paramref name="stream"/> fails at, checking the buffers are cleared.
    /// </summary>
    private static (List<FileEvent> Events, FileScanResult Result) ScanFailing(FailingStream stream, byte[] pdf)
    {
        stream.SetZip(Zip(("doc.pdf", pdf, false)));
        var buffers = new List<LockedBuffer>();
        using var scanner = new FileScanner(_ => stream)
        {
            CreateLockedBuffer = size =>
            {
                LockedBuffer b = LockedBuffer.TryCreate(size)!;
                buffers.Add(b);
                return b;
            },
        };
        var events = new List<FileEvent>();
        FileScanResult result = scanner.ScanEvents("a.zip", events.Add, CancellationToken.None);
        AssertCleared(scanner, buffers);
        return (events, result);
    }

    /// <summary>A ZIP in memory whose stored PDF entry can't be read past a point in the PDF, like a bad disk sector.</summary>
    private sealed class FailingStream(byte[] pdf, int failAt) : Stream
    {
        private byte[] _zip = [];
        private int _from;
        private int _to;
        private int _entry;
        private bool _reading;

        public void SetZip(byte[] zip)
        {
            _zip = zip;
            _entry = zip.AsSpan().IndexOf("%PDF-"u8);
            _from = _entry + failAt;
            _to = _entry + pdf.Length;
        }

        public override bool CanRead => true;

        public override bool CanSeek => true;

        public override bool CanWrite => false;

        public override long Length => _zip.Length;

        public override long Position { get; set; }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            int position = (int)Position;
            int n = Math.Min(buffer.Length, _zip.Length - position);

            // Only once the entry's data is read: the reads before it, of the file's start and of the ZIP's directory,
            // can pass over the same place.
            _reading |= position == _entry;
            if (_reading && position >= _from && position < _to)
            {
                throw new IOException("bad sector");
            }

            if (_reading && position < _from)
            {
                n = Math.Min(n, _from - position);
            }

            _zip.AsSpan(position, n).CopyTo(buffer);
            Position += n;
            return n;
        }

        public override long Seek(long offset, SeekOrigin origin) => Position = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => Position + offset,
            _ => Length + offset,
        };

        public override void Flush()
        {
        }

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>The content of a 60 KB form with <see cref="TestCards.GeneratedMastercard"/> in its text.</summary>
    private static byte[] LargeForm()
    {
        var form = new StringBuilder($"BT /F1 12 Tf 72 700 Td ({TestCards.GeneratedMastercard}) Tj ET\n");
        for (int i = 0; form.Length < 60_000; i++)
        {
            form.Append($"{i * 7919 % 613} {i * 104729 % 797} l\n");
        }

        return Latin1(form.ToString());
    }

    /// <summary>
    /// A PDF of <paramref name="pages"/> pages that each draw the same 60 KB form. Every page's own text has a number, as
    /// does the form's, and a form no page draws.
    /// </summary>
    private static byte[] SameFormOnEveryPage(int pages, bool compressed, out int undrawn)
    {
        string? filter = compressed ? "/FlateDecode" : null;
        var b = new PdfBuilder();
        b.Helvetica();
        int drawn = b.AddStream("/Type /XObject /Subtype /Form", LargeForm(), filter);
        var contents = new int[pages];
        for (int i = 0; i < pages; i++)
        {
            contents[i] = b.AddStream("", Latin1($"/X1 Do BT /F1 12 Tf 72 720 Td ({TestCards.GeneratedVisa}) Tj ET"));
        }

        undrawn = b.AddStream("/Type /XObject /Subtype /Form", Latin1($"BT ({TestCards.Mastercard}) Tj ET"), filter);
        return b.Build(b.Pages($"<</Font <</F1 1 0 R>> /XObject <</X1 {drawn} 0 R>>>>", contents));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Pdf_that_draws_one_form_on_every_page_doesnt_stop_the_zip(bool compressed)
    {
        const int Pages = 1000;
        byte[] pdf = SameFormOnEveryPage(Pages, compressed, out int undrawn);
        List<FileEvent> events = Events(Zip(("doc.pdf", pdf, true), ("after.txt", Latin1($"card {TestCards.GeneratedVisa}\n"), true)),
            out FileScanResult result, expansion: 200); // less than in real scans, so the test needs less work

        List<FileEvent> found = Findings(events);
        Assert.Equal("after.txt", found[^1].Entry);
        for (int i = 1; i <= Pages; i++)
        {
            Assert.Contains(found, e => e.Entry == $"doc.pdf > page {i}" && e.Finding!.MaskedPan == "400012******9017"); // its own text, always
        }

        Assert.Contains(found, e => e.Entry == "doc.pdf > page 1" && e.Finding!.MaskedPan == "541234******1232"); // the form's
        Assert.Contains(found, e => e.Entry == $"doc.pdf > object {undrawn}"); // the third pass still runs
        FileEvent listed = Assert.Single(Skipped(events));
        Assert.Equal(NotScannedReason.ArchiveTooLarge, listed.Reason);
        Assert.Equal("doc.pdf", listed.Entry); // this PDF, not the ZIP
        Assert.Equal(2, result.ArchiveEntries);
        Assert.Equal(1, result.PdfsInside);
        Assert.Equal(Pages, result.PdfPages);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Pdfs_in_one_zip_share_the_limit_on_repeated_forms(bool compressed)
    {
        byte[] pdf = SameFormOnEveryPage(50, compressed, out _);
        const int Pdfs = 40;
        byte[] zip = Zip([.. Enumerable.Range(0, Pdfs).Select(i => ($"{i}.pdf", pdf, true)), ("after.txt", Latin1($"card {TestCards.GeneratedVisa}\n"), true)]);
        (FileScanner scanner, List<LockedBuffer> buffers) = Tracked(zip, expansion: 60);
        using (scanner)
        {
            var events = new List<FileEvent>();
            FileScanResult result = scanner.ScanEvents("a.zip", events.Add, CancellationToken.None);

            Assert.True(scanner.PdfRepeated <= zip.Length * 60L, $"{scanner.PdfRepeated} bytes repeated");
            Assert.True(Pdfs * 49L * 60_000 > zip.Length * 60L, "the test needs more repeats than the limit");
            Assert.Equal(Pdfs, result.PdfsInside);
            Assert.Equal(Pdfs * 50, result.PdfPages);
            List<FileEvent> found = Findings(events);
            Assert.Equal("after.txt", found[^1].Entry);
            for (int i = 0; i < Pdfs; i++)
            {
                Assert.Contains(found, e => e.Entry == $"{i}.pdf > page 1" && e.Finding!.MaskedPan == "541234******1232"); // each form once
                Assert.Contains(found, e => e.Entry == $"{i}.pdf > page 50");
            }

            List<string?> cut = [.. Skipped(events).Select(e => e.Entry)];
            Assert.All(Skipped(events), e => Assert.Equal(NotScannedReason.ArchiveTooLarge, e.Reason));
            Assert.Equal(cut.Distinct(), cut); // each once
            Assert.DoesNotContain("0.pdf", cut);
            Assert.Contains($"{Pdfs - 1}.pdf", cut);
            AssertCleared(scanner, buffers);
        }
    }

    // The expansion limit for the tests below, and so the limit on repeats: RepeatsBetween passes it.
    private const long FewRepeats = 60;

    private const string CardCharacters = "Card 0123456789";

    /// <summary>A page's content: <paramref name="card"/> drawn with the Chrome-style font resource <paramref name="font"/>.</summary>
    private static byte[] ChromeText(string font, string card) =>
        Latin1(Encoding.Latin1.GetString(ChromeStyleContent($"Card {card}")).Replace("/F4 ", font + " ", StringComparison.Ordinal));

    /// <summary>
    /// A PDF whose first page has the content <paramref name="first"/> and the last one <paramref name="last"/>, with
    /// 200 pages between them that draw <paramref name="form"/>, 60 KB long, and spend the limit on repeats.
    /// </summary>
    private static byte[] RepeatsBetween(PdfBuilder b, int form, string fonts, int first, int last)
    {
        int[] between = [.. Enumerable.Range(0, 200).Select(_ => b.AddStream("", Latin1("/X1 Do")))];
        return b.Build(b.Pages($"<</Font <<{fonts}>> /XObject <</X1 {form} 0 R>>>>", [first, .. between, last]));
    }

    [Fact]
    public void Font_map_two_fonts_share_is_read_after_another_pdf_spent_the_limit_on_repeats()
    {
        var b = new PdfBuilder();
        int map = 0;
        int f4 = b.ChromeStyleFont(CardCharacters, data => map = b.AddStream("", data));
        int f5 = b.ChromeStyleFont(CardCharacters, _ => map);
        byte[] statement = b.Build(b.Pages($"<</Font <</F4 {f4} 0 R /F5 {f5} 0 R>>>>",
            b.AddStream("", ChromeText("/F4", TestCards.GeneratedMastercard)), b.AddStream("", ChromeText("/F5", TestCards.GeneratedVisa))));
        List<FileEvent> events = Events(Zip(("repeats.pdf", SameFormOnEveryPage(200, true, out _), true), ("statement.pdf", statement, true)),
            out _, expansion: FewRepeats);

        FileEvent listed = Assert.Single(Skipped(events)); // not statement.pdf: nothing in it was left out
        Assert.Equal("repeats.pdf", listed.Entry);
        Assert.Equal(NotScannedReason.ArchiveTooLarge, listed.Reason);
        Assert.Equal([("statement.pdf > page 1", "541234******1232"), ("statement.pdf > page 2", "400012******9017")],
            Findings(events).Where(e => e.Entry!.StartsWith("statement", StringComparison.Ordinal)).Select(e => (e.Entry!, e.Finding!.MaskedPan)));
    }

    [Fact]
    public void Font_map_two_fonts_share_is_read_after_its_own_pdf_spent_the_limit_on_repeats()
    {
        var b = new PdfBuilder();
        b.Helvetica();
        int map = 0;
        int f4 = b.ChromeStyleFont(CardCharacters, data => map = b.AddStream("", data));
        int f5 = b.ChromeStyleFont(CardCharacters, _ => map);
        byte[] pdf = RepeatsBetween(b, b.AddStream("/Type /XObject /Subtype /Form", LargeForm()), $"/F1 1 0 R /F4 {f4} 0 R /F5 {f5} 0 R",
            b.AddStream("", ChromeText("/F4", TestCards.Mastercard)), b.AddStream("", ChromeText("/F5", TestCards.GeneratedVisa)));
        List<FileEvent> events = Events(Zip(("doc.pdf", pdf, true)), out _, expansion: FewRepeats);

        Assert.Equal("doc.pdf", Assert.Single(Skipped(events)).Entry); // for the form's text on later pages
        Assert.Contains(Findings(events), e => e.Entry == "doc.pdf > page 1" && e.Finding!.MaskedPan == "555555******4444");
        Assert.Contains(Findings(events), e => e.Entry == "doc.pdf > page 202" && e.Finding!.MaskedPan == "400012******9017");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Font_map_that_was_drawn_as_a_form_is_read_past_the_limit_on_repeats(bool compressed)
    {
        // The form every page draws is also the map of the last page's font.
        var b = new PdfBuilder();
        b.Helvetica();
        int form = 0;
        int f5 = b.ChromeStyleFont(CardCharacters, data =>
            form = b.AddStream("/Type /XObject /Subtype /Form", [.. LargeForm(), .. data], compressed ? "/FlateDecode" : null));
        byte[] pdf = RepeatsBetween(b, form, $"/F1 1 0 R /F5 {f5} 0 R",
            b.AddStream("", Latin1("BT ET")), b.AddStream("", ChromeText("/F5", TestCards.GeneratedVisa)));
        List<FileEvent> events = Events(Zip(("doc.pdf", pdf, true)), out _, expansion: FewRepeats);

        Assert.Equal("doc.pdf", Assert.Single(Skipped(events)).Entry);
        Assert.Contains(Findings(events), e => e.Entry == "doc.pdf > page 202" && e.Finding!.MaskedPan == "400012******9017");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Page_content_that_was_read_as_a_font_map_is_read_past_the_limit_on_repeats(bool compressed)
    {
        // The first page's font has the last page's content as its map.
        var b = new PdfBuilder();
        b.Helvetica();
        int content = 0;
        int f4 = b.ChromeStyleFont(CardCharacters, data =>
            content = b.AddStream("", [.. Latin1($"BT /F1 12 Tf ({TestCards.GeneratedVisa}) Tj ET\n"), .. data], compressed ? "/FlateDecode" : null));
        byte[] pdf = RepeatsBetween(b, b.AddStream("/Type /XObject /Subtype /Form", LargeForm()), $"/F1 1 0 R /F4 {f4} 0 R",
            b.AddStream("", ChromeText("/F4", TestCards.Mastercard)), content);
        List<FileEvent> events = Events(Zip(("doc.pdf", pdf, true)), out _, expansion: FewRepeats);

        Assert.Equal("doc.pdf", Assert.Single(Skipped(events)).Entry);
        Assert.Contains(Findings(events), e => e.Entry == "doc.pdf > page 1" && e.Finding!.MaskedPan == "555555******4444");
        Assert.Contains(Findings(events), e => e.Entry == "doc.pdf > page 202" && e.Finding!.MaskedPan == "400012******9017");
    }

    [Fact]
    public void First_copies_of_uncompressed_content_dont_count_toward_the_limit()
    {
        // Every page has its own uncompressed content. It was counted when the PDF was decompressed.
        var b = new PdfBuilder();
        b.Helvetica();
        int[] contents = [.. Enumerable.Range(0, 50).Select(_ => b.AddStream("", Latin1($"BT /F1 12 Tf ({TestCards.GeneratedVisa}) Tj ET" + new string(' ', 20_000)), filter: null))];
        byte[] pdf = b.Build(b.Pages(F1, contents));
        byte[] zip = Zip(("doc.pdf", pdf, true));
        List<FileEvent> events = Events(zip, out FileScanResult result, expansion: (pdf.Length * 3L / 2) / zip.Length);

        Assert.Empty(Skipped(events));
        Assert.Equal(50, Findings(events).Count);
        Assert.Equal(pdf.Length, result.Bytes);
    }

    [Fact]
    public void Content_shared_by_pages_is_read_once_when_repeats_pass_the_limit()
    {
        // 200 pages share one content stream and have one each of their own.
        var b = new PdfBuilder();
        b.Helvetica();
        int shared = b.AddStream("", Latin1($"BT /F1 12 Tf ({TestCards.GeneratedMastercard}) Tj ET\n" + string.Concat(Enumerable.Range(0, 5000).Select(i => $"{i * 7919 % 613} {i * 104729 % 797} l\n"))));
        int tree = b.Reserve();
        var kids = new StringBuilder();
        for (int i = 0; i < 200; i++)
        {
            int own = b.AddStream("", Latin1($"BT /F1 12 Tf ({TestCards.GeneratedVisa}) Tj ET"));
            kids.Append($"{b.Add($"<</Type /Page /Parent {tree} 0 R /Contents [{shared} 0 R {own} 0 R]>>")} 0 R ");
        }

        b.Set(tree, $"<</Type /Pages /Resources {F1} /Count 200 /Kids [{kids}]>>");
        byte[] pdf = b.Build(b.Add($"<</Type /Catalog /Pages {tree} 0 R>>"));
        List<FileEvent> events = Events(Zip(("doc.pdf", pdf, true)), out FileScanResult result, expansion: 100);

        Assert.Equal(200, Findings(events).Count(e => e.Finding!.MaskedPan == "400012******9017"));
        Assert.InRange(Findings(events).Count(e => e.Finding!.MaskedPan == "541234******1232"), 1, 199);
        Assert.Equal("doc.pdf", Assert.Single(Skipped(events)).Entry);
        Assert.Equal(200, result.PdfPages);
    }

    [Fact]
    public void Copies_of_a_form_in_a_pdf_in_a_zip_dont_count_as_bytes_scanned()
    {
        byte[] pdf = OnePage(content: string.Concat(Enumerable.Repeat("/X1 Do ", 20)), resources: "<</XObject <</X1 3 0 R>>>>",
            more: b => b.AddStream("/Type /XObject /Subtype /Form", Latin1("BT ET " + new string(' ', 100_000)), filter: null));
        Events(Zip(("doc.pdf", pdf, false)), out FileScanResult result);
        Assert.True(result.Bytes < pdf.Length + 1000, $"{result.Bytes} bytes for a {pdf.Length}-byte PDF");
        Assert.True(result.Bytes >= pdf.Length, $"{result.Bytes} bytes for a {pdf.Length}-byte PDF");
    }

    [Fact]
    public void Damaged_zips_holding_pdfs_never_crash_the_scanner()
    {
        // 2,000 ZIPs holding a stored and a compressed PDF, with random bytes changed or cut short. Each must end as
        // scanned or not scanned, never as an unexpected error, with every buffer cleared afterwards.
        byte[] good = Zip(
            ("stored.pdf", OnePage(b => b.Add($"<</FT /Tx /V ({TestCards.GeneratedMastercard})>>")), false),
            ("packed.pdf", WithAttachedZip(out _), true));
        var random = new Random(2026);
        var errors = new List<string>();
        for (int i = 0; i < 2000; i++)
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

            Events(zip, out FileScanResult r);
            if (r.Outcome == FileOutcome.Error)
            {
                errors.Add($"{i}: {r.Error!.GetType().Name}: {r.Error.Message}");
            }
        }

        Assert.Empty(errors);
    }

    [Fact]
    public void Nothing_carries_over_from_one_file_to_the_next()
    {
        // Each file leaves something different behind: a spent limit, a listed problem, counts. Whatever a scanner read
        // before, the next file must give what a new scanner gives for it.
        byte[] damaged = Flate(Latin1(string.Concat(Enumerable.Range(0, 3000).Select(i => $"BT ({i * 7919 % 1009}) Tj ET\n"))));
        damaged.AsSpan(damaged.Length / 2, 8).Fill(0xFF);
        byte[] text = Latin1($"BT /F1 12 Tf ({TestCards.GeneratedVisa}) Tj ET");
        (string Name, byte[] Data, NotScannedReason? Listed)[] files =
        [
            ("clean PDF", OnePage(), null),
            ("clean ZIP", Zip(("a.pdf", WithAttachedZip(out _), true), ("b.txt", Latin1($"card {TestCards.GeneratedVisa}\n"), true)), null),
            ("clean gzip", Gzip(OnePage()), null),
            ("plain text", Latin1($"card {TestCards.GeneratedVisa}\n"), null),
            ("damaged page", PageWith("/Filter /FlateDecode", damaged), NotScannedReason.Damaged),
            ("unsupported page", PageWith("/Filter /RunLengthDecode", text), NotScannedReason.UnsupportedCompression),
            ("needs a password", EncryptedPdf(Encryption("aes-128", "secret")), NotScannedReason.Encrypted),
            ("repeats spent", Zip(("a.pdf", SameFormOnEveryPage(30, true, out _), true)), NotScannedReason.ArchiveTooLarge),
            ("bomb", Zip(("a.pdf", OnePage(b => b.AddStream("", new byte[200_000])), false)), NotScannedReason.ArchiveTooLarge),
        ];

        byte[] current = [];
        FileScanner Create() => new(_ => new MemoryStream(current, writable: false)) { ExpansionLimit = FewRepeats };
        (FileScanResult Result, List<FileEvent> Events) Scan(FileScanner scanner, byte[] file)
        {
            current = file;
            var events = new List<FileEvent>();
            return (scanner.ScanEvents("a", events.Add, CancellationToken.None), events);
        }

        using FileScanner reused = Create();
        foreach ((string name, byte[] data, NotScannedReason? listed) in files)
        {
            using FileScanner fresh = Create();
            (FileScanResult result, List<FileEvent> events) = Scan(fresh, data);
            Assert.Equal(listed, Skipped(events).Select(e => (NotScannedReason?)e.Reason).SingleOrDefault());

            foreach ((string before, byte[] earlier, _) in files)
            {
                Scan(reused, earlier);
                (FileScanResult again, List<FileEvent> eventsAgain) = Scan(reused, data);
                Assert.True(result == again, $"{name} after {before}: {again}, not {result}");
                Assert.True(events.SequenceEqual(eventsAgain), $"{name} after {before}: other findings or problems listed");
            }
        }
    }

    /// <summary>A one-page PDF whose content is <paramref name="data"/> as it is, with <paramref name="filter"/> in its dictionary.</summary>
    private static byte[] PageWith(string filter, byte[] data)
    {
        var b = new PdfBuilder();
        b.Helvetica();
        int c = b.AddStream(filter, data, filter: null);
        return b.Build(b.Pages(F1, c));
    }
}
