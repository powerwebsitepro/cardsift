using System.Text;
using static Cardsift.Scanning.Tests.PdfBuilder;

namespace Cardsift.Scanning.Tests;

/// <summary>
/// Rebuilding page text from content streams, see PdfText.cs. /F1 is Courier, 600 units wide throughout, so at 10 pt
/// each glyph moves 6 pt: a space goes in where the next glyph starts more than 2 pt to the right of where the last
/// ended (or more than 10 pt to its left), and a line break where it's more than 5 pt off the line.
/// </summary>
public class PdfTextTests
{
    private const string Resources = "<</Font <</F1 1 0 R /F2 2 0 R>>>>";

    private const string Unknown = "\uFFFD";

    /// <summary>A file with Courier as object 1 and a composite font without a map as object 2, and more objects as added.</summary>
    private sealed class Page
    {
        public Page()
        {
            Builder.Add("<</Type /Font /Subtype /Type1 /BaseFont /Courier>>");
            Builder.Add("<</Type /Font /Subtype /Type0 /Encoding /Identity-H>>");
        }

        public PdfBuilder Builder { get; } = new();

        /// <summary>The depth of each form whose content was asked for.</summary>
        public List<int> FormDepths { get; } = [];

        public int BufferSize { get; init; } = 4096;

        public string Run(string content, string resources = Resources, Action<PdfTextExtractor>? before = null, bool formsDecode = true,
            Action? checkpoint = null)
        {
            int res = Builder.Add(resources);
            byte[] file = Builder.Build(res);
            var doc = PdfDocument.Load(file, CancellationToken.None);
            var buffer = new byte[BufferSize];
            var text = new StringBuilder();
            var sink = new PdfTextSink(buffer, n => text.Append(Encoding.UTF8.GetString(buffer, 0, n)));
            var extractor = new PdfTextExtractor(doc, d => PdfFont.Load(doc, d, new PdfCMaps(s => file.AsSpan(s.Start, s.Length).ToArray())), sink,
                (s, depth) =>
                {
                    FormDepths.Add(depth);
                    return formsDecode ? file.AsSpan(s.Start, s.Length).ToArray() : Memory<byte>.Empty;
                }, checkpoint);
            before?.Invoke(extractor);
            extractor.Run(Latin1(content), doc.Dict(new PdfRef(res)), PdfMatrix.Identity);
            sink.Flush();
            return text.ToString();
        }

        /// <summary>Adds a form XObject and returns resources that name it /X, with Courier as /F1.</summary>
        public string Form(string content, string dict = "")
        {
            int form = Builder.AddStream($"/Type /XObject /Subtype /Form {dict}", Latin1(content), filter: null);
            return $"<</Font <</F1 1 0 R>> /XObject <</X {form} 0 R>>>>";
        }
    }

    private static string Text(string content) => new Page().Run(content);

    /// <summary>Text drawn in Courier at 10 pt.</summary>
    private static string Courier(string ops) => Text($"BT /F1 10 Tf {ops} ET");

    [Fact]
    public void Strings_are_shown_with_the_font()
    {
        Assert.Equal("ab", Courier("(ab) Tj"));
        Assert.Equal("ab", Courier("<6162> Tj"));
        Assert.Equal("a(b)", Courier(@"(a\(b\)) Tj"));
    }

    [Theory]
    [InlineData("14.1 0 Td", "ab cd")]
    [InlineData("13.9 0 Td", "abcd")]
    [InlineData("12 0 Td", "abcd")]
    [InlineData("2.1 0 Td", "abcd")]
    [InlineData("1.9 0 Td", "ab cd")]
    [InlineData("12 4.9 Td", "abcd")]
    [InlineData("12 5.1 Td", "ab\ncd")]
    [InlineData("12 -5.1 Td", "ab\ncd")]
    [InlineData("12 -4.9 Td", "abcd")]
    [InlineData("0 -12 Td", "ab\ncd")]
    public void Spaces_and_line_breaks_go_where_the_glyphs_are(string move, string expected)
    {
        Assert.Equal(expected, Courier($"(ab) Tj {move} (cd) Tj"));
    }

    [Fact]
    public void A_space_already_written_isnt_doubled()
    {
        Assert.Equal("ab cd", Courier("(ab ) Tj 30 0 Td (cd) Tj"));
    }

    [Fact]
    public void Line_change_after_a_space_adds_nothing()
    {
        Assert.Equal("ab cd", Courier("(ab ) Tj 0 -20 Td (cd) Tj"));
    }

    [Fact]
    public void Character_spacing_moves_the_next_glyph()
    {
        Assert.Equal("abcd", Courier("3 Tc (ab) Tj 18 0 Td (cd) Tj"));
        Assert.Equal("ab cd", Courier("(ab) Tj 18 0 Td (cd) Tj"));
        Assert.Equal("abcd", Courier("1 3 Tc (ab) Tj 18 0 Td (cd) Tj")); // only the last operand counts
        Assert.Equal("ab cd", Courier("3 1 Tc (ab) Tj 18 0 Td (cd) Tj"));
        Assert.Equal("ab cd", Courier("/x Tc (ab) Tj 18 0 Td (cd) Tj"));
    }

