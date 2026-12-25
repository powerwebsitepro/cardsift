using System.Text;
using static Cardsift.Scanning.Tests.PdfBuilder;

namespace Cardsift.Scanning.Tests;

/// <summary>Reading PDF fonts: character codes, the text they stand for, and glyph widths, see PdfFont.cs.</summary>
public class PdfFontTests
{
    /// <summary>Loads font <paramref name="number"/> from a file built by <paramref name="b"/>; streams are written uncompressed.</summary>
    private static PdfFont Load(PdfBuilder b, int number)
    {
        byte[] file = b.Build(number);
        var doc = PdfDocument.Load(file, CancellationToken.None);
        return PdfFont.Load(doc, doc.Dict(new PdfRef(number))!, new PdfCMaps(s => file.AsSpan(s.Start, s.Length).ToArray()));
    }

    private static PdfFont Font(string dict, Action<PdfBuilder>? more = null)
    {
        var b = new PdfBuilder();
        more?.Invoke(b);
        return Load(b, b.Add(dict));
    }

    private static string CMap(string body) =>
        $"/CIDInit /ProcSet findresource begin 12 dict begin begincmap\n{body}\nendcmap CMapName currentdict /CMap defineresource pop end end";

    /// <summary>A font with a /ToUnicode map holding <paramref name="body"/>.</summary>
    private static PdfFont Mapped(string fontDict, string body)
    {
        var b = new PdfBuilder();
        int map = b.AddStream("", Latin1(CMap(body)), filter: null);
        return Load(b, b.Add($"<<{fontDict} /ToUnicode {map} 0 R>>"));
    }

    private static List<(int Bytes, uint Code)> Codes(PdfFont f, params byte[] s)
    {
        var list = new List<(int, uint)>();
        for (int i = 0; i < s.Length;)
        {
            int n = f.NextCode(s, i, out uint code);
            list.Add((n, code));
            i += n;
        }

        return list;
    }

    [Fact]
    public void Simple_font_codes_are_one_byte()
    {
        PdfFont f = Font("<</Type /Font /Subtype /Type1 /BaseFont /Helvetica>>");
        Assert.False(f.Composite);
        Assert.Equal([(1, 0x41u), (1, 0x81u), (1, 0x40u)], Codes(f, 0x41, 0x81, 0x40));
    }

    [Fact]
    public void Composite_font_codes_are_two_bytes_and_a_last_odd_byte_is_one()
    {
        PdfFont f = Font("<</Type /Font /Subtype /Type0 /Encoding /Identity-H>>");
        Assert.True(f.Composite);
        Assert.Equal([(2, 0x4142u), (2, 0x0001u), (1, 0x7Fu)], Codes(f, 0x41, 0x42, 0x00, 0x01, 0x7F));
    }

    [Fact]
    public void Codespace_ranges_of_an_embedded_cmap_split_mixed_length_codes()
    {
        var b = new PdfBuilder();
        int cmap = b.AddStream("/Type /CMap", Latin1(CMap(
            "3 begincodespacerange\n<00> <80>\n<8140> <FEFF>\n<000000> <0000> <0102030405> <0102030405>\nendcodespacerange")), filter: null);
        PdfFont f = Load(b, b.Add($"<</Type /Font /Subtype /Type0 /Encoding {cmap} 0 R>>"));

        // 0x41 is 1 byte; 0x8140 2 bytes; 0x81 0x20 matches nothing, so the shortest length is taken; 0xFF at the end too.
        Assert.Equal([(1, 0x41u), (2, 0x8140u), (1, 0x80u), (2, 0xFEFFu), (1, 0x81u), (1, 0x20u), (1, 0xFFu)],
            Codes(f, 0x41, 0x81, 0x40, 0x80, 0xFE, 0xFF, 0x81, 0x20, 0xFF));
    }

    [Fact]
    public void Codespace_can_have_several_ranges_of_one_length()
    {
        var b = new PdfBuilder();
        int cmap = b.AddStream("", Latin1(CMap( // Shift-JIS
            "4 begincodespacerange\n<00> <80>\n<8140> <9FFC>\n<A0> <DF>\n<E040> <FCFC>\nendcodespacerange")), filter: null);
        PdfFont f = Load(b, b.Add($"<</Subtype /Type0 /Encoding {cmap} 0 R>>"));

        Assert.Equal([(1, 0x41u), (2, 0x8140u), (1, 0xB1u), (2, 0xE040u), (1, 0x80u), (2, 0x9FFCu)],
            Codes(f, 0x41, 0x81, 0x40, 0xB1, 0xE0, 0x40, 0x80, 0x9F, 0xFC));
    }

