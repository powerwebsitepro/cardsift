using System.Text;
using System.Text.Json;
using Cardsift.Pdf;
using Cardsift.Pdf.Tests;
using static Cardsift.Pdf.Tests.PdfBuilder;

namespace Cardsift.Scanning.Tests;

/// <summary>Reading PDF files: page text, other streams and the raw file, see FileScanner.Pdf.cs.</summary>
public class PdfTests
{
    private const string F1 = "<</Font <</F1 1 0 R>>>>";

    private static ScanResult Run(TempFolder t) => Scanner.Run(new ScanOptions
    {
        Targets = [t.Data],
        BackgroundMode = false,
        OutputRoot = t.Output,
        RunMode = RunMode.StandardUser,
        BackupRightsOverride = false,
    }, null, CancellationToken.None);

    private static string? Entry(JsonElement e) => e.TryGetProperty("entry", out JsonElement v) ? v.GetString() : null;

    /// <summary>A one-page PDF with a Helvetica font as /F1 (object 1) and the given page content.</summary>
    private static byte[] OnePage(string content, string? filter = "/FlateDecode", Action<PdfBuilder>? more = null, string resources = F1)
    {
        var b = new PdfBuilder();
        b.Helvetica();
        int c = b.AddStream("", Latin1(content), filter);
        more?.Invoke(b);
        return b.Build(b.Pages(resources, c));
    }

    /// <summary>Scans one PDF; the report is read before the temporary folder goes.</summary>
    private static (ScanResult Result, List<JsonElement> Findings) ScanOne(byte[] pdf) => ScanOne(pdf, out _);

    private static (ScanResult Result, List<JsonElement> Findings) ScanOne(byte[] pdf, out List<JsonElement> records)
    {
        using var t = new TempFolder();
        t.WriteBytes("doc.pdf", pdf);
        ScanResult r = Run(t);
        records = [.. File.ReadAllLines(r.ReportPath).Select(l => JsonElement.Parse(l))];
        return (r, Of(records, "finding"));
    }

    private static List<JsonElement> Of(List<JsonElement> records, string type) =>
        [.. records.Where(e => e.GetProperty("type").GetString() == type)];

    private static List<FileEvent> Events(byte[] pdf, Func<FileScanner>? create = null) => Events(pdf, out _, create);

    private static List<FileEvent> Events(byte[] pdf, out FileScanResult result, Func<FileScanner>? create = null)
    {
        using var t = new TempFolder();
        string path = t.WriteBytes("doc.pdf", pdf);
        using FileScanner scanner = create?.Invoke() ?? new FileScanner();
        var events = new List<FileEvent>();
        result = scanner.ScanEvents(path, events.Add, CancellationToken.None);
        Assert.True(scanner.Buffer.IndexOfAnyExcept((byte)0) < 0, "read buffer not cleared");
        return events;
    }

    private static string Masked(JsonElement finding) => finding.GetProperty("masked").GetString()!;

    [Fact]
    public void Text_in_a_compressed_page_is_found_with_the_page_as_entry()
    {
        (ScanResult r, List<JsonElement> findings) = ScanOne(OnePage($"BT /F1 12 Tf 72 720 Td (Card: {TestCards.GeneratedVisa}) Tj ET"), out List<JsonElement> records);

        Assert.Equal(ScanStatus.Complete, r.Status);
        JsonElement f = Assert.Single(findings);
        Assert.Equal("page 1", Entry(f));
        Assert.Equal(1, f.GetProperty("line").GetInt64());
        Assert.Equal("high", f.GetProperty("level").GetString());
        Assert.Equal(1, r.PdfsOpened);
        Assert.Equal(1, r.PdfPagesScanned);
        Assert.Equal(0, r.Containers);
        Assert.Equal(0, r.NotScanned);
        Assert.Equal("page 1", Assert.Single(r.FindingFiles).FirstEntry);

        JsonElement summary = Assert.Single(Of(records, "summary"));
        Assert.Equal(1, summary.GetProperty("pdfs_opened").GetInt64());
        Assert.Equal(1, summary.GetProperty("pdf_pages_scanned").GetInt64());
    }

    [Fact]
    public void Chrome_style_glyph_numbers_drawn_one_by_one_are_found()
    {
        // As Edge printed it in December 2026: glyph numbers in a composite font, a /ToUnicode map, and runs of the same
        // digit drawn on their own. Neither the raw file nor the decompressed content has the digits as text.
        string text = $"Order 1234. Card: {Grouped(TestCards.GeneratedVisa)} exp 12/29";
        var b = new PdfBuilder();
        int font = b.ChromeStyleFont(new string([.. text.Distinct()]));
        int content = b.AddStream("", ChromeStyleContent(text));
        byte[] pdf = b.Build(b.Pages($"<</Font <</F4 {font} 0 R>>>>", content));

        (ScanResult r, List<JsonElement> findings) = ScanOne(pdf);

        JsonElement f = Assert.Single(findings);
        Assert.Equal("page 1", Entry(f));
        Assert.Equal("400012******9017", Masked(f));
        Assert.Equal(0, r.NotScanned);
    }

    private static string Grouped(string pan) => string.Join(" ", pan.Chunk(4).Select(c => new string(c)));

    [Fact]
    public void Number_split_by_kerning_in_a_TJ_array_is_found()
    {
        string pan = TestCards.GeneratedVisa;
        (_, List<JsonElement> findings) = ScanOne(OnePage($"BT /F1 12 Tf 72 720 Td [({pan[..6]}) -12 ({pan[6..11]}) 8 ({pan[11..]})] TJ ET"));
        Assert.Equal("page 1", Entry(Assert.Single(findings)));
    }

    [Fact]
    public void Number_drawn_in_pieces_at_the_right_places_is_joined()
    {
        // Helvetica digits are 556 units: 6 digits at 10 pt end 33.36 pt to the right.
        string pan = TestCards.GeneratedVisa;
        (_, List<JsonElement> findings) = ScanOne(OnePage($"BT /F1 10 Tf 100 700 Td ({pan[..6]}) Tj 33.36 0 Td ({pan[6..]}) Tj ET"));
        Assert.Single(findings);
    }

    [Fact]
    public void A_gap_without_a_space_glyph_becomes_a_space()
    {
        // Two table columns: the numbers must not run together into one 32-digit run.
        (_, List<JsonElement> findings) = ScanOne(OnePage(
            $"BT /F1 10 Tf 50 700 Td ({TestCards.GeneratedVisa}) Tj 200 0 Td ({TestCards.GeneratedMastercard}) Tj ET"));
        Assert.Equal(["400012******9017", "541234******1232"], findings.Select(Masked));
    }

    [Fact]
    public void A_new_line_starts_a_new_line_of_text()
    {
        (_, List<JsonElement> findings) = ScanOne(OnePage(
            $"BT /F1 10 Tf 14 TL 50 700 Td (Card:) Tj T* ({TestCards.GeneratedVisa}) Tj ET"));
        Assert.Equal(2, Assert.Single(findings).GetProperty("line").GetInt64());
    }

    [Fact]
    public void Each_page_is_scanned_on_its_own()
    {
        var b = new PdfBuilder();
        b.Helvetica();
        int one = b.AddStream("", Latin1("BT /F1 12 Tf 72 720 Td (nothing here) Tj ET"));
        int two = b.AddStream("", Latin1($"BT /F1 12 Tf 72 720 Td ({TestCards.GeneratedVisa}) Tj ET"));
        int three = b.AddStream("", Latin1($"BT /F1 12 Tf 72 720 Td ({TestCards.GeneratedMastercard[..8]}) Tj ET"));
        int four = b.AddStream("", Latin1($"BT /F1 12 Tf 72 720 Td ({TestCards.GeneratedMastercard[8..]}) Tj ET"));
        (ScanResult r, List<JsonElement> findings) = ScanOne(b.Build(b.Pages(F1, one, two, three, four)));

        Assert.Equal("page 2", Entry(Assert.Single(findings))); // a number can't run from one page into the next
        Assert.Equal(4, r.PdfPagesScanned);
    }

    [Fact]
    public void Uncompressed_page_text_is_reported_once()
    {
        (_, List<JsonElement> findings) = ScanOne(OnePage($"BT /F1 12 Tf 72 720 Td ({TestCards.GeneratedVisa}) Tj ET", filter: null));
        Assert.Equal("page 1", Entry(Assert.Single(findings)));
    }