    [Fact]
    public void Word_spacing_moves_only_after_a_space()
    {
        Assert.Equal("a bc", Courier("10 Tw (a b) Tj 30 0 Td (c) Tj"));
        Assert.Equal("a b c", Courier("(a b) Tj 30 0 Td (c) Tj"));
        Assert.Equal("ab c", Courier("10 Tw (ab) Tj 14.1 0 Td (c) Tj"));
    }

    [Fact]
    public void Word_spacing_doesnt_apply_to_two_byte_codes()
    {
        var page = new Page();
        int map = page.Builder.AddStream("", Latin1("2 beginbfchar <0020> <0020> <0061> <0061> endbfchar"), filter: null);
        int cid = page.Builder.Add("<</DW 600>>");
        int font = page.Builder.Add($"<</Type /Font /Subtype /Type0 /Encoding /Identity-H /DescendantFonts [{cid} 0 R] /ToUnicode {map} 0 R>>");
        Assert.Equal("a a a", page.Run("BT /F3 10 Tf 10 Tw <006100200061> Tj 20.1 0 Td <0061> Tj ET", $"<</Font <</F3 {font} 0 R>>>>"));
    }

    [Fact]
    public void Horizontal_scale_stretches_the_advance()
    {
        Assert.Equal("abcd", Courier("200 Tz (ab) Tj 24 0 Td (cd) Tj"));
        Assert.Equal("ab cd", Courier("(ab) Tj 24 0 Td (cd) Tj"));
        Assert.Equal("ab cd", Courier("50 Tz (ab) Tj 8.1 0 Td (cd) Tj"));
        Assert.Equal("abcd", Courier("50 Tz (ab) Tj 7.9 0 Td (cd) Tj"));
    }

    [Fact]
    public void Text_rise_moves_the_glyphs_off_the_line()
    {
        Assert.Equal("ab\ncd", Courier("(ab) Tj 6 Ts (cd) Tj"));
        Assert.Equal("ab\ncd", Courier("(ab) Tj -6 Ts (cd) Tj"));
        Assert.Equal("abcd", Courier("(ab) Tj 4 Ts (cd) Tj"));
        Assert.Equal("abcd", Courier("6 Ts (ab) Tj (cd) Tj"));
    }

    [Fact]
    public void Leading_sets_where_the_next_line_starts()
    {
        Assert.Equal("ab\ncd", Courier("12 TL (ab) Tj T* (cd) Tj"));
        Assert.Equal("abcd", Courier("(ab) Tj T* 12 0 Td (cd) Tj")); // no leading: T* stays on the line
        Assert.Equal("abcd", Courier("12 TL (ab) Tj T* 12 12 Td (cd) Tj")); // T* went down 12
    }

    [Fact]
    public void Move_and_set_leading_uses_the_negated_offset()
    {
        // TD 0 -12 sets the leading to 12: T* then goes 12 further down, and Td 12 12 comes back up to where "cd" ended.
        Assert.Equal("ab\ncdef", Courier("(ab) Tj 0 -12 TD (cd) Tj T* 12 12 Td (ef) Tj"));
        Assert.Equal("abcd", Courier("(ab) Tj 12 0 TD (cd) Tj"));
    }

    [Fact]
    public void Text_matrix_places_the_glyphs()
    {
        Assert.Equal("abcd", Courier("1 0 0 1 100 100 Tm (ab) Tj 1 0 0 1 112 100 Tm (cd) Tj"));
        Assert.Equal("ab\ncd", Courier("1 0 0 1 100 100 Tm (ab) Tj 1 0 0 1 112 200 Tm (cd) Tj"));
        Assert.Equal("ab cd", Courier("1 0 0 1 100 100 Tm (ab) Tj 1 0 0 1 200 100 Tm (cd) Tj"));
        Assert.Equal("abcd", Courier("2 0 0 2 0 0 Tm (ab) Tj 12 0 Td (cd) Tj"));
    }

    [Fact]
    public void Text_matrix_needs_six_numbers()
    {
        Assert.Equal("abcd", Courier("(ab) Tj 1 0 0 1 /x 100 Tm 12 0 Td (cd) Tj"));
        Assert.Equal("abcd", Courier("(ab) Tj 0 0 1 100 Tm 12 0 Td (cd) Tj"));
        Assert.Equal("ab\ncd", Courier("(ab) Tj 9 1 0 0 1 0 100 Tm (cd) Tj")); // extra operands before are ignored
        Assert.Equal("abcd", Courier("(ab) Tj 1 0 0 1 0 100 /x Tm 12 0 Td (cd) Tj"));
    }

    [Fact]
    public void Moves_start_from_the_start_of_the_line()
    {
        Assert.Equal("abcd", Courier("10 10 Td (ab) Tj 12 0 Td (cd) Tj"));
        Assert.Equal("ab\ncd", Courier("10 10 Td (ab) Tj 12 0 Td 0 -10 Td (cd) Tj"));
        Assert.Equal("abcd", Courier("10 10 Td (ab) Tj 1 2 3 12 0 Td (cd) Tj")); // extra operands before are ignored
    }

    [Fact]
    public void Begin_text_starts_at_the_origin()
    {
        Assert.Equal("ab\ncd", Text("BT /F1 10 Tf 0 100 Td (ab) Tj ET BT /F1 10 Tf 12 0 Td (cd) Tj ET"));
        Assert.Equal("abcd", Text("BT /F1 10 Tf 0 100 Td (ab) Tj ET BT /F1 10 Tf 12 100 Td (cd) Tj ET"));
    }