    [Fact]
    public void Codes_can_be_three_or_four_bytes()
    {
        var b = new PdfBuilder();
        int cmap = b.AddStream("", Latin1(CMap(
            "3 begincodespacerange\n<00> <7F>\n<8EA1A1> <8EFEFE>\n<8FA1A1A1> <8FFEFEFE>\nendcodespacerange")), filter: null);
        PdfFont f = Load(b, b.Add($"<</Subtype /Type0 /Encoding {cmap} 0 R>>"));

        // The last code is cut short, so nothing matches and it's read as codes of the shortest length.
        Assert.Equal([(4, 0x8FA1A1A1u), (1, 0x41u), (3, 0x8EA1A1u), (4, 0x8FFEFEFEu), (1, 0x8Fu), (1, 0xA1u), (1, 0xA1u)],
            Codes(f, 0x8F, 0xA1, 0xA1, 0xA1, 0x41, 0x8E, 0xA1, 0xA1, 0x8F, 0xFE, 0xFE, 0xFE, 0x8F, 0xA1, 0xA1));
    }

    [Fact]
    public void Shortest_code_is_cut_at_the_end_of_the_string()
    {
        var b = new PdfBuilder();
        int cmap = b.AddStream("", Latin1(CMap("1 begincodespacerange\n<0000> <7FFF>\nendcodespacerange")), filter: null);
        PdfFont f = Load(b, b.Add($"<</Subtype /Type0 /Encoding {cmap} 0 R>>"));

        Assert.Equal([(2, 0x8001u), (1, 0x90u)], Codes(f, 0x80, 0x01, 0x90));
        Assert.Equal([(2, 0x0102u)], Codes(f, 0x01, 0x02));
    }

    [Fact]
    public void A_composite_fonts_codespace_can_come_from_its_unicode_map()
    {
        PdfFont f = Mapped("/Subtype /Type0 /Encoding /Identity-H",
            "1 begincodespacerange <00> <FF> endcodespacerange 1 beginbfchar <41> <0058> endbfchar");
        Assert.Equal([(1, 0x41u), (1, 0x42u)], Codes(f, 0x41, 0x42));
        Assert.Equal("X", f.Text(0x41));
    }

    [Fact]
    public void An_embedded_cmaps_codespace_wins_over_the_unicode_maps()
    {
        var b = new PdfBuilder();
        int cmap = b.AddStream("", Latin1(CMap("1 begincodespacerange <0000> <FFFF> endcodespacerange 1 beginbfchar <0041> <0059> endbfchar")), filter: null);
        int map = b.AddStream("", Latin1(CMap("1 begincodespacerange <00> <FF> endcodespacerange 1 beginbfchar <0041> <0058> endbfchar")), filter: null);
        PdfFont f = Load(b, b.Add($"<</Subtype /Type0 /Encoding {cmap} 0 R /ToUnicode {map} 0 R>>"));

        Assert.Equal([(2, 0x0041u)], Codes(f, 0x00, 0x41));
        Assert.Equal("X", f.Text(0x41)); // the embedded CMap's mappings aren't read, only the unicode map's
    }

    [Fact]
    public void Unicode_map_chars_and_ranges_give_text()
    {
        PdfFont f = Mapped("/Subtype /Type0 /Encoding /Identity-H", """
            3 beginbfchar
            <0003> <0020>
            <0011> <D83DDE00>
            <0012> <004100420043>
            endbfchar
            4 beginbfrange
            <0020> <0029> <0030>
            <0100> <0102> [<0041> <0042>]
            <0200> <0201> <>
            <0300> <0301> <00660069>
            endbfrange
            """);

        Assert.Equal(" ", f.Text(3));
        Assert.Equal("\U0001F600", f.Text(0x11));
        Assert.Equal("ABC", f.Text(0x12));
        Assert.Equal("0", f.Text(0x20));
        Assert.Equal("5", f.Text(0x25));
        Assert.Equal("9", f.Text(0x29));
        Assert.Null(f.Text(0x2A));
        Assert.Null(f.Text(0x1F));
        Assert.Equal("A", f.Text(0x100));
        Assert.Equal("B", f.Text(0x101));
        Assert.Null(f.Text(0x102)); // past the end of the list
        Assert.Null(f.Text(0x200)); // empty start
        Assert.Equal("fi", f.Text(0x300));
        Assert.Equal("fj", f.Text(0x301));
        Assert.Null(f.Text(0x4000));
    }