    [Fact]
    public void Card_numbers_outside_streams_are_found_in_the_raw_pass()
    {
        // A form field value in the file structure, uncompressed.
        (_, List<JsonElement> findings) = ScanOne(OnePage("BT ET", more: b => b.Add($"<</FT /Tx /T (card) /V ({TestCards.GeneratedVisa})>>")));
        JsonElement f = Assert.Single(findings);
        Assert.Null(Entry(f));
    }

    [Fact]
    public void Compressed_bytes_are_not_scanned_raw()
    {
        // Compressed data that happens to hold a card number, as in an image: only read decompressed (here, as noise).
        byte[] noise = Latin1(new string('x', 50));
        var b = new PdfBuilder();
        b.Helvetica();
        int c = b.AddStream("", Latin1("BT ET"));
        int image = b.Reserve();
        b.SetRaw(image, [.. Latin1($"<</Type /XObject /Subtype /Image /Width 1 /Height 1 /Filter /FlateDecode /Length {noise.Length + 16}>>\nstream\n"),
            .. Latin1(TestCards.GeneratedVisa), .. noise, .. Latin1("\nendstream")]);
        (_, List<JsonElement> findings) = ScanOne(b.Build(b.Pages(F1, c)));
        Assert.Empty(findings);
    }

    [Fact]
    public void Form_field_values_in_object_streams_are_found()
    {
        // Newer files keep most objects compressed in object streams, the page tree and field values included.
        var b = new PdfBuilder();
        int font = b.Reserve();
        int content = b.AddStream("", Latin1("BT /F1 12 Tf 72 720 Td (Invoice) Tj ET"));
        int pages = b.Reserve();
        int page = b.Reserve();
        int catalog = b.Reserve();
        int field = b.Reserve();
        string[] bodies =
        [
            "<</Type /Font /Subtype /Type1 /BaseFont /Helvetica>>",
            $"<</Type /Pages /Count 1 /Kids [{page} 0 R]>>",
            $"<</Type /Page /Parent {pages} 0 R /Resources <</Font <</F1 {font} 0 R>>>> /Contents {content} 0 R>>",
            $"<</Type /Catalog /Pages {pages} 0 R>>",
            $"<</FT /Tx /T (card) /V ({TestCards.GeneratedVisa})>>",
        ];
        int[] numbers = [font, pages, page, catalog, field];
        var header = new StringBuilder();
        var body = new StringBuilder();
        for (int i = 0; i < bodies.Length; i++)
        {
            header.Append($"{numbers[i]} {body.Length} ");
            body.Append(bodies[i]).Append('\n');
        }

        int objStm = b.AddStream($"/Type /ObjStm /N {bodies.Length} /First {header.Length}", Latin1(header.ToString() + body));
        (ScanResult r, List<JsonElement> findings) = ScanOne(b.Build(catalog));

        Assert.Equal(1, r.PdfPagesScanned);
        Assert.Equal($"object {objStm}", Entry(Assert.Single(findings)));
    }

    // An object number, a position and the next object number, which together pass the card checks (Diners Club, 4-6-4).
    private static string PositionTableNumber() => Enumerable.Range(104_200, 100).Select(position => $"3055 {position} 3056")
        .First(n => Detection.DetectionSession.Scan(Latin1(n)).Count == 1);

    [Theory]
    [InlineData("/FlateDecode")]
    [InlineData(null)] // uncompressed: read in the raw pass, where the table isn't known
    public void Number_in_an_object_streams_position_table_is_low(string? filter)
    {
        // The field value after the table has the same digits, and stays high.
        string number = PositionTableNumber();
        string table = $"3054 0 {number} 104377 ";
        var b = new PdfBuilder();
        b.Helvetica();
        int c = b.AddStream("", Latin1("BT ET"));
        int objStm = b.AddStream($"/Type /ObjStm /N 3 /First {table.Length}", Latin1($"{table}<</FT /Tx /V ({number})>>"), filter);
        (_, List<JsonElement> findings) = ScanOne(b.Build(b.Pages(F1, c)));

        Assert.Equal(2, findings.Count);
        Assert.Equal(filter is null ? ["high", "high"] : ["low", "high"], findings.Select(f => f.GetProperty("level").GetString()));
        if (filter is not null)
        {
            Assert.All(findings, f => Assert.Equal($"object {objStm}", Entry(f)));
            Assert.Equal(["number_list"], findings[0].GetProperty("evidence").EnumerateArray().Select(e => e.GetString()));
            Assert.Empty(findings[1].GetProperty("evidence").EnumerateArray());
        }
    }

    [Fact]
    public void Numbers_that_look_like_a_position_table_in_page_text_stay_high()
    {
        (_, List<JsonElement> findings) = ScanOne(OnePage($"BT /F1 12 Tf 72 720 Td (3054 0 {PositionTableNumber()} 104377) Tj ET"));
        Assert.Equal("high", Assert.Single(findings).GetProperty("level").GetString());
    }

    [Theory]
    [InlineData("<</Type /Font /Subtype /CIDFontType2 /W[3[250 333]{0}[600]]>>")]
    [InlineData("<</S /P /K[{0}]>>")]
    public void Number_in_a_width_table_or_structure_list_is_low(string format)
    {
        string number = string.Join(' ', TestCards.GeneratedVisa.Chunk(4).Select(g => new string(g)));
        string body = string.Format(System.Globalization.CultureInfo.InvariantCulture, format, number);
        var b = new PdfBuilder();
        b.Helvetica();
        int c = b.AddStream("", Latin1("BT ET"));
        b.Add(body); // in the file itself, and in an object stream
        int objStm = b.AddStream("/Type /ObjStm /N 1 /First 5", Latin1("90 0 " + body));
        (_, List<JsonElement> findings) = ScanOne(b.Build(b.Pages(F1, c)));

        Assert.Equal([null, $"object {objStm}"], findings.Select(Entry));
        Assert.All(findings, f => Assert.Equal("low", f.GetProperty("level").GetString()));
    }

    [Fact]
    public void Text_replaced_by_an_update_is_still_found()
    {
        // An incremental update replaces the page's content; the old content stays in the file, and so does the number.
        var b = new PdfBuilder();
        b.Helvetica();
        int c = b.AddStream("", Latin1($"BT /F1 12 Tf 72 720 Td ({TestCards.GeneratedVisa}) Tj ET"));
        int root = b.Pages(F1, c);
        b.Updates.Add([.. Latin1($"{c} 0 obj\n"), .. Stream("", Latin1("BT /F1 12 Tf 72 720 Td (redacted) Tj ET")), .. Latin1("\nendobj\n")]);
        (_, List<JsonElement> findings) = ScanOne(b.Build(root));
        Assert.Equal($"object {c}", Entry(Assert.Single(findings)));
    }

    [Fact]
    public void Text_in_a_form_the_page_draws_is_page_text()
    {
        (_, List<JsonElement> findings) = ScanOne(OnePage("q 1 0 0 1 50 50 cm /X1 Do Q", resources: "<</Font <</F1 1 0 R>> /XObject <</X1 3 0 R>>>>",
            more: b => b.AddStream("/Type /XObject /Subtype /Form /BBox [0 0 200 50]", Latin1($"BT /F1 12 Tf 0 0 Td ({TestCards.GeneratedVisa}) Tj ET"))));
        Assert.Equal("page 1", Entry(Assert.Single(findings)));
    }

    [Fact]
    public void A_form_that_draws_itself_stops()
    {
        (ScanResult r, _) = ScanOne(OnePage("/X1 Do", resources: "<</XObject <</X1 3 0 R>>>>",
            more: b => b.AddStream("/Type /XObject /Subtype /Form /Resources <</XObject <</X1 3 0 R>>>>", Latin1("/X1 Do /X1 Do"))));
        Assert.Equal(ScanStatus.Complete, r.Status);
        Assert.Equal(0, r.ScanErrors);
    }

    [Fact]
    public void Filled_in_form_field_appearance_is_page_text()
    {
        var b = new PdfBuilder();
        b.Helvetica();
        int c = b.AddStream("", Latin1("BT /F1 12 Tf 72 720 Td (Payment form) Tj ET"));
        int ap = b.AddStream("/Type /XObject /Subtype /Form /BBox [0 0 200 20] /Resources <</Font <</F1 1 0 R>>>>",
            Latin1($"/Tx BMC BT /F1 10 Tf 2 5 Td ({TestCards.GeneratedVisa}) Tj ET EMC"));
        int annot = b.Add($"<</Type /Annot /Subtype /Widget /FT /Tx /Rect [100 100 300 120] /AP <</N {ap} 0 R>>>>");
        int pages = b.Reserve();
        int page = b.Add($"<</Type /Page /Parent {pages} 0 R /Resources {F1} /Contents {c} 0 R /Annots [{annot} 0 R]>>");
        b.Set(pages, $"<</Type /Pages /Count 1 /Kids [{page} 0 R]>>");
        (_, List<JsonElement> findings) = ScanOne(b.Build(b.Add($"<</Type /Catalog /Pages {pages} 0 R>>")));
        Assert.Equal("page 1", Entry(Assert.Single(findings)));
    }