    [Fact]
    public void Concatenated_matrix_moves_later_text()
    {
        Assert.Equal("ab\ncd", Text("BT /F1 10 Tf (ab) Tj ET 1 0 0 1 0 50 cm BT /F1 10 Tf 12 0 Td (cd) Tj ET"));
        Assert.Equal("abcd", Text("BT /F1 10 Tf (ab) Tj ET 1 0 0 1 /x 50 cm BT /F1 10 Tf 12 0 Td (cd) Tj ET"));
        Assert.Equal("ab cd", Text("BT /F1 10 Tf (ab) Tj ET 2 0 0 2 0 0 cm BT /F1 10 Tf 12 0 Td (cd) Tj ET"));
    }

    [Fact]
    public void Matrices_combine_in_the_right_order()
    {
        // Scaling by 2 then moving 30 right: "cd" starts at 2 * 12 + 30 = 54, where "ab" (drawn from 30 at 20 pt) ended.
        Assert.Equal("abcd", Text("BT /F1 10 Tf -12 100 Td (ab) Tj ET 2 0 0 2 0 0 cm 1 0 0 1 0 50 cm BT /F1 10 Tf (cd) Tj ET"));
        Assert.Equal("ab cd", Courier("2 0 0 2 0 0 Tm (ab) Tj 20 0 Td (cd) Tj"));
        Assert.Equal("abcd", Text("2 0 0 2 30 0 cm BT /F1 10 Tf (ab) Tj 12 0 Td (cd) Tj ET"));
        Assert.Equal("abcd", Text("BT /F1 10 Tf 2 0 0 2 30 0 Tm (ab) Tj 12 0 Td (cd) Tj ET"));
    }

    [Fact]
    public void Saved_state_is_restored()
    {
        Assert.Equal("abcd", Text("BT /F1 10 Tf (ab) Tj ET q 1 0 0 1 0 50 cm Q BT /F1 10 Tf 12 0 Td (cd) Tj ET"));
        Assert.Equal("abcd", Text("Q Q BT /F1 10 Tf (ab) Tj 12 0 Td (cd) Tj ET"));
        Assert.Equal("ab\ncd", Text("q BT /F1 10 Tf (ab) Tj ET q 1 0 0 1 0 50 cm Q 1 0 0 1 0 50 cm BT /F1 10 Tf 12 0 Td (cd) Tj ET Q"));
    }

    [Fact]
    public void Font_size_and_char_spacing_come_back_with_the_state()
    {
        Assert.Equal("ab cd", Courier("q 3 Tc Q (ab) Tj 18 0 Td (cd) Tj"));
        Assert.Equal("ab cd", Courier("q /F1 30 Tf Q (ab) Tj 14.1 0 Td (cd) Tj"));
    }

    [Fact]
    public void Saves_stop_at_256_deep()
    {
        // Each level is 10 pt higher. Only 256 levels are kept, so the first restore goes back to the 256th: 2550 pt up.
        string levels = string.Concat(Enumerable.Repeat("q 1 0 0 1 0 10 cm ", 300));
        Assert.Equal("abcd", Text($"BT /F1 10 Tf -12 2550 Td (ab) Tj ET {levels}Q BT /F1 10 Tf (cd) Tj ET"));
    }

    [Fact]
    public void Quote_operators_go_to_the_next_line()
    {
        Assert.Equal("ab\ncd", Courier("12 TL (ab) Tj (cd) '"));
        Assert.Equal("ab\ncdef", Courier("12 TL (ab) Tj 0 3 (cd) \" 18 0 Td (ef) Tj"));
        Assert.Equal("ab\ncd ef", Courier("12 TL (ab) Tj 0 0 (cd) \" 18 0 Td (ef) Tj"));
        Assert.Equal("ab\nc de", Courier("12 TL (ab) Tj 10 0 (c d) \" 30 0 Td (e) Tj"));
        Assert.Equal("ab\nc d e", Courier("12 TL (ab) Tj 0 0 (c d) \" 30 0 Td (e) Tj"));
        Assert.Equal("ab", Courier("12 TL (ab) Tj 3 (cd) \""));
        Assert.Equal("ab", Courier("12 TL (ab) Tj 3 4 /cd \""));
        Assert.Equal("ab", Courier("12 TL (ab) Tj /cd '"));
    }

    [Fact]
    public void Arrays_shift_by_their_numbers()
    {
        Assert.Equal("ab cd", Courier("[(ab) -500 (cd)] TJ"));
        Assert.Equal("ab cd", Courier("[(ab) -201 (cd)] TJ"));
        Assert.Equal("abcd", Courier("[(ab) -199 (cd)] TJ"));
        Assert.Equal("abcd", Courier("[(ab) 999 (cd)] TJ"));
        Assert.Equal("ab cd", Courier("[(ab) 1001 (cd)] TJ"));
        Assert.Equal("ab cd", Courier("200 Tz [(ab) -101 (cd)] TJ"));
        Assert.Equal("abcd", Courier("200 Tz [(ab) -99 (cd)] TJ"));
        Assert.Equal("ab cd", Courier("/F1 20 Tf [(ab) -201 (cd)] TJ"));
        Assert.Equal("abcd", Courier("/F1 20 Tf [(ab) -199 (cd)] TJ"));
        Assert.Equal("ab<cd>", Courier("[(ab) <3c63643e>] TJ"));
    }