    [Fact]
    public void Bad_unicode_map_entries_are_skipped()
    {
        PdfFont f = Mapped("/Subtype /Type1", """
            1 beginbfchar <0102030405> <0058> endbfchar
            1 beginbfchar <42> <00590> endbfchar
            1 beginbfchar <43> 5 endbfchar
            1 beginbfchar <> <0058> endbfchar
            3 beginbfrange
            <0060> <0050> <0058>
            <0102030405> <0102030406> <0058>
            <70> <71> /name
            endbfrange
            1 beginbfrange <> <0001> <0058> endbfrange
            """);

        Assert.Null(f.Text(0x02030405)); // codes are at most 4 bytes
        Assert.Equal("Y", f.Text(0x42)); // an odd last byte is dropped
        Assert.Equal("C", f.Text(0x43)); // no destination: the base encoding's
        Assert.Null(f.Text(0)); // an empty code
        Assert.Equal("`", f.Text(0x60)); // a range that ends before it starts
        Assert.Equal("U", f.Text(0x55));
        Assert.Equal("p", f.Text(0x70)); // a name isn't a destination
        Assert.Null(f.Text(1));
    }

    [Fact]
    public void Codespace_in_a_simple_fonts_map_is_ignored()
    {
        PdfFont f = Mapped("/Subtype /TrueType", "1 begincodespacerange <0000> <FFFF> endcodespacerange 1 beginbfchar <31> <0039> endbfchar");
        Assert.Equal([(1, 0x31u), (1, 0x32u)], Codes(f, 0x31, 0x32));
        Assert.Equal("9", f.Text(0x31));
        Assert.Equal("2", f.Text(0x32));
    }

    [Fact]
    public void Arrays_in_a_map_keep_only_hex_strings()
    {
        PdfFont f = Mapped("/Subtype /Type0", "1 beginbfrange <0001> <0003> [<0041> (x) <0043>] endbfrange");
        Assert.Equal("A", f.Text(1));
        Assert.Equal("", f.Text(2));
        Assert.Equal("C", f.Text(3));
    }

    [Fact]
    public void Composite_font_without_a_map_gives_no_text()
    {
        PdfFont f = Font("<</Subtype /Type0 /Encoding /Identity-H>>");
        Assert.Null(f.Text(0x41));
        Assert.Equal(1000, f.Width(0x41));
    }

    [Fact]
    public void Fallback_font_is_ascii_500_units_wide()
    {
        PdfFont f = PdfFont.Fallback;
        Assert.Equal(" ", f.Text(0x20));
        Assert.Equal("~", f.Text(0x7E));
        Assert.Null(f.Text(0x1F));
        Assert.Null(f.Text(0x7F));
        Assert.Null(f.Text(0x80));
        Assert.Null(f.Text(0xA0));
        Assert.Null(f.Text(256));
        Assert.Equal(500, f.Width(0x41));
        Assert.Equal(0.001, f.Scale);
        Assert.False(f.Composite);
    }

    [Fact]
    public void WinAnsi_has_cp1252_in_its_upper_half()
    {
        PdfFont f = Font("<</Subtype /Type1 /Encoding /WinAnsiEncoding>>");
        string expected = "€\0‚ƒ„…†‡ˆ‰Š‹Œ\0Ž\0\0‘’“”•–—˜™š›œ\0žŸ";
        for (int c = 0x80; c < 0xA0; c++)
        {
            char e = expected[c - 0x80];
            Assert.Equal(e == '\0' ? null : e.ToString(), f.Text((uint)c));
        }

        Assert.Equal(" ", f.Text(0xA0));
        for (int c = 0xA1; c < 0x100; c++)
        {
            Assert.Equal(((char)c).ToString(), f.Text((uint)c));
        }

        Assert.Equal("A", f.Text(0x41));
        Assert.Null(f.Text(0x7F));
        Assert.Null(f.Text(0x1F));
    }

    [Theory]
    [InlineData("/MacRomanEncoding")]
    [InlineData("<</BaseEncoding /MacRomanEncoding>>")]
    public void MacRoman_has_only_its_non_breaking_space_in_the_upper_half(string encoding)
    {
        PdfFont f = Font($"<</Subtype /Type1 /Encoding {encoding}>>");
        Assert.Equal(" ", f.Text(0xCA));
        Assert.Null(f.Text(0xA9));
        Assert.Null(f.Text(0x80));
        Assert.Null(f.Text(0xA0));
        Assert.Equal("z", f.Text(0x7A));
    }