    [Fact]
    public void Invisible_text_such_as_an_OCR_layer_is_found()
    {
        (_, List<JsonElement> findings) = ScanOne(OnePage($"BT 3 Tr /F1 12 Tf 72 720 Td ({TestCards.GeneratedVisa}) Tj ET"));
        Assert.Single(findings);
    }

    [Fact]
    public void Hex_strings_and_escapes_are_decoded()
    {
        string hex = Convert.ToHexString(Encoding.ASCII.GetBytes(TestCards.GeneratedVisa));
        (_, List<JsonElement> findings) = ScanOne(OnePage(
            $"BT /F1 12 Tf 72 720 Td <{hex}> Tj 0 -20 Td (\\065\\06412345678901232 \\(x\\)) Tj ET"));
        Assert.Equal(["400012******9017", "541234******1232"], findings.Select(Masked));
    }

    [Fact]
    public void Differences_map_glyph_names_to_digits()
    {
        // Codes A-P drawn with glyph names zero..nine: the digits are only in the font's encoding.
        string digits = TestCards.GeneratedVisa;
        string codes = new([.. digits.Select(d => (char)('A' + (d - '0')))]);
        var b = new PdfBuilder();
        b.Add("<</Type /Font /Subtype /Type1 /BaseFont /Custom /Encoding <</Differences [65 /zero /one /two /three /four /five /six /seven /eight /nine]>>>>");
        int c = b.AddStream("", Latin1($"BT /F1 12 Tf 72 720 Td ({codes}) Tj ET"));
        (_, List<JsonElement> findings) = ScanOne(b.Build(b.Pages(F1, c)));
        Assert.Single(findings);
    }

    [Fact]
    public void Simple_font_codes_stay_one_byte_when_its_map_says_two()
    {
        // Acrobat and InDesign write <0000> <FFFF> as the code space of a simple font's /ToUnicode map, with 1-byte codes.
        var b = new PdfBuilder();
        int font = b.Reserve(); // object 1, the /F1 of F1
        int map = b.AddStream("", Latin1("begincmap\n1 begincodespacerange\n<0000> <FFFF>\nendcodespacerange\n"
            + "1 beginbfrange\n<20> <7E> <0020>\nendbfrange\nendcmap\n"));
        b.Set(font, $"<</Type /Font /Subtype /TrueType /BaseFont /ABCDEF+ArialMT /Encoding /WinAnsiEncoding /ToUnicode {map} 0 R>>");
        int c = b.AddStream("", Latin1($"BT /F1 12 Tf 72 720 Td (Card {TestCards.GeneratedVisa}) Tj ET"));
        (_, List<JsonElement> findings) = ScanOne(b.Build(b.Pages(F1, c)));
        Assert.Single(findings);
    }

    [Fact]
    public void Inline_image_data_is_skipped()
    {
        (_, List<JsonElement> findings) = ScanOne(OnePage(
            $"BI /W 4 /H 1 /BPC 8 /CS /G ID \u0001) Tj (\u0002 EI BT /F1 12 Tf 72 720 Td ({TestCards.GeneratedVisa}) Tj ET"));
        Assert.Single(findings);
    }

    private static PdfEncryption Encryption(string kind, string password = "") => kind switch
    {
        "rc4-40" => PdfEncryption.Rc4(2, 40, password),
        "rc4-128" => PdfEncryption.Rc4(3, 128, password),
        "aes-128" => PdfEncryption.Aes128(userPassword: password),
        _ => PdfEncryption.Aes256(password),
    };

    /// <summary>
    /// An encrypted one-page PDF: a card number in the page's text, and another in a form field's value, a string in
    /// an object of its own.
    /// </summary>
    private static byte[] EncryptedPdf(PdfEncryption e, Action<PdfBuilder>? more = null)
    {
        var b = new PdfBuilder();
        b.Helvetica();
        int c = b.Reserve();
        b.SetRaw(c, e.Stream(c, "", Latin1($"BT /F1 12 Tf 72 720 Td ({TestCards.GeneratedVisa}) Tj ET")));
        int field = b.Reserve();
        b.Set(field, $"<</FT /Tx /T {e.String(field, "card")} /V {e.String(field, TestCards.GeneratedMastercard)}>>");
        more?.Invoke(b);
        int encrypt = b.Add($"<<{e.Dict}>>");
        return b.Build(b.Pages(F1, c), PdfEncryption.Trailer(encrypt));
    }

    [Theory]
    [InlineData("rc4-40")]
    [InlineData("rc4-128")]
    [InlineData("aes-128")]
    [InlineData("aes-256")]
    public void Encrypted_pdf_without_a_user_password_is_decrypted_and_read(string kind)
    {
        (ScanResult r, List<JsonElement> findings) = ScanOne(EncryptedPdf(Encryption(kind)), out List<JsonElement> records);

        Assert.Equal(2, findings.Count);
        Assert.Contains(findings, f => Entry(f) == "page 1" && Masked(f).EndsWith("9017", StringComparison.Ordinal));
        Assert.Contains(findings, f => Entry(f) is null && Masked(f).EndsWith("1232", StringComparison.Ordinal)); // the field, in the raw pass
        Assert.Empty(Of(records, "not_scanned"));
        Assert.Equal(1, r.PdfsOpened);
        Assert.Equal(1, r.PdfPagesScanned);
        Assert.Equal(ScanStatus.Complete, r.Status);
    }

    [Theory]
    [InlineData("rc4-128")]
    [InlineData("aes-256")]
    public void Encrypted_pdf_that_needs_a_password_is_scanned_raw_and_listed(string kind)
    {
        (ScanResult r, List<JsonElement> findings) = ScanOne(EncryptedPdf(Encryption(kind, "secret"),
            b => b.Add($"<</Info ({TestCards.GeneratedVisa})>>")), out List<JsonElement> records); // as if not encrypted

        Assert.Null(Entry(Assert.Single(findings)));
        Assert.Equal("encrypted", Assert.Single(Of(records, "not_scanned")).GetProperty("reason").GetString());
        Assert.Equal(0, r.PdfsOpened);
        Assert.Equal(0, r.Containers);
        Assert.Equal(ScanStatus.Complete, r.Status);
    }

    [Fact]
    public void Encrypted_object_stream_is_decrypted_and_read_in_the_third_pass()
    {
        PdfEncryption e = Encryption("aes-128");
        int objStm = 0;
        byte[] pdf = EncryptedPdf(e, b =>
        {
            objStm = b.Reserve();
            string body = $"<</FT /Tx /V ({TestCards.GeneratedVisa})>>"; // strings in an object stream aren't encrypted on their own
            b.SetRaw(objStm, e.Stream(objStm, "/Type /ObjStm /N 1 /First 5", Latin1("9 0  " + body)));
        });
        List<FileEvent> events = Events(pdf, out FileScanResult result); // also checks the read buffer, which held AES output
        Assert.Contains(events, ev => ev.Finding is not null && ev.Entry == $"object {objStm}");
        Assert.True(result.IsPdf);
    }

    [Fact]
    public void Metadata_left_unencrypted_is_read_as_it_is()
    {
        PdfEncryption e = PdfEncryption.Aes128(encryptMetadata: false);
        (_, List<JsonElement> findings) = ScanOne(EncryptedPdf(e,
            b => b.AddStream("/Type /Metadata /Subtype /XML", Latin1($"<x:xmpmeta>{TestCards.GeneratedVisa}</x:xmpmeta>"), filter: null)));
        Assert.Equal(3, findings.Count);
        Assert.Equal(2, findings.Count(f => Entry(f) is null)); // the field and the metadata
    }

    [Fact]
    public void Strings_under_the_identity_filter_are_left_as_they_are()
    {
        PdfEncryption e = PdfEncryption.Aes128(strF: "/Identity");
        (_, List<JsonElement> findings) = ScanOne(EncryptedPdf(e, b => b.Add($"<</FT /Tx /V ({TestCards.GeneratedVisa})>>")));
        Assert.Contains(findings, f => Entry(f) is null && Masked(f).EndsWith("9017", StringComparison.Ordinal));
        Assert.Contains(findings, f => Entry(f) == "page 1");
    }