    [Fact]
    public void Nested_arrays_and_other_items_are_skipped()
    {
        Assert.Equal("abcd", Courier("[(ab) [(zz) [1 <7a>]] /n (cd)] TJ"));
        Assert.Equal("ab cd", Courier("[(ab) [-500] -500 (cd)] TJ"));
        Assert.Equal("", Courier("[(ab)] 5 TJ"));
        Assert.Equal("", Courier("[(ab) TJ"));
    }

    [Fact]
    public void Dictionaries_in_content_are_skipped()
    {
        Assert.Equal("abcd", Courier("/Span <</ActualText (zz) /Inner <</X (yy)>>>> BDC (ab) Tj EMC (cd) Tj"));
        Assert.Equal("", Courier("/P <</MCID 0 (ab) Tj"));
        Assert.Equal("", Courier("<</A 1>> Tj"));
    }

    [Fact]
    public void Unknown_operators_drop_their_operands()
    {
        Assert.Equal("ab cd", Courier("(ab) Tj 3 xyz Tc 18 0 Td (cd) Tj"));
        Assert.Equal("ab cd", Courier("(ab) Tj 3 Tcx Tc 18 0 Td (cd) Tj"));
        Assert.Equal("ab cd", Courier("(ab) Tj 3 Tcxx Tc 18 0 Td (cd) Tj"));
        Assert.Equal("", Courier("(zz) Tjx"));
        Assert.Equal("", Courier("(zz) Tjxx"));
        Assert.Equal("", Courier("(zz) w Tj"));
        Assert.Equal("", Courier("(zz) true Tj"));
    }

    [Fact]
    public void Show_needs_a_string_last()
    {
        Assert.Equal("", Courier("5 Tj"));
        Assert.Equal("", Courier("Tj"));
        Assert.Equal("", Courier("(ab) 5 Tj"));
        Assert.Equal("", Courier("5 TJ"));
        Assert.Equal("", Courier("TJ"));
    }

    [Fact]
    public void Text_before_a_font_is_chosen_uses_the_fallback()
    {
        // The fallback is ASCII, 500 units wide, at 1 pt: "ab" ends 1 pt along.
        Assert.Equal("abcd", Text("BT (ab) Tj 1 0 Td (cd) Tj ET"));
        Assert.Equal("ab cd", Text("BT (ab) Tj 1.3 0 Td (cd) Tj ET"));
    }

    [Fact]
    public void Font_that_cant_be_found_is_the_fallback()
    {
        // At 10 pt the fallback's glyphs are 5 pt wide.
        Assert.Equal("abcd", Text("BT /F9 10 Tf (ab) Tj 10 0 Td (cd) Tj ET"));
        Assert.Equal("ab cd", Text("BT /F9 10 Tf (ab) Tj 12.1 0 Td (cd) Tj ET"));
        Assert.Equal("abcd", new Page().Run("BT /F1 10 Tf (ab) Tj 10 0 Td (cd) Tj ET", "<<>>"));
        Assert.Equal("abcd", new Page().Run("BT /F1 10 Tf (ab) Tj 10 0 Td (cd) Tj ET", "<</Font <</F1 99 0 R>>>>"));
        Assert.Equal("abcd", new Page().Run("BT /F1 10 Tf (ab) Tj 10 0 Td (cd) Tj ET", "<</Font 5>>"));
    }

    [Theory]
    [InlineData("/F1 /x Tf")]
    [InlineData("10 10 Tf")]
    [InlineData("10 Tf")]
    [InlineData("Tf")]
    public void Font_operator_without_a_name_and_size_is_ignored(string tf)
    {
        // Still the fallback at 1 pt: "ab" ends 1 pt along.
        Assert.Equal("ab cd", Text($"BT {tf} (ab) Tj 1.3 0 Td (cd) Tj ET"));
    }

    [Fact]
    public void Font_operator_takes_its_last_two_operands()
    {
        Assert.Equal("abcd", Text("BT 5 /F1 10 Tf (ab) Tj 12 0 Td (cd) Tj ET"));
    }

    [Fact]
    public void Glyph_without_text_becomes_a_replacement_character()
    {
        Assert.Equal(Unknown + Unknown, Text("BT /F2 10 Tf <00410042> Tj ET"));
        Assert.Equal($"a{Unknown}b", Courier("<61 80 62> Tj"));
    }

    [Fact]
    public void Composite_font_widths_come_from_its_cid_font()
    {
        // /F2 has no descendant font: 1000 units, 10 pt per glyph at 10 pt.
        Assert.Equal(Unknown + Unknown, Text("BT /F2 10 Tf <0041> Tj 10 0 Td <0042> Tj ET"));
        Assert.Equal($"{Unknown} {Unknown}", Text("BT /F2 10 Tf <0041> Tj 12.1 0 Td <0042> Tj ET"));
    }

    [Fact]
    public void Type3_font_scale_sets_the_advance()
    {
        var page = new Page();
        int font = page.Builder.Add("<</Type /Font /Subtype /Type3 /FontMatrix [0.01 0 0 0.01 0 0] /FirstChar 97 /Widths [60 60 60 60]>>");
        string res = $"<</Font <</F3 {font} 0 R>>>>";
        Assert.Equal("abcd", page.Run("BT /F3 10 Tf (ab) Tj 12 0 Td (cd) Tj ET", res));
    }