    [Theory]
    [InlineData("/StandardEncoding")]
    [InlineData("/SomethingElse")]
    [InlineData("5")]
    [InlineData("<<>>")]
    public void Other_encodings_are_ascii(string encoding)
    {
        PdfFont f = Font($"<</Subtype /Type1 /Encoding {encoding}>>");
        Assert.Equal("1", f.Text(0x31));
        Assert.Null(f.Text(0xCA));
        Assert.Null(f.Text(0x80));
        Assert.Null(f.Text(0xA9));
    }

    [Fact]
    public void Encoding_can_be_a_reference()
    {
        PdfFont f = Font("<</Subtype /Type1 /Encoding 1 0 R>>", b => b.Add("<</BaseEncoding /WinAnsiEncoding /Differences [65 /one]>>"));
        Assert.Equal("1", f.Text(65));
        Assert.Equal("€", f.Text(0x80));
    }

    /// <summary>A simple font whose /Differences give the glyph names in order from code 1.</summary>
    private static PdfFont WithGlyphs(IEnumerable<string> names) =>
        Font($"<</Subtype /Type1 /Encoding <</Differences [1 {string.Join(" ", names.Select(n => "/" + n))}]>>>>");

    [Fact]
    public void Ascii_glyph_names_give_their_characters()
    {
        string[] punctuation =
        [
            "space", "exclam", "quotedbl", "numbersign", "dollar", "percent", "ampersand", "quotesingle", "parenleft",
            "parenright", "asterisk", "plus", "comma", "hyphen", "period", "slash", "zero", "one", "two", "three", "four",
            "five", "six", "seven", "eight", "nine", "colon", "semicolon", "less", "equal", "greater", "question", "at",
        ];
        PdfFont f = WithGlyphs(punctuation);
        for (int i = 0; i < punctuation.Length; i++)
        {
            Assert.Equal(((char)(0x20 + i)).ToString(), f.Text((uint)(i + 1)));
        }

        string[] letters = [.. Enumerable.Range('A', 26).Select(c => ((char)c).ToString()), .. Enumerable.Range('a', 26).Select(c => ((char)c).ToString())];
        f = WithGlyphs(letters);
        for (int i = 0; i < letters.Length; i++)
        {
            Assert.Equal(letters[i], f.Text((uint)(i + 1)));
        }
    }

    [Fact]
    public void Other_named_glyphs_give_their_characters()
    {
        (string Name, string Text)[] glyphs =
        [
            ("bracketleft", "["), ("backslash", "\\"), ("bracketright", "]"), ("asciicircum", "^"), ("underscore", "_"),
            ("grave", "`"), ("braceleft", "{"), ("bar", "|"), ("braceright", "}"), ("asciitilde", "~"), ("minus", "-"),
            ("nbspace", " "), ("nonbreakingspace", " "), ("endash", "–"), ("emdash", "—"), ("quoteright", "’"),
            ("quoteleft", "‘"), ("hyphensoft", "-"), ("sfthyphen", "-"),
        ];
        PdfFont f = WithGlyphs(glyphs.Select(g => g.Name));
        for (int i = 0; i < glyphs.Length; i++)
        {
            Assert.Equal(glyphs[i].Text, f.Text((uint)(i + 1)));
        }
    }

    [Theory]
    [InlineData("zero.oldstyle", "0")]
    [InlineData("one.tf", "1")]
    [InlineData(".notdef", null)]
    [InlineData("uni0033", "3")]
    [InlineData("uni00340035", "45")]
    [InlineData("uni00e9", "é")]
    [InlineData("uni00E9.sc", "é")]
    [InlineData("uniZZZZ", null)]
    [InlineData("uni0034ZZZZ", null)]
    [InlineData("uni003", null)]
    [InlineData("uni00340", null)]
    [InlineData("uni", null)]
    [InlineData("u0036", "6")]
    [InlineData("u1F600", "\U0001F600")]
    [InlineData("u10FFFF", "\U0010FFFF")]
    [InlineData("u110000", null)]
    [InlineData("uD800", null)]
    [InlineData("uDFFF", null)]
    [InlineData("uD7FF", "\uD7FF")]
    [InlineData("uE000", "\uE000")]
    [InlineData("u003", null)]
    [InlineData("u12345678", null)]
    [InlineData("uZZZZ", null)]
    [InlineData("x0036", null)]
    [InlineData("Unknown", null)]
    [InlineData("g42", null)]
    public void Glyph_names_follow_the_adobe_glyph_list_rules(string name, string? text)
    {
        Assert.Equal(text, WithGlyphs([name]).Text(1));
    }