    [Fact]
    public void Encrypted_literal_string_with_escapes_is_decrypted()
    {
        PdfEncryption e = Encryption("rc4-128");
        byte[] pdf = EncryptedPdf(e, b =>
        {
            int n = b.Reserve();
            byte[] cipher = e.Encrypt(n, Latin1(TestCards.GeneratedVisa));
            var literal = new StringBuilder();
            for (int i = 0; i < cipher.Length; i++)
            {
                byte c = cipher[i];
                literal.Append(i % 2 == 0 || c is (byte)'(' or (byte)')' or (byte)'\\' or (byte)'\r'
                    ? "\\" + Convert.ToString(c, 8).PadLeft(3, '0') // every other byte as an octal escape
                    : ((char)c).ToString());
            }

            b.SetRaw(n, [.. Latin1("<</FT /Tx /V ("), .. Latin1(literal.ToString()), .. Latin1(")>>")]);
        });
        (_, List<JsonElement> findings) = ScanOne(pdf);
        Assert.Contains(findings, f => Entry(f) is null && Masked(f).EndsWith("9017", StringComparison.Ordinal));
    }

    [Fact]
    public void Damaged_aes_string_doesnt_stop_the_pdf_being_read()
    {
        PdfEncryption e = Encryption("aes-256");
        (ScanResult r, List<JsonElement> findings) = ScanOne(EncryptedPdf(e, b => b.Add("<</V <0102030405> /W <> /X (\\001)>>")));
        Assert.Equal(2, findings.Count);
        Assert.Equal(1, r.PdfPagesScanned);
    }

    [Fact]
    public void Damaged_page_content_is_listed_once_with_a_count()
    {
        byte[] good = Flate(Latin1($"BT /F1 12 Tf 72 720 Td ({TestCards.GeneratedVisa}) Tj ET\n" + string.Concat(Enumerable.Range(0, 3000).Select(i => $"BT ({i * 7919 % 1009}) Tj ET\n"))));
        byte[] cut = [.. good];
        cut.AsSpan(good.Length / 2, 8).Fill(0xFF); // corrupt data: .NET reads a stream that's only cut short without complaint
        var b = new PdfBuilder();
        b.Helvetica();
        int one = b.Reserve();
        b.SetRaw(one, [.. Latin1($"<</Filter /FlateDecode /Length {cut.Length}>>\nstream\n"), .. cut, .. Latin1("\nendstream")]);
        int two = b.Reserve();
        b.SetRaw(two, [.. Latin1($"<</Filter /FlateDecode /Length {cut.Length}>>\nstream\n"), .. cut, .. Latin1("\nendstream")]);
        (ScanResult r, List<JsonElement> findings) = ScanOne(b.Build(b.Pages(F1, one, two)), out List<JsonElement> records);

        JsonElement ns = Assert.Single(Of(records, "not_scanned"));
        Assert.Equal("damaged", ns.GetProperty("reason").GetString());
        Assert.Equal("page 1", Entry(ns));
        Assert.Equal(2, ns.GetProperty("entries").GetInt32());
        Assert.Equal(["page 1", "page 2"], findings.Select(Entry)); // the start of each was still read
        Assert.Equal(ScanStatus.Complete, r.Status);
    }

    [Fact]
    public void Page_in_another_compression_is_listed_as_unsupported()
    {
        (ScanResult r, _) = ScanOne(OnePage("BT ET", filter: "/RunLengthDecode"), out List<JsonElement> records);
        JsonElement ns = Assert.Single(Of(records, "not_scanned"));
        Assert.Equal("unsupported_compression", ns.GetProperty("reason").GetString());
        Assert.Equal("page 1", Entry(ns));
        Assert.Equal(1, r.PdfsOpened);
        Assert.Equal(0, r.PdfPagesScanned); // its text wasn't read
    }

    [Fact]
    public void Page_with_a_part_in_another_compression_is_read_in_the_third_pass_only()
    {
        var b = new PdfBuilder();
        b.Helvetica();
        int good = b.AddStream("", Latin1($"BT /F1 12 Tf ({TestCards.GeneratedVisa}) Tj ET"));
        int other = b.AddStream("", Latin1("BT ET"), filter: "/RunLengthDecode");
        int tree = b.Reserve();
        int page = b.Add($"<</Type /Page /Parent {tree} 0 R /Contents [{good} 0 R {other} 0 R]>>");
        b.Set(tree, $"<</Type /Pages /Resources {F1} /Count 1 /Kids [{page} 0 R]>>");
        List<FileEvent> events = Events(b.Build(b.Add($"<</Type /Catalog /Pages {tree} 0 R>>")), out FileScanResult result);

        Assert.Equal($"object {good}", Assert.Single(events, e => e.Finding is not null).Entry); // found once, not as page text
        FileEvent skipped = Assert.Single(events, e => e.Finding is null);
        Assert.Equal(NotScannedReason.UnsupportedCompression, skipped.Reason);
        Assert.Equal("page 1", skipped.Entry);
        Assert.Equal(0, result.PdfPages);
    }

    [Fact]
    public void Page_whose_content_was_all_left_out_as_repeated_isnt_counted()
    {
        // 20 pages share their only content stream, and the limit on repeats has room for about five of them.
        var b = new PdfBuilder();
        b.Helvetica();
        int shared = b.AddStream("", Padded(Latin1($"BT /F1 12 Tf ({TestCards.GeneratedVisa}) Tj ET\n"), 100_000));
        byte[] pdf = b.Build(b.Pages(F1, [.. Enumerable.Repeat(shared, 20)]));
        List<FileEvent> events = Events(pdf, out FileScanResult result, () => new FileScanner { ExpansionLimit = 550_000 / pdf.Length });

        Assert.Single(events, e => e.Reason == NotScannedReason.ArchiveTooLarge);
        Assert.InRange(result.PdfPages, 2, 10);
        Assert.Equal(result.PdfPages, events.Count(e => e.Finding is not null)); // one finding for each page counted
    }

    [Fact]
    public void Pdf_that_expands_too_much_stops_as_too_large()
    {
        byte[] pdf = OnePage("BT ET " + new string(' ', 200_000));
        List<FileEvent> events = Events(pdf, out FileScanResult result, () => new FileScanner { ExpansionLimit = 2 });
        Assert.Equal(NotScannedReason.ArchiveTooLarge, Assert.Single(events).Reason);
        Assert.True(result.IsPdf);
    }

    [Fact]
    public void Larger_pdf_is_scanned_raw_and_listed_as_a_container()
    {
        byte[] pdf = OnePage($"BT /F1 12 Tf 72 720 Td ({TestCards.GeneratedVisa}) Tj ET", filter: null);
        List<FileEvent> events = Events(pdf, out FileScanResult result, () => new FileScanner { PdfLimit = pdf.Length - 1 });
        Assert.NotNull(Assert.Single(events).Finding); // found raw, as before
        Assert.True(result.IsContainer);
        Assert.False(result.IsPdf);
    }

    [Fact]
    public void Pdf_is_scanned_raw_when_memory_cant_be_locked()
    {
        byte[] pdf = OnePage($"BT /F1 12 Tf 72 720 Td ({TestCards.GeneratedVisa}) Tj ET", filter: null);
        List<FileEvent> events = Events(pdf, out FileScanResult result, () => new FileScanner { CreateLockedBuffer = _ => null });
        FileEvent e = Assert.Single(events);
        Assert.NotNull(e.Finding);
        Assert.Null(e.Entry);
        Assert.True(result.IsContainer);
        Assert.True(result.PdfNotLocked);
    }

    [Fact]
    public void Page_listed_as_a_container_when_its_content_cant_be_locked()
    {
        // The file itself gets a locked buffer; the decoded page doesn't.
        byte[] pdf = OnePage($"BT /F1 12 Tf 72 720 Td ({TestCards.GeneratedVisa}) Tj ET");
        int calls = 0;
        List<FileEvent> events = Events(pdf, out FileScanResult result,
            () => new FileScanner { CreateLockedBuffer = size => ++calls == 1 ? LockedBuffer.TryCreate(size) : null });
        FileEvent e = Assert.Single(events, e => e.Finding is null);
        Assert.Equal(NotScannedReason.Container, e.Reason);
        Assert.Equal("page 1", e.Entry);
        Assert.True(result.NestedNotLocked > 0);
        Assert.Equal("object 2", Assert.Single(events, e => e.Finding is not null).Entry); // read in pass 3 instead
    }