    [Fact]
    public void Inline_image_data_isnt_read_as_operators()
    {
        Assert.Equal("abcd", Courier("(ab) Tj BI /W 4 /H 1 /CS /G ID \n(zz) Tj EIx xEI\tEI 12 0 Td (cd) Tj"));
        Assert.Equal("abcd", Courier("(ab) Tj BI /W 4 ID EI 12 0 Td (cd) Tj"));
        Assert.Equal("ab", Courier("(ab) Tj BI /W 4 ID (cd) Tj"));
        Assert.Equal("ab", Courier("(ab) Tj BI /W 4 (cd) Tj"));
        Assert.Equal("ab", Courier("(ab) Tj BI /W 4 ID \nzzEI (cd) Tj"));
        Assert.Equal("abcd", Courier("(ab) Tj BI ID \nzz EI 12 0 Td (cd) Tj"));
        Assert.Equal("abcd", Courier("(ab) Tj 5 5 BI ID \nzz EI 12 0 Td (cd) Tj"));
    }

    [Fact]
    public void Inline_image_end_needs_white_space_on_both_sides()
    {
        Assert.Equal("abcd", Courier("(ab) Tj BI ID \nEI(zz) Tj\nEI 12 0 Td (cd) Tj"));
        Assert.Equal("abcd", Courier("(ab) Tj BI ID \n(zz)EI Tj\nEI 12 0 Td (cd) Tj"));
        Assert.Equal("abcd", Courier("(ab) Tj BI ID  EI 12 0 Td (cd) Tj"));
        Assert.Equal("abcd", Courier("(ab) Tj BI ID \nEIEI EI 12 0 Td (cd) Tj"));
    }

    [Fact]
    public void Inline_image_data_starts_one_byte_after_its_keyword()
    {
        // "EI" straight after "ID " is the end; the byte after ID isn't part of the search.
        Assert.Equal("abcd", Courier("(ab) Tj BI ID EI 12 0 Td (cd) Tj"));
        Assert.Equal("ab", Courier("(ab) Tj BI ID\tEI(zz) Tj (cd) Tj"));
    }

    [Theory]
    [InlineData("BI ID \nxx EI")]
    [InlineData("BI ID\n")]
    [InlineData("BI ID")]
    [InlineData("BI ID \nE")]
    [InlineData("BI ID \nEI")]
    [InlineData("BI")]
    public void Inline_image_ending_the_content_is_read_to_the_end(string image)
    {
        Assert.Equal("ab", Text($"BT /F1 10 Tf (ab) Tj {image}"));
    }

    [Fact]
    public void Strings_shown_are_cleared_in_the_content()
    {
        var page = new Page();
        int res = page.Builder.Add(Resources);
        byte[] file = page.Builder.Build(res);
        var doc = PdfDocument.Load(file, CancellationToken.None);
        var sink = new PdfTextSink(new byte[64], _ => { });
        var extractor = new PdfTextExtractor(doc, d => PdfFont.Load(doc, d, new PdfCMaps(_ => null)), sink, (_, _) => Memory<byte>.Empty);
        byte[] content = Latin1("BT /F1 10 Tf (12) Tj <3334> Tj [(56)] TJ ET");
        extractor.Run(content, doc.Dict(new PdfRef(res)), PdfMatrix.Identity);
        Assert.Equal("BT /F1 10 Tf (\0\0) Tj <\0\0\0\0> Tj [(\0\0)] TJ ET", Encoding.Latin1.GetString(content));
    }

    [Fact]
    public void Forms_the_page_draws_are_read()
    {
        var page = new Page();
        string res = page.Form("BT /F1 10 Tf (cd) Tj ET");
        Assert.Equal("ab\ncd", page.Run("BT /F1 10 Tf 0 100 Td (ab) Tj ET /X Do", res));
        Assert.Equal([1], page.FormDepths);
    }

    [Theory]
    [InlineData("/Matrix [1 0 0 1 12 0]", "1 0 0 1 0 100 cm", "abcd")]
    [InlineData("/Matrix [1 0 0 1 12 /x]", "1 0 0 1 0 100 cm", "ab cd")]
    [InlineData("/Matrix [1 0 0 1 12]", "1 0 0 1 0 100 cm", "ab cd")]
    [InlineData("/Matrix 5", "1 0 0 1 0 100 cm", "ab cd")]
    [InlineData("/Matrix [2 0 0 2 6 0]", "1 0 0 1 9 100 cm 0.5 0 0 0.5 0 0 cm", "abcd")]
    public void Form_matrix_and_the_pages_matrix_place_the_form(string matrix, string cm, string expected)
    {
        var page = new Page();
        string res = page.Form("BT /F1 10 Tf (cd) Tj ET", matrix);
        Assert.Equal(expected, page.Run($"BT /F1 10 Tf 0 100 Td (ab) Tj ET q {cm} /X Do Q", res));
    }