    [Fact]
    public void Differences_numbers_set_where_the_names_go()
    {
        PdfFont f = Font("<</Subtype /Type1 /Encoding <</BaseEncoding /WinAnsiEncoding /Differences [48 /nine /eight 300 /one -5 /two 255 /three /four 65 1 0 R]>>>>",
            b => b.Add("/five"));
        Assert.Equal("9", f.Text(48));
        Assert.Equal("8", f.Text(49));
        Assert.Equal("2", f.Text(50)); // untouched
        Assert.Equal("3", f.Text(255));
        Assert.Equal("5", f.Text(65));
        Assert.Equal("þ", f.Text(254)); // untouched WinAnsi
    }

    [Fact]
    public void Differences_without_a_number_start_at_code_zero()
    {
        PdfFont f = Font("<</Subtype /Type1 /Encoding <</Differences [/A /B]>>>>");
        Assert.Equal("A", f.Text(0));
        Assert.Equal("B", f.Text(1));
    }

    [Fact]
    public void A_unicode_map_wins_over_the_encoding()
    {
        PdfFont f = Mapped("/Subtype /Type1 /Encoding /WinAnsiEncoding", "1 beginbfchar <31> <0058> endbfchar");
        Assert.Equal("X", f.Text(0x31));
        Assert.Equal("2", f.Text(0x32));
        Assert.Equal("€", f.Text(0x80));
    }

    [Theory]
    [InlineData("/Helvetica", 556)]
    [InlineData("/Courier-Bold", 600)]
    [InlineData("/ABCDEF+courier", 600)]
    [InlineData("/Times-Roman", 500)]
    [InlineData("/TIMESNEWROMAN", 500)]
    [InlineData("/Arial", 556)]
    public void Standard_fonts_without_widths_get_typical_ones(string baseFont, double width)
    {
        Assert.Equal(width, Font($"<</Subtype /Type1 /BaseFont {baseFont}>>").Width(0x31));
    }

    [Fact]
    public void Only_the_first_127_characters_of_a_font_name_count()
    {
        Assert.Equal(600, Font($"<</Subtype /Type1 /BaseFont /{new string('x', 120)}Courier>>").Width(0x31));
        Assert.Equal(556, Font($"<</Subtype /Type1 /BaseFont /{new string('x', 121)}Courier>>").Width(0x31));
    }

    [Fact]
    public void Font_without_a_base_font_gets_the_helvetica_width()
    {
        Assert.Equal(556, Font("<</Subtype /Type1>>").Width(0x31));
    }

    [Theory]
    [InlineData("/MissingWidth 250", 250)]
    [InlineData("/MissingWidth 0", 600)]
    [InlineData("/MissingWidth -3", 600)]
    [InlineData("/MissingWidth /x", 600)]
    public void Missing_width_counts_only_when_positive(string entry, double width)
    {
        PdfFont f = Font("<</Subtype /TrueType /BaseFont /Courier /FontDescriptor 1 0 R>>", b => b.Add($"<</Type /FontDescriptor {entry}>>"));
        Assert.Equal(width, f.Width(0x31));
    }

    [Fact]
    public void Simple_font_widths_start_at_the_first_char()
    {
        PdfFont f = Font("<</Subtype /Type1 /BaseFont /Times-Roman /FirstChar 48 /Widths [100 200 /x 1 0 R]>>", b => b.Add("400"));
        Assert.Equal(500, f.Width(47));
        Assert.Equal(100, f.Width(48));
        Assert.Equal(200, f.Width(49));
        Assert.Equal(500, f.Width(50)); // not a number
        Assert.Equal(400, f.Width(51));
        Assert.Equal(500, f.Width(52));
    }

    [Theory]
    [InlineData("/FirstChar 256")]
    [InlineData("/FirstChar -1")]
    [InlineData("/FirstChar /x")]
    [InlineData("")]
    public void Widths_with_a_bad_first_char_are_ignored(string firstChar)
    {
        PdfFont f = Font($"<</Subtype /Type1 /BaseFont /Times {firstChar} /Widths [100 100 100]>>");
        Assert.Equal(500, f.Width(0));
        Assert.Equal(500, f.Width(255));
        Assert.Equal(500, f.Width(256));
    }