    [Fact]
    public void Uncompressed_form_that_cant_be_locked_is_read_in_the_third_pass()
    {
        // The file and the page get locked buffers; the form doesn't.
        int form = 0;
        byte[] pdf = OnePage("/X1 Do", resources: "<</Font <</F1 1 0 R>> /XObject <</X1 3 0 R>>>>",
            more: b => form = b.AddStream("/Type /XObject /Subtype /Form", Latin1($"BT /F1 12 Tf ({TestCards.GeneratedVisa}) Tj ET"), filter: null));
        int calls = 0;
        List<FileEvent> events = Events(pdf, () => new FileScanner { CreateLockedBuffer = size => ++calls <= 2 ? LockedBuffer.TryCreate(size) : null });
        Assert.Equal($"object {form}", Assert.Single(events, e => e.Finding is not null).Entry);
        FileEvent ns = Assert.Single(events, e => e.Finding is null);
        Assert.Equal(NotScannedReason.Container, ns.Reason);
        Assert.Equal("page 1", ns.Entry);
    }

    [Fact]
    public void Object_stream_that_cant_be_locked_is_still_read_and_the_pdf_listed_once()
    {
        var b = new PdfBuilder();
        b.Helvetica();
        int c = b.AddStream("", Latin1("BT ET"));
        string body = $"<</FT /Tx /V ({TestCards.GeneratedVisa})>>";
        int objStm = b.AddStream("/Type /ObjStm /N 1 /First 5", Latin1("9 0 " + " " + body));
        byte[] pdf = b.Build(b.Pages(F1, c));
        int calls = 0;
        List<FileEvent> events = Events(pdf, () => new FileScanner { CreateLockedBuffer = size => ++calls == 1 ? LockedBuffer.TryCreate(size) : null });
        Assert.Equal($"object {objStm}", Assert.Single(events, e => e.Finding is not null).Entry);
        Assert.Contains(events, e => e.Reason == NotScannedReason.Container && e.Entry is null);
    }

    [Fact]
    public void Copies_of_an_uncompressed_form_dont_count_as_bytes_scanned()
    {
        byte[] pdf = OnePage(string.Concat(Enumerable.Repeat("/X1 Do ", 20)), resources: "<</XObject <</X1 3 0 R>>>>",
            more: b => b.AddStream("/Type /XObject /Subtype /Form", Latin1("BT ET " + new string(' ', 100_000)), filter: null));
        Events(pdf, out FileScanResult result);
        Assert.True(result.Bytes < pdf.Length + 1000, $"{result.Bytes} bytes for a {pdf.Length}-byte file");
    }

    [Fact]
    public void All_locked_buffers_are_cleared_and_freed()
    {
        var buffers = new List<LockedBuffer>();
        byte[] pdf = OnePage("q /X1 Do Q", resources: "<</Font <</F1 1 0 R>> /XObject <</X1 3 0 R>>>>",
            more: b => b.AddStream("/Type /XObject /Subtype /Form", Latin1($"BT /F1 12 Tf ({TestCards.GeneratedVisa}) Tj ET")));
        List<FileEvent> events = Events(pdf, () => new FileScanner
        {
            CreateLockedBuffer = size =>
            {
                LockedBuffer? b = LockedBuffer.TryCreate(size);
                if (b is not null)
                {
                    buffers.Add(b);
                }

                return b;
            },
        });

        Assert.Single(events);
        Assert.True(buffers.Count >= 3); // the file, the page, the form
        Assert.All(buffers, b =>
        {
            Assert.True(b.IsDisposed, "locked buffer not freed");
            Assert.True(b.Storage.IndexOfAnyExcept((byte)0) < 0, "locked buffer not cleared");
        });
    }

    [Fact]
    public void Negative_offset_in_an_object_stream_doesnt_stop_the_raw_pass()
    {
        var b = new PdfBuilder();
        b.Helvetica();
        int c = b.AddStream("", Latin1("BT ET"));
        b.AddStream("/Type /ObjStm /N 1 /First 5", Latin1("5 -3 <</A 1>>"));
        b.Add($"<</FT /Tx /V ({TestCards.GeneratedVisa})>>");
        (ScanResult r, List<JsonElement> findings) = ScanOne(b.Build(b.Pages(F1, c)));
        Assert.Null(Entry(Assert.Single(findings)));
        Assert.Equal(0, r.ScanErrors);
        Assert.Equal(ScanStatus.Complete, r.Status);
    }

    [Fact]
    public void Uncompressed_form_the_page_draws_is_reported_once()
    {
        (_, List<JsonElement> findings) = ScanOne(OnePage("/X1 Do", resources: "<</Font <</F1 1 0 R>> /XObject <</X1 3 0 R>>>>",
            more: b => b.AddStream("/Type /XObject /Subtype /Form", Latin1($"BT /F1 12 Tf ({TestCards.GeneratedVisa}) Tj ET"), filter: null)));
        Assert.Equal("page 1", Entry(Assert.Single(findings)));
    }

    [Fact]
    public void Uncompressed_annotation_appearance_is_reported_once()
    {
        // Written without /Subtype /Form, as some form-filling tools do, and listed on the page many times.
        var b = new PdfBuilder();
        b.Helvetica();
        int c = b.AddStream("", Latin1("BT ET"));
        int ap = b.AddStream("/BBox [0 0 200 20] /Resources <</Font <</F1 1 0 R>>>>",
            Latin1($"BT /F1 10 Tf 2 5 Td ({TestCards.GeneratedVisa}) Tj ET"), filter: null);
        int annot = b.Add($"<</Type /Annot /Subtype /Widget /AP <</N {ap} 0 R>>>>");
        int pages = b.Reserve();
        string list = string.Join(" ", Enumerable.Repeat($"{annot} 0 R", 10_000));
        int page = b.Add($"<</Type /Page /Parent {pages} 0 R /Resources {F1} /Contents {c} 0 R /Annots [{list}]>>");
        b.Set(pages, $"<</Type /Pages /Count 1 /Kids [{page} 0 R]>>");
        (_, List<JsonElement> findings) = ScanOne(b.Build(b.Add($"<</Type /Catalog /Pages {pages} 0 R>>")));
        Assert.Equal("page 1", Entry(Assert.Single(findings)));
    }

    [Fact]
    public void Uncompressed_form_no_page_draws_is_read_once_as_an_object()
    {
        int form = 0;
        (_, List<JsonElement> findings) = ScanOne(OnePage("BT ET",
            more: b => form = b.AddStream("/Type /XObject /Subtype /Form", Latin1($"BT /F1 12 Tf ({TestCards.GeneratedVisa}) Tj ET"), filter: null)));
        Assert.Equal($"object {form}", Entry(Assert.Single(findings)));
    }

    [Fact]
    public void Uncompressed_form_drawn_many_times_counts_toward_the_expansion_limit()
    {
        string draws = string.Concat(Enumerable.Repeat("/X1 Do ", 2000));
        byte[] pdf = OnePage(draws, resources: "<</XObject <</X1 3 0 R>>>>",
            more: b => b.AddStream("/Type /XObject /Subtype /Form", Latin1("BT ET " + new string(' ', 50_000)), filter: null));
        List<FileEvent> events = Events(pdf, () => new FileScanner { ExpansionLimit = 10 });
        Assert.Contains(events, e => e.Reason == NotScannedReason.ArchiveTooLarge);
    }

    /// <summary>A page with 50 fonts, whose maps <paramref name="addMap"/> adds (it's called with 0 to 49).</summary>
    private static byte[] FiftyFonts(Func<PdfBuilder, int, int> addMap)
    {
        var b = new PdfBuilder();
        var fonts = new StringBuilder();
        var text = new StringBuilder("BT ");
        for (int i = 0; i < 50; i++)
        {
            int f = b.Add($"<</Type /Font /Subtype /Type1 /BaseFont /Helvetica /ToUnicode {addMap(b, i)} 0 R>>");
            fonts.Append($"/F{i} {f} 0 R ");
            text.Append($"/F{i} 12 Tf (x) Tj ");
        }

        int c = b.AddStream("", Latin1(text + "ET"));
        return b.Build(b.Pages($"<</Font <<{fonts}>>>>", c));
    }