    [Fact]
    public void Form_state_doesnt_leak_back_to_the_page()
    {
        var page = new Page();
        string res = page.Form("3 Tc 1 0 0 1 0 50 cm");
        Assert.Equal("abcd", page.Run("BT /F1 10 Tf (ab) Tj /X Do 12 0 Td (cd) Tj ET", res));
    }

    [Fact]
    public void Form_starts_with_the_pages_state()
    {
        var page = new Page();
        string res = page.Form("BT (cd) Tj ET");
        Assert.Equal("ab\ncd", page.Run("BT /F1 10 Tf (ab) Tj ET 1 0 0 1 0 50 cm /X Do", res));
    }

    [Fact]
    public void Form_uses_its_own_resources_or_else_the_pages()
    {
        var page = new Page();
        int times = page.Builder.Add("<</Type /Font /Subtype /Type1 /BaseFont /Times>>");
        string res = page.Form("BT /F1 10 Tf (cd) Tj ET", $"/Resources <</Font <</F1 {times} 0 R>>>>");
        // With Times (500 units) "cd" ends at 10, so "ef" at 12.5 is a space away; with Courier it would end at 12.
        Assert.Equal("cd ef", page.Run("/X Do BT /F1 10 Tf 12.5 0 Td (ef) Tj ET", res));
    }

    [Fact]
    public void Things_that_arent_forms_arent_drawn()
    {
        var page = new Page();
        int image = page.Builder.AddStream("/Type /XObject /Subtype /Image", Latin1("BT /F1 10 Tf (zz) Tj ET"), filter: null);
        int noSubtype = page.Builder.AddStream("/Type /XObject", Latin1("BT /F1 10 Tf (zz) Tj ET"), filter: null);
        string res = $"<</Font <</F1 1 0 R>> /XObject <</I {image} 0 R /N {noSubtype} 0 R /D 1 0 R>>>>";
        Assert.Equal("ab", page.Run("BT /F1 10 Tf (ab) Tj ET /I Do /N Do /D Do /Missing Do 5 Do Do", res));
        Assert.Equal("ab", page.Run("BT /F1 10 Tf (ab) Tj ET /I Do", "<</XObject 5>>"));
        Assert.Empty(page.FormDepths);
    }

    [Fact]
    public void Form_that_cant_be_decoded_is_skipped()
    {
        var page = new Page();
        string res = page.Form("BT /F1 10 Tf (cd) Tj ET");
        Assert.Equal("ab", page.Run("BT /F1 10 Tf (ab) Tj ET /X Do", res, formsDecode: false));
        Assert.Equal([1], page.FormDepths);
    }

    [Fact]
    public void Forms_nest_only_so_deep()
    {
        var page = new Page();
        string res = page.Form("BT /F1 10 Tf (x) Tj ET /X Do", "/Matrix [1 0 0 1 0 -20]");
        Assert.Equal(string.Join("\n", Enumerable.Repeat("x", PdfTextExtractor.MaxFormDepth)), page.Run("/X Do", res));
        Assert.Equal(Enumerable.Range(1, PdfTextExtractor.MaxFormDepth), page.FormDepths);
    }

    [Fact]
    public void Content_that_is_already_deep_draws_fewer_forms()
    {
        var page = new Page();
        int res = page.Builder.Add(page.Form("/X Do"));
        byte[] file = page.Builder.Build(res);
        var doc = PdfDocument.Load(file, CancellationToken.None);
        var depths = new List<int>();
        var extractor = new PdfTextExtractor(doc, _ => PdfFont.Fallback, new PdfTextSink(new byte[64], _ => { }), (s, depth) =>
        {
            depths.Add(depth);
            return file.AsSpan(s.Start, s.Length).ToArray();
        });
        extractor.Run(Latin1("/X Do"), doc.Dict(new PdfRef(res)), PdfMatrix.Identity, depth: 5);
        Assert.Equal([6, 7, 8], depths);
    }

    [Fact]
    public void A_page_draws_only_so_many_forms()
    {
        var page = new Page();
        string res = page.Form("");
        page.Run(string.Concat(Enumerable.Repeat("/X Do ", PdfTextExtractor.MaxFormsPerPage + 5)), res);
        Assert.Equal(PdfTextExtractor.MaxFormsPerPage, page.FormDepths.Count);
    }

    [Fact]
    public void Forms_counted_from_outside_share_the_page_limit()
    {
        var page = new Page();
        string res = page.Form("");
        page.Run("/X Do /X Do /X Do", res, before: x =>
        {
            for (int i = 0; i < PdfTextExtractor.MaxFormsPerPage - 2; i++)
            {
                Assert.True(x.CountForm());
            }
        });
        Assert.Equal(2, page.FormDepths.Count);
    }

    [Fact]
    public void Count_form_says_no_at_the_limit_and_reset_starts_over()
    {
        var extractor = new PdfTextExtractor(new PdfDocument(), _ => PdfFont.Fallback, new PdfTextSink(new byte[8], _ => { }), (_, _) => Memory<byte>.Empty);
        for (int i = 0; i < PdfTextExtractor.MaxFormsPerPage; i++)
        {
            Assert.True(extractor.CountForm());
        }

        Assert.False(extractor.CountForm());
        extractor.NewPart();
        Assert.False(extractor.CountForm());
        extractor.Reset();
        Assert.True(extractor.CountForm());
    }

