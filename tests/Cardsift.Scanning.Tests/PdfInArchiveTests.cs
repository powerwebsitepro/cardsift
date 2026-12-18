using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Cardsift.Detection;
using static Cardsift.Scanning.Tests.PdfBuilder;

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
            Assert.True(scanner.Buffer.IndexOfAnyExcept((byte)0) < 0, "read buffer not cleared");
            Assert.All(buffers, b =>
            {
                Assert.True(b.IsDisposed, "locked buffer not freed");
                Assert.True(b.Storage.IndexOfAnyExcept((byte)0) < 0, "locked buffer not cleared");
            });
            return events;
        }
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
        byte[] gzip;
        using (var memory = new MemoryStream())
        {
            int damage;
            using (var z = new GZipStream(memory, CompressionLevel.Optimal, leaveOpen: true))
            {
                z.Write(pdf, 0, FileScanner.BufferSize + 5000);
                z.Flush(); // ends the block: what follows starts a new one
                damage = (int)memory.Length;
                z.Write(pdf, FileScanner.BufferSize + 5000, pdf.Length - FileScanner.BufferSize - 5000);
            }

            gzip = memory.ToArray();
            gzip[damage] = 0x07; // a last block of type 3, which doesn't exist
        }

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
        // Stored, so the ZIP gives the PDF in full reads: the copy stops at the limit, the next 1 MB is in the read
        // buffer, and the rest is read after it. A number runs across each of those points.
        Encoding e = encoding == "utf-8" ? Encoding.UTF8 : Encoding.Unicode;
        int before = e.GetByteCount(TestCards.GeneratedVisa) / 2;
        int limit = FileScanner.BufferSize + (64 << 10);
        byte[] pdf = NumbersAcross(e, before, limit, limit + FileScanner.BufferSize, limit + FileScanner.BufferSize + 4000);
        List<FileEvent> events = Events(Zip(("doc.pdf", pdf, false)), out FileScanResult result, pdfLimit: limit);

        List<FileEvent> found = Findings(events);
        Assert.Equal([limit - before, limit + FileScanner.BufferSize - before, limit + FileScanner.BufferSize + 4000L - before],
            found.Select(f => f.Finding!.ByteOffset));
        Assert.All(found, f => Assert.Equal("doc.pdf", f.Entry));
        Assert.All(found, f => Assert.Equal(encoding, f.Finding!.Encoding.ToReportName()));
        Assert.Equal(NotScannedReason.Container, Assert.Single(Skipped(events)).Reason);
        Assert.Equal(pdf.Length, result.Bytes);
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
}