    [Fact]
    public void Font_maps_count_toward_the_expansion_limit()
    {
        // 50 fonts have a map each that decodes to 100 KB. They're decoded for the fonts and again in the third pass,
        // 10 MB in all: past the limit of 7.5 MB only when both count.
        byte[] pdf = FiftyFonts((b, _) => b.AddStream("", Latin1(new string(' ', 100_000))));
        List<FileEvent> events = Events(pdf, () => new FileScanner { ExpansionLimit = 7_500_000 / pdf.Length });
        Assert.Contains(events, e => e.Reason == NotScannedReason.ArchiveTooLarge);
    }

    [Fact]
    public void Font_maps_alone_can_reach_the_expansion_limit()
    {
        // The same maps, with room for about half of them: reading stops at the fonts, before the third pass.
        byte[] pdf = FiftyFonts((b, _) => b.AddStream("", Latin1(new string(' ', 100_000))));
        List<FileEvent> events = Events(pdf, out FileScanResult result, () => new FileScanner { ExpansionLimit = 2_500_000 / pdf.Length });
        Assert.Equal(NotScannedReason.ArchiveTooLarge, Assert.Single(events).Reason);
        Assert.InRange(result.Bytes, pdf.Length, pdf.Length + 10_000); // the page's own content; maps don't count as scanned
    }

    /// <summary>All of <paramref name="data"/> compressed, then a Deflate block of a type that doesn't exist.</summary>
    private static byte[] FlateDamagedAtTheEnd(byte[] data)
    {
        using var memory = new MemoryStream();
        using var zlib = new System.IO.Compression.ZLibStream(memory, System.IO.Compression.CompressionLevel.Optimal);
        zlib.Write(data);
        zlib.Flush(); // ends the block on a byte boundary
        return [.. memory.ToArray(), 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF];
    }

    [Theory]
    [InlineData("good")]
    [InlineData("damaged")]
    [InlineData("oversized")]
    public void Font_map_many_fonts_share_is_decoded_once(string kind)
    {
        // The limit has room for decoding the map once for the fonts and once in the third pass, but not twice for the
        // fonts. Nor does the limit on repeats, as large, have room for the other 49 fonts.
        int size = kind == "oversized" ? PdfCMap.MaxSize + 1 : 1_000_000;
        byte[] cmap = Padded(Latin1("1 beginbfchar <78> <0079> endbfchar\n"), size);
        byte[] data = kind == "damaged" ? FlateDamagedAtTheEnd(cmap) : Flate(cmap);
        int map = 0;
        byte[] pdf = FiftyFonts((b, i) => map = i == 0 ? AddRawStream(b, "/Filter /FlateDecode", data) : map);
        long limit = size * 5L / 2 / pdf.Length;
        Assert.InRange(limit * pdf.Length, size * 21L / 10, size * 29L / 10);
        using var t = new TempFolder();
        using var scanner = new FileScanner { ExpansionLimit = limit };
        var events = new List<FileEvent>();
        FileScanResult result = scanner.ScanEvents(t.WriteBytes("doc.pdf", pdf), events.Add, CancellationToken.None);

        Assert.DoesNotContain(events, e => e.Reason == NotScannedReason.ArchiveTooLarge);
        Assert.Equal(kind == "damaged", events.Any(e => e.Reason == NotScannedReason.Damaged));
        Assert.Equal(0, scanner.PdfRepeated);
        Assert.InRange(result.Bytes, size * 9L / 10, size * 11L / 10); // the third pass; the fonts' copy doesn't count
    }

    [Fact]
    public void Text_before_the_damage_in_a_stream_read_in_the_third_pass_is_scanned()
    {
        var b = new PdfBuilder();
        b.Helvetica();
        int c = b.AddStream("", Latin1("BT ET"));
        byte[] text = [.. Latin1($"card {TestCards.GeneratedVisa}\n"), .. Padded([], 100_000)];
        int attached = AddRawStream(b, "/Type /EmbeddedFile /Filter /FlateDecode", FlateDamagedAtTheEnd(text));
        List<FileEvent> events = Events(b.Build(b.Pages(F1, c)), () => new FileScanner());
        FileEvent found = Assert.Single(events, e => e.Finding is not null);
        Assert.Equal($"object {attached}", found.Entry);
        Assert.Equal(5, found.Finding!.ByteOffset);
        Assert.Equal(NotScannedReason.Damaged, Assert.Single(events, e => e.Finding is null).Reason);
    }

    [Fact]
    public void Object_stream_that_cant_be_decoded_is_listed()
    {
        var b = new PdfBuilder();
        b.Helvetica();
        int c = b.AddStream("", Latin1("BT ET"));
        int objStm = b.AddStream("/Type /ObjStm /N 1 /First 4", Latin1("90 0 5"), filter: "/RunLengthDecode");
        (_, _) = ScanOne(b.Build(b.Pages(F1, c)), out List<JsonElement> records);
        JsonElement ns = Assert.Single(Of(records, "not_scanned"));
        Assert.Equal("unsupported_compression", ns.GetProperty("reason").GetString());
        Assert.Equal($"object {objStm}", Entry(ns));
    }

    [Fact]
    public void Stream_without_a_zlib_header_is_read_in_the_third_pass()
    {
        using var memory = new MemoryStream();
        using (var d = new System.IO.Compression.DeflateStream(memory, System.IO.Compression.CompressionLevel.Optimal, leaveOpen: true))
        {
            d.Write(Latin1($"<</FT /Tx /V ({TestCards.GeneratedVisa})>>"));
        }

        byte[] raw = memory.ToArray();
        int data = 0;
        (_, List<JsonElement> findings) = ScanOne(OnePage("BT ET", more: b =>
        {
            data = b.Reserve();
            b.SetRaw(data, [.. Latin1($"<</Filter /FlateDecode /Length {raw.Length}>>\nstream\n"), .. raw, .. Latin1("\nendstream")]);
        }), out List<JsonElement> records);
        Assert.Equal($"object {data}", Entry(Assert.Single(findings)));
        Assert.Empty(Of(records, "not_scanned"));
    }

    [Fact]
    public void Damaged_form_drawn_several_times_counts_as_one_page()
    {
        byte[] good = Flate(Latin1("BT ET\n" + string.Concat(Enumerable.Range(0, 3000).Select(i => $"BT ({i * 7919 % 1009}) Tj ET\n"))));
        byte[] cut = [.. good];
        cut.AsSpan(good.Length / 2, 8).Fill(0xFF);
        byte[] pdf = OnePage("/X1 Do /X1 Do /X1 Do", resources: "<</XObject <</X1 3 0 R>>>>", more: b =>
        {
            int form = b.Reserve();
            b.SetRaw(form, [.. Latin1($"<</Type /XObject /Subtype /Form /Filter /FlateDecode /Length {cut.Length}>>\nstream\n"), .. cut, .. Latin1("\nendstream")]);
        });
        (_, _) = ScanOne(pdf, out List<JsonElement> records);
        JsonElement ns = Assert.Single(Of(records, "not_scanned"));
        Assert.Equal("damaged", ns.GetProperty("reason").GetString());
        Assert.Equal(1, ns.GetProperty("entries").GetInt32());
    }

    [Theory]
    [InlineData("/Type /XRef", false)]
    [InlineData("/Subtype /Image", false)]
    [InlineData("/Subtype /Type1C", false)]
    [InlineData("/Subtype /CIDFontType0C", false)]
    [InlineData("/Subtype /OpenType", false)]
    [InlineData("/Length1 5", false)]
    [InlineData("/Length2 5", false)]
    [InlineData("/Length3 5", false)]
    [InlineData("/Type /Metadata /Subtype /XML", true)]
    [InlineData("/Type /XObject /Subtype /PS", true)]
    [InlineData("/Type /EmbeddedFile", true)]
    [InlineData("/Subtype /Image2", true)]
    public void Streams_that_hold_no_text_are_left_out_of_the_third_pass(string dict, bool read)
    {
        int data = 0;
        byte[] pdf = OnePage("BT ET", more: b => data = b.AddStream(dict, Latin1($"<</V ({TestCards.GeneratedVisa})>>")));
        List<FileEvent> events = Events(pdf);
        Assert.Equal(read ? [$"object {data}"] : Array.Empty<string?>(), events.Where(e => e.Finding is not null).Select(e => e.Entry));
        Assert.DoesNotContain(events, e => e.Finding is null);
    }