    [Fact]
    public void New_part_and_reset_dont_continue_the_text_before()
    {
        var text = new StringBuilder();
        byte[] buffer = new byte[64];
        var sink = new PdfTextSink(buffer, n => text.Append(Encoding.UTF8.GetString(buffer, 0, n)));
        var b = new PdfBuilder();
        b.Add("<</Type /Font /Subtype /Type1 /BaseFont /Courier>>");
        int res = b.Add("<</Font <</F1 1 0 R>>>>");
        byte[] file = b.Build(res);
        var doc = PdfDocument.Load(file, CancellationToken.None);
        var extractor = new PdfTextExtractor(doc, d => PdfFont.Load(doc, d, new PdfCMaps(_ => null)), sink, (_, _) => Memory<byte>.Empty);
        PdfDict resources = doc.Dict(new PdfRef(res))!;

        extractor.Run(Latin1("BT /F1 10 Tf (ab) Tj ET"), resources, PdfMatrix.Identity);
        extractor.Run(Latin1("BT /F1 10 Tf 0 100 Td (cd) Tj ET"), resources, PdfMatrix.Identity);
        extractor.NewPart();
        extractor.Run(Latin1("BT /F1 10 Tf 0 300 Td (ef) Tj ET"), resources, PdfMatrix.Identity);
        extractor.Reset();
        extractor.Run(Latin1("BT /F1 10 Tf 500 0 Td (gh) Tj ET"), resources, PdfMatrix.Identity);
        extractor.Run(Latin1("BT /F1 10 Tf 512 0 Td (ij) Tj ET"), resources, new PdfMatrix(1, 0, 0, 1, 0, 50));
        sink.Flush();
        Assert.Equal("ab\ncdefgh\nij", text.ToString());
    }

    [Fact]
    public void Rotated_text_is_read_along_its_direction()
    {
        // Drawn upward: each glyph goes 6 pt up, so the next string 12 up continues it, and 12 to the side starts a new line.
        Assert.Equal("abcd", Courier("0 1 -1 0 100 100 Tm (ab) Tj 0 1 -1 0 100 112 Tm (cd) Tj"));
        Assert.Equal("ab\ncd", Courier("0 1 -1 0 100 100 Tm (ab) Tj 0 1 -1 0 112 112 Tm (cd) Tj"));
        Assert.Equal("ab cd", Courier("0 1 -1 0 100 100 Tm (ab) Tj 0 1 -1 0 100 130 Tm (cd) Tj"));
        Assert.Equal("ab cd", Courier("0 1 -1 0 100 100 Tm (ab) Tj 0 1 -1 0 100 80 Tm (cd) Tj"));
        Assert.Equal("abcd", Courier("0 -1 1 0 100 100 Tm (ab) Tj 0 -1 1 0 100 88 Tm (cd) Tj"));
    }

    [Fact]
    public void Line_threshold_follows_the_font_size_on_the_page()
    {
        // At 20 pt (10 pt scaled by 2) a 9 pt drop stays on the line; at 10 pt it doesn't.
        Assert.Equal("abcd", Courier("1 0 0 2 0 0 Tm (ab) Tj 1 0 0 2 12 -9 Tm (cd) Tj"));
        Assert.Equal("ab\ncd", Courier("1 0 0 1 0 0 Tm (ab) Tj 1 0 0 1 12 -9 Tm (cd) Tj"));
        Assert.Equal("abcd", Courier("1 0 2 0 0 0 Tm (ab) Tj 1 0 0 1 12 -9 Tm (cd) Tj"));
        Assert.Equal("abcd", Courier("/F1 -20 Tf (ab) Tj 1 0 0 1 -24 -9 Tm (cd) Tj"));
    }

    [Fact]
    public void Degenerate_matrices_dont_break_the_text()
    {
        Assert.Equal("ab cd", Courier("0 0 0 0 0 0 Tm (ab) Tj 1 0 0 1 3 0 Tm (cd) Tj"));
        Assert.Equal("abcd", Courier("0 0 0 0 0 0 Tm (ab) Tj 1 0 0 1 0.1 0.4 Tm (cd) Tj"));
        Assert.Equal("ab\ncd", Courier("1 0 0 0 0 0 Tm (ab) Tj 1 0 0 1 12 0.6 Tm (cd) Tj"));
        Assert.Equal("abcd", Courier("/F1 0 Tf (ab) Tj 1 0 0 1 0 0.4 Tm (cd) Tj"));
    }

    [Fact]
    public void Positions_that_overflow_start_a_new_line()
    {
        string huge = string.Concat(Enumerable.Repeat("999999999999999 0 0 999999999999999 0 0 cm ", 25));
        // Every glyph drawn where the numbers overflow is on a line of its own.
        Assert.Equal("ab\nc\nd", Text($"BT /F1 10 Tf (ab) Tj ET {huge}BT /F1 10 Tf (cd) Tj ET"));
    }

    [Fact]
    public void Text_after_an_overflow_starts_a_new_line()
    {
        string huge = string.Concat(Enumerable.Repeat("999999999999999 0 0 999999999999999 0 0 cm ", 25));
        Assert.Equal("a\nb\ncd", Text($"q {huge}BT /F1 10 Tf (ab) Tj ET Q BT /F1 10 Tf (cd) Tj ET"));
    }