    [Fact]
    public void Widths_stop_at_code_255()
    {
        PdfFont f = Font("<</Subtype /Type1 /BaseFont /Times /FirstChar 254 /Widths [1 2 3 4]>>");
        Assert.Equal(1, f.Width(254));
        Assert.Equal(2, f.Width(255));
        Assert.Equal(500, f.Width(256));
        Assert.Equal(500, f.Width(257));
    }

    [Fact]
    public void Cid_widths_read_both_forms()
    {
        PdfFont f = Font("<</Subtype /Type0 /DescendantFonts [1 0 R]>>",
            b => b.Add("<</Subtype /CIDFontType2 /DW 333 /W [1 [100 /x 300] 10 12 700 -4 [9] 20 15 9 30 /x 40 [50] 60 61]>>"));
        Assert.Equal(333, f.Width(0));
        Assert.Equal(100, f.Width(1));
        Assert.Equal(333, f.Width(2)); // not a number
        Assert.Equal(300, f.Width(3));
        Assert.Equal(333, f.Width(4));
        Assert.Equal(333, f.Width(9));
        Assert.Equal(700, f.Width(10));
        Assert.Equal(700, f.Width(11));
        Assert.Equal(700, f.Width(12));
        Assert.Equal(333, f.Width(13));
        Assert.Equal(333, f.Width(20)); // last before first: skipped
        Assert.Equal(333, f.Width(15));
        Assert.Equal(50, f.Width(40));
        Assert.Equal(333, f.Width(60)); // a range with no width
        Assert.Equal(333, f.Width(61));
    }

    [Fact]
    public void Cid_width_range_can_be_one_code()
    {
        PdfFont f = Font("<</Subtype /Type0 /DescendantFonts [1 0 R]>>", b => b.Add("<</W [5 5 250]>>"));
        Assert.Equal(1000, f.Width(4));
        Assert.Equal(250, f.Width(5));
        Assert.Equal(1000, f.Width(6));
    }

    [Fact]
    public void Earlier_cid_width_ranges_win()
    {
        PdfFont f = Font("<</Subtype /Type0 /DescendantFonts [1 0 R]>>", b => b.Add("<</W [1 9 100 5 20 200]>>"));
        Assert.Equal(100, f.Width(5));
        Assert.Equal(200, f.Width(10));
    }

    [Theory]
    [InlineData("<</Subtype /Type0>>")]
    [InlineData("<</Subtype /Type0 /DescendantFonts []>>")]
    [InlineData("<</Subtype /Type0 /DescendantFonts 5>>")]
    [InlineData("<</Subtype /Type0 /DescendantFonts [5]>>")]
    public void Composite_font_without_a_cid_font_is_1000_units_wide(string dict)
    {
        Assert.Equal(1000, Font(dict).Width(7));
    }

    [Fact]
    public void Cid_font_without_a_default_width_is_1000_units_wide()
    {
        PdfFont f = Font("<</Subtype /Type0 /DescendantFonts [1 0 R]>>", b => b.Add("<</W 5>>"));
        Assert.Equal(1000, f.Width(7));
    }

    [Theory]
    [InlineData("/Type3", "[0.01 0 0 0.01 0 0]", 0.01)]
    [InlineData("/Type3", "[-0.002 0 0 0.002 0 0]", 0.002)]
    [InlineData("/Type3", "[0 0 0 0.01 0 0]", 0.001)]
    [InlineData("/Type3", "[0.01 0 0 0.01 0]", 0.001)]
    [InlineData("/Type3", "[/a 0 0 0.01 0 0]", 0.001)]
    [InlineData("/Type1", "[0.01 0 0 0.01 0 0]", 0.001)]
    public void Type3_fonts_set_their_own_scale(string subtype, string matrix, double scale)
    {
        Assert.Equal(scale, Font($"<</Subtype {subtype} /FontMatrix {matrix}>>").Scale, 12);
    }