    /// <summary>A page that draws a card number with a Chrome-style font, its map added by <paramref name="addMap"/>.</summary>
    private static byte[] ChromePage(Func<PdfBuilder, byte[], int> addMap)
    {
        string text = $"Card {TestCards.GeneratedVisa}";
        var b = new PdfBuilder();
        int font = b.ChromeStyleFont(new string([.. text.Distinct()]), map => addMap(b, map));
        int content = b.AddStream("", ChromeStyleContent(text));
        return b.Build(b.Pages($"<</Font <</F4 {font} 0 R>>>>", content));
    }

    private static List<string?> PageFindings(byte[] pdf, Func<FileScanner>? create = null) =>
        [.. Events(pdf, create).Where(e => e.Finding is not null).Select(e => e.Entry)];

    private static byte[] RawDeflate(byte[] data)
    {
        using var memory = new MemoryStream();
        using (var d = new System.IO.Compression.DeflateStream(memory, System.IO.Compression.CompressionLevel.Optimal, leaveOpen: true))
        {
            d.Write(data);
        }

        return memory.ToArray();
    }

    private static int AddRawStream(PdfBuilder b, string dict, byte[] data)
    {
        int n = b.Reserve();
        b.SetRaw(n, [.. Latin1($"<<{dict} /Length {data.Length}>>\nstream\n"), .. data, .. Latin1("\nendstream")]);
        return n;
    }

    [Fact]
    public void Font_map_without_a_zlib_header_is_read()
    {
        Assert.Equal(["page 1"], PageFindings(ChromePage((b, map) => AddRawStream(b, "/Filter /FlateDecode", RawDeflate(map)))));
    }

    [Fact]
    public void Font_map_with_a_zlib_header_is_read()
    {
        Assert.Equal(["page 1"], PageFindings(ChromePage((b, map) => b.AddStream("", map))));
        Assert.Equal(["page 1"], PageFindings(ChromePage((b, map) => b.AddStream("", map, filter: null))));
    }

    [Fact]
    public void Font_map_in_another_compression_is_left_out()
    {
        // Without its map the font's codes are glyph numbers: the number isn't there to find.
        Assert.Empty(PageFindings(ChromePage((b, map) => b.AddStream("", map, filter: "/RunLengthDecode"))));
    }