    [Fact]
    public void Number_operands_must_be_numbers()
    {
        Assert.Equal("abcd", Courier("(ab) Tj (x) Td 12 0 Td (cd) Tj"));
        Assert.Equal("abcd", Courier("(ab) Tj /a Ts 12 0 Td (cd) Tj"));
        Assert.Equal("abcd", Courier("(ab) Tj 0 /a TD 12 0 Td (cd) Tj"));
        Assert.Equal("abcd", Courier("(ab) Tj /a 50 Td 12 0 Td (cd) Tj"));
        Assert.Equal("abcd", Courier("(ab) Tj /a 50 TD 12 0 Td (cd) Tj"));
        Assert.Equal("abcd", Courier("/a Tz (ab) Tj 12 0 Td (cd) Tj"));
        Assert.Equal("a b c", Courier("/a Tw (a b) Tj 30 0 Td (c) Tj"));
        Assert.Equal("ab\ncd", Courier("12 TL (ab) Tj /a TL T* (cd) Tj"));
    }

    [Fact]
    public void Text_sink_flushes_when_full()
    {
        var page = new Page { BufferSize = 4 };
        Assert.Equal("abcdefgh ij\nkl", page.Run("BT /F1 10 Tf (abcdefgh) Tj 100 0 Td (ij) Tj 0 -100 Td (kl) Tj ET"));
    }

    [Fact]
    public void Sink_writes_utf8_and_turns_white_space_into_spaces()
    {
        var output = new List<string>();
        byte[] buffer = new byte[5];
        var sink = new PdfTextSink(buffer, n => output.Add(Encoding.UTF8.GetString(buffer, 0, n)));
        Assert.True(sink.AtBreak);
        sink.Space();
        Assert.True(sink.AtBreak);
        sink.Write("a\tb");
        Assert.False(sink.AtBreak);
        sink.Write("\u0001\u007f");
        Assert.False(sink.AtBreak);
        sink.Space();
        Assert.True(sink.AtBreak);
        sink.Space();
        sink.Write("é😀");
        sink.Write("x\ry\nz");
        sink.WriteUnknown();
        sink.NewLine();
        sink.Flush();
        sink.Flush();
        Assert.Equal(["a ", "b ", "é", "😀", "x\n", "y\n", "z" + Unknown + "\n"], output);
        Assert.True(sink.AtBreak);
    }

    [Fact]
    public void Sink_reset_drops_what_was_collected()
    {
        var output = new List<string>();
        byte[] buffer = new byte[16];
        var sink = new PdfTextSink(buffer, n => output.Add(Encoding.UTF8.GetString(buffer, 0, n)));
        sink.Write("abc");
        sink.Reset();
        Assert.True(sink.AtBreak);
        sink.Space();
        sink.Write("d");
        sink.Flush();
        Assert.Equal(["d"], output);
    }

    [Fact]
    public void Sink_keeps_room_for_a_whole_character()
    {
        var output = new List<string>();
        byte[] buffer = new byte[4];
        var sink = new PdfTextSink(buffer, n => output.Add(Encoding.UTF8.GetString(buffer, 0, n)));
        sink.Write("abc");
        sink.NewLine();
        sink.Write("d");
        sink.Space();
        sink.Write("ef");
        sink.Write("é");
        sink.Write(" ");
        sink.Write("g");
        sink.Flush();
        // A character needs room for 4 bytes; a space or line break needs room for 1.
        Assert.Equal(["a", "b", "c\n", "d ", "e", "f", "é ", "g"], output);
    }

    [Fact]
    public void Matrix_product_is_this_then_the_other()
    {
        var m = new PdfMatrix(2, 3, 5, 7, 11, 13);
        var n = new PdfMatrix(17, 19, 23, 29, 31, 37);
        Assert.Equal(new PdfMatrix(
            (2 * 17) + (3 * 23), (2 * 19) + (3 * 29),
            (5 * 17) + (7 * 23), (5 * 19) + (7 * 29),
            (11 * 17) + (13 * 23) + 31, (11 * 19) + (13 * 29) + 37), m.Times(n));
        Assert.Equal(((1 * 2) + (4 * 5) + 11.0, (1 * 3) + (4 * 7) + 13.0), m.Apply(1, 4));
        Assert.Equal(m, m.Times(PdfMatrix.Identity));
        Assert.Equal(m, PdfMatrix.Identity.Times(m));
        Assert.Equal(new PdfMatrix(1, 0, 0, 1, 3, 4), PdfMatrix.Translate(3, 4));
        Assert.Equal(new PdfMatrix(1, 0, 0, 1, 0, 0), PdfMatrix.Identity);
    }

    [Fact]
    public void Checkpoint_is_called_for_each_glyph_even_when_no_text_comes_out()
    {
        // The map gives a control character for "a", which isn't written.
        var page = new Page();
        int map = page.Builder.AddStream("", Latin1("1 beginbfchar <61> <0001> endbfchar"), filter: null);
        int font = page.Builder.Add($"<</Subtype /Type1 /BaseFont /Courier /ToUnicode {map} 0 R>>");
        int calls = 0;
        string text = page.Run("BT /F3 10 Tf (aaa) Tj [(aa) 5 (a)] TJ ET", $"<</Font <</F3 {font} 0 R>>>>", checkpoint: () => calls++);
        Assert.Equal("", text);
        Assert.Equal(6, calls);
    }
}