    [Fact]
    public void Map_that_cant_be_decoded_is_ignored()
    {
        var b = new PdfBuilder();
        int map = b.AddStream("", Latin1(CMap("1 beginbfchar <31> <0058> endbfchar")), filter: null);
        int number = b.Add($"<</Subtype /Type1 /ToUnicode {map} 0 R>>");
        byte[] file = b.Build(number);
        var doc = PdfDocument.Load(file, CancellationToken.None);
        PdfFont f = PdfFont.Load(doc, doc.Dict(new PdfRef(number))!, new PdfCMaps(_ => null));
        Assert.Equal("1", f.Text(0x31));
    }

    [Fact]
    public void Decoded_maps_are_cleared_after_reading()
    {
        var b = new PdfBuilder();
        int cmap = b.AddStream("", Latin1(CMap("1 begincodespacerange <00> <FF> endcodespacerange")), filter: null);
        int map = b.AddStream("", Latin1(CMap("1 beginbfchar <31> <0058> endbfchar")), filter: null);
        int number = b.Add($"<</Subtype /Type0 /Encoding {cmap} 0 R /ToUnicode {map} 0 R>>");
        byte[] file = b.Build(number);
        var doc = PdfDocument.Load(file, CancellationToken.None);
        var decoded = new List<byte[]>();
        PdfFont f = PdfFont.Load(doc, doc.Dict(new PdfRef(number))!, new PdfCMaps(s =>
        {
            byte[] d = file.AsSpan(s.Start, s.Length).ToArray();
            decoded.Add(d);
            return d;
        }));

        Assert.Equal(2, decoded.Count);
        Assert.All(decoded, d => Assert.True(d.All(x => x == 0)));
        Assert.Equal("X", f.Text(0x31));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Map_that_fonts_share_is_decoded_once_even_when_it_cant_be(bool works)
    {
        var b = new PdfBuilder();
        int map = b.AddStream("", Latin1(CMap("1 beginbfchar <31> <0058> endbfchar")), filter: null);
        int[] numbers = [.. Enumerable.Range(0, 20).Select(_ => b.Add($"<</Subtype /Type1 /ToUnicode {map} 0 R>>"))];
        byte[] file = b.Build(numbers[0]);
        var doc = PdfDocument.Load(file, CancellationToken.None);
        int decoded = 0;
        var maps = new PdfCMaps(s =>
        {
            decoded++;
            return works ? file.AsSpan(s.Start, s.Length).ToArray() : null;
        });

        Assert.All(numbers, n => Assert.Equal(works ? "X" : "1", PdfFont.Load(doc, doc.Dict(new PdfRef(n))!, maps).Text(0x31)));
        Assert.Equal(1, decoded);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Map_shared_by_different_kinds_of_font_serves_each(bool encodingFirst)
    {
        // As /Encoding it gives only its code space; as a simple font's /ToUnicode, only its text.
        var b = new PdfBuilder();
        int map = b.AddStream("", Latin1(CMap("1 begincodespacerange <000000> <FFFFFF> endcodespacerange 1 beginbfchar <31> <0058> endbfchar")), filter: null);
        int encoding = b.Add($"<</Subtype /Type0 /Encoding {map} 0 R>>");
        int simple = b.Add($"<</Subtype /Type1 /ToUnicode {map} 0 R>>");
        int toUnicode = b.Add($"<</Subtype /Type0 /Encoding /Identity-H /ToUnicode {map} 0 R>>");
        byte[] file = b.Build(encoding);
        var doc = PdfDocument.Load(file, CancellationToken.None);
        var maps = new PdfCMaps(s => file.AsSpan(s.Start, s.Length).ToArray());
        int[] order = encodingFirst ? [encoding, simple, toUnicode] : [toUnicode, simple, encoding];
        Dictionary<int, PdfFont> fonts = order.ToDictionary(n => n, n => PdfFont.Load(doc, doc.Dict(new PdfRef(n))!, maps));

        Assert.Equal([(3, 0x31u)], Codes(fonts[encoding], 0, 0, 0x31));
        Assert.Null(fonts[encoding].Text(0x31));
        Assert.Equal([(1, 0x31u)], Codes(fonts[simple], 0x31));
        Assert.Equal("X", fonts[simple].Text(0x31));
        Assert.Equal([(3, 0x31u)], Codes(fonts[toUnicode], 0, 0, 0x31));
        Assert.Equal("X", fonts[toUnicode].Text(0x31));
    }

    [Fact]
    public void Width_ranges_cover_large_codes()
    {
        PdfFont f = Font("<</Subtype /Type0 /DescendantFonts [1 0 R]>>",
            b => b.Add("<</W [65000 70000 1 4294967290 5000000000 2]>>"));
        Assert.Equal(1, f.Width(65000));
        Assert.Equal(1, f.Width(70000));
        Assert.Equal(1000, f.Width(70001));
        Assert.Equal(2, f.Width(uint.MaxValue));
    }

    [Fact]
    public void Map_text_is_utf16()
    {
        PdfFont f = Mapped("/Subtype /Type0", "1 beginbfchar <0001> <00e900410000> endbfchar");
        Assert.Equal("éA\0", f.Text(1));
    }

    [Fact]
    public void Text_of_one_code_is_cut_after_512_bytes()
    {
        string a255 = new('a', 255);
        static string Hex(string s) => Convert.ToHexString(Encoding.BigEndianUnicode.GetBytes(s));
        PdfFont f = Mapped("/Subtype /Type0", $"""
            3 beginbfchar
            <0001> <{Hex(a255 + "b")}>
            <0002> <{Hex(a255 + "bc")}>
            <0003> <{Hex(a255 + "\U0001F600")}>
            endbfchar
            2 beginbfrange
            <0004> <0004> <{Hex(a255 + "bc")}>
            <0005> <0005> [<{Hex(a255 + "bc")}>]
            endbfrange
            """);
        Assert.Equal(a255 + "b", f.Text(1));
        Assert.Equal(a255 + "b", f.Text(2));
        Assert.Equal(a255, f.Text(3)); // not half a character
        Assert.Equal(a255 + "b", f.Text(4));
        Assert.Equal(a255 + "b", f.Text(5));
    }

    [Fact]
    public void Glyph_name_for_more_text_than_a_code_can_have_gives_none()
    {
        static string Name(int characters) => "uni" + string.Concat(Enumerable.Repeat("0041", characters));
        PdfFont f = Font($"<</Subtype /Type1 /Encoding <</Differences [65 /{Name(256)} /{Name(257)}]>>>>");
        Assert.Equal(new string('A', 256), f.Text(65));
        Assert.Null(f.Text(66));
    }

    [Fact]
    public void Differences_can_give_every_code_its_own_number()
    {
        string all = string.Concat(Enumerable.Range(0, 256).Select(i => $"{i} /uni{0x100 + i:X4} "));
        PdfFont f = Font($"<</Subtype /Type1 /Encoding <</Differences [{all}]>>>>");
        Assert.All(Enumerable.Range(0, 256), i => Assert.Equal(((char)(0x100 + i)).ToString(), f.Text((uint)i)));
    }

    [Fact]
    public void Cid_width_lists_win_over_ranges_and_the_last_list_wins()
    {
        PdfFont f = Font("<</Subtype /Type0 /DescendantFonts [1 0 R]>>",
            b => b.Add("<</W [1 9 100 3 [31 32 33] 4 [44] 7 [/x] 8 [] 4294967295 [5 6]]>>"));
        Assert.Equal(100, f.Width(2));
        Assert.Equal(31, f.Width(3));
        Assert.Equal(44, f.Width(4));
        Assert.Equal(33, f.Width(5));
        Assert.Equal(100, f.Width(6));
        Assert.Equal(100, f.Width(7)); // not a number: the range has it
        Assert.Equal(100, f.Width(8)); // an empty list
        Assert.Equal(1000, f.Width(0));
        Assert.Equal(5, f.Width(uint.MaxValue));
    }

    [Fact]
    public void Fonts_share_a_width_table_but_not_their_default_width()
    {
        var b = new PdfBuilder();
        int w = b.Add("[1 [100] 2 3 200]");
        int[] numbers = [.. new[] { 300, 400 }.Select(dw => b.Add($"<</Subtype /Type0 /DescendantFonts [<</DW {dw} /W {w} 0 R>>]>>"))];
        byte[] file = b.Build(numbers[0]);
        var doc = PdfDocument.Load(file, CancellationToken.None);
        var maps = new PdfCMaps(_ => null);
        PdfFont[] fonts = [.. numbers.Select(n => PdfFont.Load(doc, doc.Dict(new PdfRef(n))!, maps))];
        Assert.All(fonts, f => Assert.Equal((100, 200), (f.Width(1), f.Width(3))));
        Assert.Equal((300, 400), (fonts[0].Width(4), fonts[1].Width(4)));
        var array = (PdfArray)doc.Resolve(new PdfRef(w))!;
        Assert.Same(maps.Widths(doc, array), maps.Widths(doc, array));
    }
}