    [Fact]
    public void Damaged_font_map_is_left_out()
    {
        byte[] pdf = ChromePage((b, map) =>
        {
            byte[] data = Flate(map);
            data.AsSpan(4, data.Length - 8).Fill(0xFF);
            return AddRawStream(b, "/Filter /FlateDecode", data);
        });
        Assert.DoesNotContain("page 1", PageFindings(pdf));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Page_content_that_needs_a_zlib_dictionary_is_damaged_and_the_next_page_read(bool ascii85)
    {
        var b = new PdfBuilder();
        b.Helvetica();
        byte[] flate = FlateWithDictionary(Latin1("BT /F1 12 Tf (text) Tj ET"));
        int bad = ascii85 ? b.AddStream("", Ascii85(flate), "[/A85 /Fl]") : b.AddStream("", flate, "/Fl");
        int good = b.AddStream("", Latin1($"BT /F1 12 Tf ({TestCards.GeneratedVisa}) Tj ET"));
        (ScanResult r, List<JsonElement> findings) = ScanOne(b.Build(b.Pages(F1, bad, good)), out List<JsonElement> records);

        Assert.Equal("page 2", Entry(Assert.Single(findings)));
        JsonElement ns = Assert.Single(Of(records, "not_scanned"));
        Assert.Equal("damaged", ns.GetProperty("reason").GetString());
        Assert.Equal("page 1", Entry(ns));
        Assert.Equal(1, ns.GetProperty("entries").GetInt32());
        Assert.Equal(0, r.ScanErrors);
        Assert.Equal(1, r.PdfsOpened);
    }

    [Fact]
    public void Font_map_that_needs_a_zlib_dictionary_is_left_out_and_the_next_page_read()
    {
        var b = new PdfBuilder();
        b.Helvetica();
        int map = 0;
        int font = b.ChromeStyleFont("0123456789", m => map = b.AddStream("", FlateWithDictionary(m), "/Fl"));
        int first = b.AddStream("", ChromeStyleContent(TestCards.GeneratedVisa));
        int second = b.AddStream("", Latin1($"BT /F1 12 Tf ({TestCards.GeneratedVisa}) Tj ET"));
        List<FileEvent> events = Events(b.Build(b.Pages($"<</Font <</F1 1 0 R /F4 {font} 0 R>>>>", first, second)), out FileScanResult result);

        Assert.Equal("page 2", Assert.Single(events, e => e.Finding is not null).Entry);
        FileEvent listed = Assert.Single(events, e => e.Finding is null); // by the third pass, which reads the map too
        Assert.Equal(NotScannedReason.Damaged, listed.Reason);
        Assert.Equal($"object {map}", listed.Entry);
        Assert.Equal(2, result.PdfPages);
    }

    [Fact]
    public void Attached_file_that_needs_a_zlib_dictionary_is_damaged_and_the_next_one_read()
    {
        int bad = 0;
        int good = 0;
        List<FileEvent> events = Events(OnePage("BT ET", more: b =>
        {
            bad = b.AddStream("/Type /EmbeddedFile", FlateWithDictionary(Latin1("text")), "/Fl");
            good = b.AddStream("/Type /EmbeddedFile", Latin1($"card {TestCards.GeneratedVisa}"));
        }));

        Assert.Equal($"object {good}", Assert.Single(events, e => e.Finding is not null).Entry);
        FileEvent listed = Assert.Single(events, e => e.Finding is null);
        Assert.Equal(NotScannedReason.Damaged, listed.Reason);
        Assert.Equal($"object {bad}", listed.Entry);
    }

    /// <summary>The map with comment lines in front, to make it <paramref name="size"/> bytes.</summary>
    private static byte[] Padded(byte[] map, int size)
    {
        byte[] padded = new byte[size];
        padded.AsSpan().Fill((byte)'%');
        for (int i = 1000; i < size - map.Length; i += 1000)
        {
            padded[i] = (byte)'\n';
        }

        padded[size - map.Length - 1] = (byte)'\n';
        map.CopyTo(padded, size - map.Length);
        return padded;
    }

    [Fact]
    public void Large_font_map_is_read()
    {
        Assert.Equal(["page 1"], PageFindings(ChromePage((b, map) => b.AddStream("", Padded(map, 300_000)))));
    }

    [Fact]
    public void Font_map_up_to_the_limit_is_read()
    {
        Assert.Equal(["page 1"], PageFindings(ChromePage((b, map) => b.AddStream("", Padded(map, PdfCMap.MaxSize))),
            () => new FileScanner { ExpansionLimit = 1_000_000 }));
    }

    [Fact]
    public void Font_map_past_the_limit_is_left_out()
    {
        Assert.DoesNotContain("page 1", PageFindings(ChromePage((b, map) => b.AddStream("", Padded(map, PdfCMap.MaxSize + 1))),
            () => new FileScanner { ExpansionLimit = 1_000_000 }));
        Assert.DoesNotContain("page 1", PageFindings(ChromePage((b, map) => AddRawStream(b, "/Filter /FlateDecode", RawDeflate(Padded(map, PdfCMap.MaxSize + 1)))),
            () => new FileScanner { ExpansionLimit = 1_000_000 }));
    }

    [Fact]
    public void Uncompressed_font_map_past_the_limit_is_left_out()
    {
        Assert.DoesNotContain("page 1", PageFindings(ChromePage((b, map) => b.AddStream("", Padded(map, PdfCMap.MaxSize + 1), filter: null))));
    }

    [Theory]
    [InlineData("%PDF-1.4\n")]
    [InlineData("%PDF-1.4\n1 0 obj\n<</Type /Catalog /Pages 1 0 R>>\nendobj\n")] // a page tree that loops
    [InlineData("%PDF-1.4\n1 0 obj\n<</Length 999999>>\nstream\nabc")] // cut short
    [InlineData("%PDF-1.4\n1 0 obj\n<</A <</B [1 2 (unclosed\nendobj\n")]
    public void Damaged_files_dont_fail_the_scan(string text)
    {
        (ScanResult r, _) = ScanOne(Latin1(text));
        Assert.Equal(ScanStatus.Complete, r.Status);
        Assert.Equal(0, r.ScanErrors);
        Assert.Equal(1, r.PdfsOpened);
    }

    [Fact]
    public void Deeply_nested_arrays_dont_overflow_the_stack()
    {
        string deep = new string('[', 100_000) + new string(']', 100_000);
        (ScanResult r, _) = ScanOne(OnePage($"BT /F1 12 Tf {deep} TJ ET", more: b => b.Add($"<</A {deep}>>")));
        Assert.Equal(0, r.ScanErrors);
    }

    /// <summary>
    /// How long a scan in the stall tests may take. Their sizes are chosen so that it takes well under a second, and
    /// more than twice this limit without the protection they test. Mutation testing runs them over a thousand times, so
    /// they're no bigger than that needs. Measure both again before you change a size or the limit.
    /// </summary>
    private static readonly TimeSpan StallLimit = TimeSpan.FromSeconds(5);

    /// <summary>
    /// A small PDF whose page shows 100,000 glyphs in a font with 100,000 ranges, none of which holds them: a search
    /// through them all at each glyph would take far too long. The card number after them is still found.
    /// </summary>
    [Theory]
    [InlineData("text")]
    [InlineData("width")]
    [InlineData("code space")]
    public void Font_with_many_ranges_doesnt_stall_the_scan(string ranges)
    {
        const int Ranges = 100_000;
        const int Glyphs = 100_000;
        static string Repeat(string s) => new StringBuilder().Insert(0, s, Ranges).ToString();

        var b = new PdfBuilder();
        int map = b.AddStream("", Latin1("1 beginbfrange <0030> <0039> <0030> endbfrange "
            + (ranges == "text" ? $"beginbfrange {Repeat("<F000><F000><0041>")} endbfrange" : "")
            + (ranges == "code space" ? $"begincodespacerange {Repeat("<F000><F000>")} endcodespacerange" : "")));
        int widths = b.Add($"<</W [{(ranges == "width" ? Repeat("9 9 1 ") : "")}]>>");
        int font = b.Add($"<</Type /Font /Subtype /Type0 /Encoding /Identity-H /ToUnicode {map} 0 R /DescendantFonts [{widths} 0 R]>>");
        string card = string.Concat(TestCards.GeneratedVisa.Select(c => $"00{(int)c:X2}"));
        int content = b.AddStream("", Latin1($"BT /F1 12 Tf ({new string('\u0001', Glyphs * 2)}) Tj 0 -20 Td <{card}> Tj ET"));
        byte[] pdf = b.Build(b.Pages($"<</Font <</F1 {font} 0 R>>>>", content));

        using var t = new TempFolder();
        string path = t.WriteBytes("doc.pdf", pdf);
        using var scanner = new FileScanner();
        using var limit = new CancellationTokenSource(StallLimit);
        var events = new List<FileEvent>();
        FileScanResult result = scanner.ScanEvents(path, events.Add, limit.Token);

        Assert.Equal(1, result.PdfPages);
        FileEvent found = Assert.Single(events);
        Assert.Equal("page 1", found.Entry);
        Assert.NotNull(found.Finding);
    }

    /// <summary>
    /// A PDF to stop or pause in the middle of its page. The number after the end of the file is reported when the raw
    /// pass ends, just before the pages are read. The page's text is too short to fill the buffer, so only the check at
    /// each glyph can stop before its end, where the number in it would be reported too (the detector needs more text
    /// after it to do that).
    /// </summary>
    private static byte[] ReportsJustBeforeItsPage()
    {
        var b = new PdfBuilder();
        b.Helvetica();
        int c = b.AddStream("", Latin1($"BT /F1 12 Tf ({TestCards.GeneratedVisa}{new string('-', 300_000)}end) Tj ET"));
        b.Updates.Add(Latin1(TestCards.GeneratedVisa));
        return b.Build(b.Pages(F1, c));
    }

    [Fact]
    public async Task Paused_scan_waits_in_the_middle_of_a_page()
    {
        using var t = new TempFolder();
        string path = t.WriteBytes("doc.pdf", ReportsJustBeforeItsPage());
        using var scanner = new FileScanner();
        using var pause = new ScanPause();
        using var paused = new SemaphoreSlim(0);
        var entries = new List<string?>();
        Task<FileScanResult> scan = Task.Run(() => scanner.ScanEvents(path, e =>
        {
            lock (entries)
            {
                entries.Add(e.Entry);
            }

            if (e.Entry is null)
            {
                pause.Pause();
                paused.Release();
            }
        }, CancellationToken.None, pause));

        Assert.True(await paused.WaitAsync(TimeSpan.FromSeconds(30)));
        await Task.Delay(500); // the page takes much less
        Assert.False(scan.IsCompleted);
        lock (entries)
        {
            Assert.Equal([null], entries);
        }

        pause.Resume();
        FileScanResult result = await scan.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(1, result.PdfPages);
        Assert.Equal([null, "page 1"], entries);
    }

    [Fact]
    public void Stopping_the_scan_stops_in_the_middle_of_a_page()
    {
        using var t = new TempFolder();
        string path = t.WriteBytes("doc.pdf", ReportsJustBeforeItsPage());
        using var scanner = new FileScanner();
        using var stop = new CancellationTokenSource();
        var entries = new List<string?>();
        Assert.ThrowsAny<OperationCanceledException>(() => scanner.ScanEvents(path, e =>
        {
            entries.Add(e.Entry);
            stop.Cancel();
        }, stop.Token));
        Assert.Equal([null], entries);
        Assert.True(scanner.Buffer.IndexOfAnyExcept((byte)0) < 0, "read buffer not cleared");
    }

    /// <summary>
    /// Small PDFs in which one long object is used many times over, by glyphs or by fonts: going through it at each use
    /// would take far too long. The card number at the end is still found.
    /// </summary>
    [Theory]
    [InlineData("text of a glyph")]
    [InlineData("glyph name")]
    [InlineData("width table of many fonts")]
    [InlineData("width list of many fonts")]
    [InlineData("width list many times in one font")]
    [InlineData("differences of many fonts")]
    public void Long_object_used_many_times_doesnt_stall_the_scan(string which)
    {
        static string Repeat(string s, int times) => new StringBuilder().Insert(0, s, times).ToString();
        static string Composite(string cid, string more = "") => $"<</Subtype /Type0 /DescendantFonts [<<{cid}>>] {more}>>";

        var b = new PdfBuilder();
        b.Helvetica();
        int shared;
        int fonts = 1500;
        int glyphs = 1;
        string font;
        switch (which)
        {
            case "text of a glyph":
                shared = b.AddStream("", Latin1($"1 beginbfchar <6161> <{Repeat("0041", 900_000)}> endbfchar"));
                (font, fonts, glyphs) = (Composite("", $"/ToUnicode {shared} 0 R"), 1, 2000);
                break;
            case "glyph name":
                (font, fonts, glyphs) = ($"<</Subtype /Type1 /Encoding <</Differences [97 /uni{Repeat("0041", 100_000)}]>>>>", 1, 10_000);
                break;
            case "width table of many fonts":
                shared = b.Add($"[{Repeat("9 9 1 ", 50_000)}]");
                font = Composite($"/W {shared} 0 R");
                break;
            case "width list of many fonts":
                shared = b.Add($"[{Repeat("1 ", 200_000)}]");
                font = Composite($"/W [0 {shared} 0 R]");
                break;
            case "width list many times in one font":
                shared = b.Add($"[{Repeat("1 ", 300_000)}]");
                (font, fonts) = (Composite($"/W [{Repeat($"0 {shared} 0 R ", 5000)}]"), 1);
                break;
            default:
                shared = b.Add($"[65 {Repeat("/a ", 300_000)}]");
                (font, fonts) = ($"<</Subtype /Type1 /Encoding <</Differences {shared} 0 R>>>>", 4500);
                break;
        }

        var resources = new StringBuilder("/F1 1 0 R ");
        var content = new StringBuilder("BT ");
        string text = new('a', glyphs * 2);
        for (int i = 0; i < fonts; i++)
        {
            resources.Append($"/X{i} {b.Add(font)} 0 R ");
            content.Append($"/X{i} 9 Tf ({text}) Tj ");
        }

        content.Append($"/F1 9 Tf 0 -20 Td ({TestCards.GeneratedVisa}) Tj ET");
        int c = b.AddStream("", Latin1(content.ToString()));

        using var t = new TempFolder();
        string path = t.WriteBytes("doc.pdf", b.Build(b.Pages($"<</Font <<{resources}>>>>", c)));
        using var scanner = new FileScanner();
        using var limit = new CancellationTokenSource(StallLimit);
        var events = new List<FileEvent>();
        FileScanResult result = scanner.ScanEvents(path, events.Add, limit.Token);

        Assert.Equal(1, result.PdfPages);
        FileEvent found = Assert.Single(events);
        Assert.Equal("page 1", found.Entry);
        Assert.NotNull(found.Finding);
    }
}
