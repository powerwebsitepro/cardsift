using System.Text;
using static Cardsift.Pdf.Tests.PdfBuilder;

namespace Cardsift.Pdf.Tests;

/// <summary>Reading the objects of a PDF file, see PdfDocument.cs.</summary>
public class PdfDocumentTests
{
    private static PdfDocument Load(string file) => PdfDocument.Load(Latin1(file), CancellationToken.None);

    private static PdfValue? Get(PdfDocument doc, int number) => doc.Resolve(new PdfRef(number));

    private static double? Number(PdfDocument doc, int number) => doc.NumberOf(new PdfRef(number));

    private static PdfValue? Parse(string text)
    {
        var lex = new PdfLexer(Latin1(text));
        return PdfParser.Parse(ref lex);
    }

    [Fact]
    public void Objects_are_found_by_their_headers()
    {
        PdfDocument doc = Load("%PDF-1.7\n1 0 obj 11 endobj\n2 0 obj\r\n22\nendobj 3  0\tobj 33 endobj\n0000004 00000 obj 44 endobj");
        Assert.Equal(11, Number(doc, 1));
        Assert.Equal(22, Number(doc, 2));
        Assert.Equal(33, Number(doc, 3));
        Assert.Equal(44, Number(doc, 4));
        Assert.Equal([1, 2, 3, 4], doc.FileObjects.Select(o => o.Number));
        Assert.All(doc.FileObjects, o => Assert.Equal(0, o.Generation));
    }

    [Fact]
    public void Generation_is_kept()
    {
        PdfDocument doc = Load("5 12 obj 1 endobj");
        PdfFileObject o = Assert.Single(doc.FileObjects);
        Assert.Equal((5, 12), (o.Number, o.Generation));
    }

    [Theory]
    [InlineData("1 0 objx 5 endobj")]
    [InlineData("1 0obj 5 endobj")]
    [InlineData("1 obj 5 endobj")]
    [InlineData("x1 0 obj 5 endobj")]
    [InlineData("1x 0 obj 5 endobj")]
    [InlineData("1 0x obj 5 endobj")]
    [InlineData("1 0000000 obj 5 endobj")]
    [InlineData("12345678901 0 obj 5 endobj")]
    [InlineData("9999999999 0 obj 5 endobj")]
    [InlineData("obj 5 endobj")]
    [InlineData(" obj 5 endobj")]
    [InlineData("0 obj 5 endobj")]
    [InlineData("1 0 obj")]
    public void Bad_headers_are_skipped(string file)
    {
        Assert.Empty(Load(file).FileObjects);
    }

    [Theory]
    [InlineData("1 000000 obj 5 endobj", 1)]
    [InlineData("1234567890 0 obj 5 endobj", 1234567890)]
    [InlineData("(x)1 0 obj 5 endobj", 1)]
    [InlineData("]1 0 obj 5 endobj", 1)]
    [InlineData("1 0 obj[5]endobj", 1)]
    [InlineData("1 0 obj<</A 5>>endobj", 1)]
    [InlineData("1 0 obj/A endobj", 1)]
    [InlineData("1 0 obj%c\n5 endobj", 1)]
    public void Good_headers_are_read(string file, int number)
    {
        Assert.Equal(number, Assert.Single(Load(file).FileObjects).Number);
    }

    [Fact]
    public void Object_numbers_are_read_backward_from_the_keyword_only()
    {
        // "obj" inside a string or a name is not a header.
        PdfDocument doc = Load("1 0 obj (2 0 obj) endobj 3 0 obj /obj endobj");
        Assert.Equal([1, 3], doc.FileObjects.Select(o => o.Number));
    }

    [Fact]
    public void The_later_definition_wins()
    {
        PdfDocument doc = Load("1 0 obj 10 endobj 2 0 obj 20 endobj 1 0 obj 11 endobj");
        Assert.Equal(11, Number(doc, 1));
        Assert.Equal(20, Number(doc, 2));
        Assert.Equal(3, doc.FileObjects.Count);
    }

    [Fact]
    public void Object_stream_objects_dont_replace_later_file_objects()
    {
        byte[] decoded = Latin1("7 0 8 3 71 81");
        PdfDocument doc = Load("7 0 obj 70 endobj 9 0 obj <</Type /ObjStm /N 2 /First 8>> stream\nxx\nendstream endobj 8 0 obj 80 endobj");
        doc.AddObjectStream(decoded, doc.Streams[0]);
        Assert.Equal(71, Number(doc, 7)); // the object stream is later in the file
        Assert.Equal(80, Number(doc, 8)); // the file object is later
    }

    [Fact]
    public void Object_stream_objects_are_read()
    {
        // Object 1 at offset 0, 2 at 2, 3 at 17 (a keyword, skipped), 4 at 99 (past the end), 5 at -1.
        byte[] decoded = Latin1("1 0 2 2 3 17 4 99 5 -1 6 0 6 ([x]) <</A 1>> true");
        int first = 27;
        Assert.Equal("6 ([x])", Encoding.Latin1.GetString(decoded, first, 7));
        PdfDocument doc = Load($"9 0 obj <</Type /ObjStm /N 6 /First {first}>> stream\nxx\nendstream endobj");
        doc.AddObjectStream(decoded, doc.Streams[0]);

        Assert.Equal(6, Number(doc, 1));
        Assert.IsType<PdfString>(Get(doc, 2));
        Assert.Null(Get(doc, 3));
        Assert.Null(Get(doc, 4));
        Assert.Null(Get(doc, 5));
        Assert.Equal(6, Number(doc, 6));
    }

    [Theory]
    [InlineData("1 0 2 3 41 42", 8, 8)]
    [InlineData("1 0\r\n2\t3 41 42", 9, 9)]
    [InlineData("1 0 (41) 42", 8, 4)]      // /First too large: the table ends where text starts
    [InlineData("1 -1 41 42", 5, 2)]
    [InlineData("1 0 41", 0, 0)]
    public void Object_stream_gives_the_length_of_its_position_table(string decoded, int first, int expected)
    {
        PdfDocument doc = Load($"9 0 obj <</Type /ObjStm /N 2 /First {first}>> stream\nxx\nendstream endobj");
        Assert.Equal(expected, doc.AddObjectStream(Latin1(decoded), doc.Streams[0]));
    }

    [Theory]
    [InlineData("/N 0 /First 4")]
    [InlineData("/N 1000001 /First 4")]
    [InlineData("/N 1 /First -1")]
    [InlineData("/N 1 /First 999")]
    [InlineData("/N 1")]
    [InlineData("/First 4")]
    [InlineData("/N /x /First 4")]
    public void Object_stream_with_bad_counts_is_skipped(string entries)
    {
        PdfDocument doc = Load($"9 0 obj <</Type /ObjStm {entries}>> stream\nxx\nendstream endobj");
        Assert.Equal(0, doc.AddObjectStream(Latin1("1 0 42"), doc.Streams[0]));
        Assert.Null(Get(doc, 1));
    }

    [Fact]
    public void Object_stream_reads_only_its_count_of_pairs()
    {
        PdfDocument doc = Load("9 0 obj <</Type /ObjStm /N 1 /First 8>> stream\nxx\nendstream endobj");
        doc.AddObjectStream(Latin1("1 0 2 3 41 42"), doc.Streams[0]);
        Assert.Equal(41, Number(doc, 1));
        Assert.Null(Get(doc, 2));
    }

    [Theory]
    [InlineData("1 0 x 3", 99)]
    [InlineData("1 x 2 3", null)]
    [InlineData("1", null)]
    public void Object_stream_pairs_stop_at_the_first_bad_one(string decoded, int? one)
    {
        PdfDocument doc = Load("9 0 obj <</Type /ObjStm /N 3 /First 10>> stream\nxx\nendstream endobj");
        doc.AddObjectStream(Latin1(decoded.PadRight(10) + "99 98"), doc.Streams[0]);
        Assert.Equal(one, Number(doc, 1));
        Assert.Null(Get(doc, 3));
    }

    [Fact]
    public void Damaged_object_in_an_object_stream_doesnt_stop_the_rest()
    {
        string deep = new('[', 40);
        byte[] decoded = Latin1($"1 0 2 41 {deep} 7");
        int first = 9;
        PdfDocument doc = Load($"9 0 obj <</Type /ObjStm /N 2 /First {first}>> stream\nxx\nendstream endobj");
        doc.AddObjectStream(decoded, doc.Streams[0]);
        Assert.Null(Get(doc, 1));
        Assert.Equal(7, Number(doc, 2));
    }

    [Fact]
    public void Stream_data_is_where_its_length_says()
    {
        PdfDocument doc = Load("1 0 obj <</Length 5>> stream\r\nab\ncd\nendstream endobj 2 0 obj 2 endobj");
        PdfStream s = Assert.Single(doc.Streams);
        Assert.Equal(5, s.Length);
        Assert.Equal("1 0 obj".Length + " <</Length 5>> stream\r\n".Length, s.Start);
        Assert.Equal(1, s.ObjectNumber);
        Assert.Equal(0, s.Position);
        Assert.Equal(2, Number(doc, 2));
        Assert.Same(s, Get(doc, 1));
    }

    [Theory]
    [InlineData("stream\nabcde\nendstream", 7, 5)]
    [InlineData("stream\r\nabcde\r\nendstream", 8, 5)]
    [InlineData("stream\rabcde\rendstream", 7, 5)]
    [InlineData("stream  \nabcde\nendstream", 9, 5)]
    [InlineData("stream abcde endstream", 7, 5)]
    [InlineData("stream\n\nabcde\nendstream", 7, 6)] // the length is wrong: the data runs to endstream
    [InlineData("stream\nabcde   \r\n endstream", 7, 5)]
    public void Stream_data_starts_after_one_line_end(string body, int start, int length)
    {
        string head = "1 0 obj <</Length 5>> ";
        PdfStream s = Assert.Single(Load(head + body + " endobj").Streams);
        Assert.Equal(head.Length + start, s.Start);
        Assert.Equal(length, s.Length);
    }

    [Theory]
    [InlineData("/Length 3", "abcde", 5)]
    [InlineData("/Length 50", "abcde", 5)]
    [InlineData("/Length -2", "abcde", 5)]
    [InlineData("/Length /x", "abcde", 5)]
    [InlineData("", "abcde", 5)]
    [InlineData("/Length 3", "abcde\r\n", 5)]
    [InlineData("/Length 3", "abcde\n", 5)]
    [InlineData("/Length 3", "abcde\r", 5)]
    [InlineData("/Length 3", "abcde\n\n", 6)]
    [InlineData("/Length 3", "", 0)]
    [InlineData("/Length 3", "\n", 0)]
    [InlineData("/Length 3", "\r\n", 0)]
    public void Wrong_length_runs_to_the_next_endstream(string length, string data, int expected)
    {
        string head = $"1 0 obj <<{length}>> stream\n";
        PdfStream s = Assert.Single(Load(head + data + "endstream endobj 2 0 obj 2 endobj").Streams);
        Assert.Equal(head.Length, s.Start);
        Assert.Equal(expected, s.Length);
        Assert.Equal(2, Number(Load(head + data + "endstream endobj 2 0 obj 2 endobj"), 2));
    }

    [Fact]
    public void Length_can_be_an_object_read_before()
    {
        PdfDocument doc = Load("2 0 obj 4 endobj 1 0 obj <</Length 2 0 R>> stream\nabcd \nendstream endobj");
        Assert.Equal(4, Assert.Single(doc.Streams).Length);
    }

    [Fact]
    public void Length_named_after_the_stream_isnt_known_yet()
    {
        PdfDocument doc = Load("1 0 obj <</Length 2 0 R>> stream\nabcd \nendstream endobj 2 0 obj 4 endobj");
        Assert.Equal(5, Assert.Single(doc.Streams).Length);
    }

    [Fact]
    public void Stream_without_an_end_runs_to_the_end_of_the_file()
    {
        PdfDocument doc = Load("1 0 obj <</Length 99>> stream\nabc 2 0 obj 5 endobj");
        PdfStream s = Assert.Single(doc.Streams);
        Assert.Equal("abc 2 0 obj 5 endobj".Length, s.Length);
        Assert.Null(Get(doc, 2));
    }

    [Fact]
    public void Objects_inside_stream_data_are_skipped()
    {
        PdfDocument doc = Load("1 0 obj <</Length 13>> stream\n2 0 obj 5 end\nendstream endobj 3 0 obj 3 endobj");
        Assert.Null(Get(doc, 2));
        Assert.Equal(3, Number(doc, 3));
        Assert.Equal([1, 3], doc.FileObjects.Select(o => o.Number));
    }

    [Fact]
    public void Length_at_the_very_end_of_the_file()
    {
        PdfDocument doc = Load("1 0 obj <</Length 3>> stream\nabc");
        PdfStream s = Assert.Single(doc.Streams);
        Assert.Equal(3, s.Length);
    }

    [Fact]
    public void Dictionary_without_stream_keyword_is_a_dictionary()
    {
        PdfDocument doc = Load("1 0 obj <</Length 3>> endobj stream");
        Assert.Empty(doc.Streams);
        Assert.IsType<PdfDict>(Get(doc, 1));
    }

    [Fact]
    public void Streams_are_listed_in_file_order_with_replaced_ones()
    {
        PdfDocument doc = Load("1 0 obj <<>> stream\na\nendstream endobj 2 0 obj <<>> stream\nb\nendstream endobj 1 0 obj <<>> stream\nc\nendstream endobj");
        Assert.Equal([1, 2, 1], doc.Streams.Select(s => s.ObjectNumber));
        Assert.Same(doc.Streams[2], Get(doc, 1));
    }

    [Fact]
    public void In_stream_finds_offsets_in_stream_data()
    {
        string file = "1 0 obj <<>> stream\nabc\nendstream endobj 2 0 obj <<>> stream\ndefg\nendstream endobj";
        PdfDocument doc = Load(file);
        int a = file.IndexOf("abc", StringComparison.Ordinal);
        int d = file.IndexOf("defg", StringComparison.Ordinal);
        Assert.False(doc.InStream(a - 1));
        Assert.True(doc.InStream(a));
        Assert.True(doc.InStream(a + 2));
        Assert.False(doc.InStream(a + 3));
        Assert.False(doc.InStream(d - 1));
        Assert.True(doc.InStream(d));
        Assert.True(doc.InStream(d + 3));
        Assert.False(doc.InStream(d + 4));
        Assert.False(doc.InStream(0));
        Assert.False(doc.InStream(file.Length));
        Assert.False(new PdfDocument().InStream(0));
    }

    [Fact]
    public void In_stream_works_with_many_streams()
    {
        var sb = new StringBuilder();
        var starts = new List<int>();
        for (int i = 1; i <= 9; i++)
        {
            sb.Append($"{i} 0 obj <<>> stream\n");
            starts.Add(sb.Length);
            sb.Append("xy\nendstream endobj\n");
        }

        PdfDocument doc = Load(sb.ToString());
        foreach (int s in starts)
        {
            Assert.False(doc.InStream(s - 1));
            Assert.True(doc.InStream(s));
            Assert.True(doc.InStream(s + 1));
            Assert.False(doc.InStream(s + 2));
        }
    }

    [Fact]
    public void Trailer_values_come_from_the_last_trailer_that_has_them()
    {
        PdfDocument doc = Load("trailer <</Root 1 0 R /Info 2 0 R /Size 3>> trailer <</Root 4 0 R /Size 5>>");
        Assert.Equal(4, Assert.IsType<PdfRef>(doc.TrailerValue("Root")).Number);
        Assert.Equal(2, Assert.IsType<PdfRef>(doc.TrailerValue("Info")).Number);
        Assert.Equal(5, Assert.IsType<PdfNumber>(doc.TrailerValue("Size")).Value);
        Assert.Null(doc.TrailerValue("ID"));
    }

    [Fact]
    public void Trailer_values_fall_back_to_the_last_xref_stream()
    {
        PdfDocument doc = Load("1 0 obj <</Type /XRef /Root 7 0 R /Info 8 0 R>> stream\nx\nendstream endobj "
            + "2 0 obj <</Type /XRef /Root 9 0 R>> stream\nx\nendstream endobj 3 0 obj <</Root 6 0 R>> stream\nx\nendstream endobj");
        Assert.Equal(9, Assert.IsType<PdfRef>(doc.TrailerValue("Root")).Number);
        Assert.Equal(8, Assert.IsType<PdfRef>(doc.TrailerValue("Info")).Number);
        Assert.Null(doc.TrailerValue("Size"));
    }

    [Fact]
    public void Trailer_inside_a_stream_isnt_read()
    {
        PdfDocument doc = Load("1 0 obj <<>> stream\ntrailer <</Root 5 0 R>>\nendstream endobj trailer <</Size 2>>");
        Assert.Null(doc.TrailerValue("Root"));
        Assert.Equal(2, Assert.IsType<PdfNumber>(doc.TrailerValue("Size")).Value);
    }

    [Fact]
    public void Trailer_word_without_a_dictionary_is_passed_over()
    {
        PdfDocument doc = Load("trailer 5 trailer [" + new string('[', 40) + "] trailer <</Size 3>> trailers");
        Assert.Equal(3, Assert.IsType<PdfNumber>(doc.TrailerValue("Size")).Value);
    }

    [Theory]
    [InlineData("trailer <</Encrypt 5 0 R>>", true)]
    [InlineData("trailer <</Size 5>>", false)]
    [InlineData("1 0 obj <</Type /XRef /Encrypt 5 0 R>> stream\nx\nendstream endobj", true)]
    [InlineData("1 0 obj <</Type /ObjStm /Encrypt 5 0 R>> stream\nx\nendstream endobj", false)]
    [InlineData("1 0 obj <</Type /XRef>> stream\nx\nendstream endobj", false)]
    [InlineData("1 0 obj <</Type /XRef /Encrypt 5 0 R>> endobj", false)]
    public void Encryption_is_seen_in_the_trailer_or_an_xref_stream(string file, bool encrypted)
    {
        Assert.Equal(encrypted, Load(file).Encrypted);
    }

    [Fact]
    public void Catalog_comes_from_the_last_trailer_with_a_root()
    {
        PdfDocument doc = Load("1 0 obj <</Type /Catalog /N 1>> endobj 2 0 obj <</Type /Catalog /N 2>> endobj 3 0 obj <</N 3>> endobj "
            + "trailer <</Root 1 0 R>> trailer <</Root 3 0 R>> trailer <</Root 9 0 R>> trailer <</Size 1>>");
        Assert.Equal(3, doc.NumberOf(doc.Catalog()!["N"]));
    }

    [Fact]
    public void Catalog_falls_back_to_the_last_xref_stream_with_a_root()
    {
        PdfDocument doc = Load("1 0 obj <</N 1>> endobj 2 0 obj <</N 2>> endobj "
            + "3 0 obj <</Type /XRef /Root 1 0 R>> stream\nx\nendstream endobj 4 0 obj <</Type /XRef /Root 2 0 R>> stream\nx\nendstream endobj "
            + "5 0 obj <</Type /XRef /Root 9 0 R>> stream\nx\nendstream endobj 6 0 obj <</Root 1 0 R>> stream\nx\nendstream endobj "
            + "trailer <</Root 9 0 R>>");
        Assert.Equal(2, doc.NumberOf(doc.Catalog()!["N"]));
    }

    [Fact]
    public void Catalog_falls_back_to_the_last_catalog_object_in_the_file()
    {
        PdfDocument doc = Load("5 0 obj <</Type /Catalog /N 5>> endobj 2 0 obj <</Type /Catalog /N 2>> endobj 3 0 obj <</Type /Pages /N 3>> endobj 1 0 obj 1 endobj");
        Assert.Equal(2, doc.NumberOf(doc.Catalog()!["N"]));
        Assert.Null(Load("1 0 obj <</Type /Pages>> endobj").Catalog());
    }

    [Fact]
    public void Pages_follow_the_page_tree_with_inherited_resources()
    {
        PdfDocument doc = Load("""
            1 0 obj <</Type /Catalog /Pages 2 0 R>> endobj
            2 0 obj <</Type /Pages /Resources <</N 2>> /Kids [3 0 R 4 0 R 6 0 R]>> endobj
            3 0 obj <</Type /Page /N 3 /Contents 10 0 R>> endobj
            4 0 obj <</Type /Pages /Resources 9 0 R /Kids [5 0 R 99 0 R]>> endobj
            5 0 obj <</Type /Page /N 5 /Contents [10 0 R 11 0 R 99 0 R 12 0 R]>> endobj
            6 0 obj <</N 6 /Resources <</N 60>> /Contents 12 0 R>> endobj
            9 0 obj <</N 4>> endobj
            10 0 obj <<>> stream
            a
            endstream endobj
            11 0 obj <<>> stream
            b
            endstream endobj
            12 0 obj <</X 1>> endobj
            trailer <</Root 1 0 R>>
            """);
        List<PdfPage> pages = doc.Pages();
        Assert.Equal([3, 5, 6], pages.Select(p => doc.NumberOf(p.Dict["N"])));
        Assert.Equal([2, 4, 60], pages.Select(p => doc.NumberOf(p.Resources!["N"])));
        Assert.Equal([1, 2, 0], pages.Select(p => p.Contents.Count));
        Assert.Equal([10, 11], pages[1].Contents.Select(s => s.ObjectNumber));
    }

    [Fact]
    public void A_page_tree_that_loops_is_read_once()
    {
        PdfDocument doc = Load("1 0 obj <</Type /Catalog /Pages 2 0 R>> endobj 2 0 obj <</Type /Pages /Kids [3 0 R 2 0 R 3 0 R]>> endobj "
            + "3 0 obj <</Type /Page>> endobj trailer <</Root 1 0 R>>");
        PdfPage page = Assert.Single(doc.Pages());
        Assert.Null(page.Resources);
        Assert.Empty(page.Contents);
    }

    [Fact]
    public void A_page_with_kids_is_still_a_page()
    {
        PdfDocument doc = Load("1 0 obj <</Type /Catalog /Pages 2 0 R>> endobj 2 0 obj <</Type /Pages /Kids [3 0 R]>> endobj "
            + "3 0 obj <</Type /Page /Kids [4 0 R] /N 3>> endobj 4 0 obj <</Type /Page /N 4>> endobj trailer <</Root 1 0 R>>");
        Assert.Equal([3.0], doc.Pages().Select(p => doc.NumberOf(p.Dict["N"])));
    }

    [Fact]
    public void A_deep_page_tree_stops_at_64_levels()
    {
        var sb = new StringBuilder("1 0 obj <</Type /Catalog /Pages 2 0 R>> endobj\n");
        for (int i = 2; i < 70; i++)
        {
            sb.Append($"{i} 0 obj <</Type /Pages /Kids [{i + 1} 0 R]>> endobj\n");
        }

        sb.Append("70 0 obj <</Type /Page /N 70>> endobj\n71 0 obj <</Type /Page /N 71>> endobj trailer <</Root 1 0 R>>");
        PdfDocument doc = Load(sb.ToString());

        // The tree gives nothing, so every page object is listed instead.
        Assert.Equal([70.0, 71.0], doc.Pages().Select(p => doc.NumberOf(p.Dict["N"])));
    }

    [Fact]
    public void A_page_tree_64_levels_deep_is_read()
    {
        var sb = new StringBuilder("1 0 obj <</Type /Catalog /Pages 2 0 R>> endobj\n");
        for (int i = 2; i < 66; i++)
        {
            sb.Append($"{i} 0 obj <</Type /Pages /Kids [{i + 1} 0 R]>> endobj\n");
        }

        sb.Append("66 0 obj <</Type /Page /N 66>> endobj\n71 0 obj <</Type /Page /N 71>> endobj trailer <</Root 1 0 R>>");
        PdfDocument doc = Load(sb.ToString());
        Assert.Equal([66.0], doc.Pages().Select(p => doc.NumberOf(p.Dict["N"])));
    }

    [Fact]
    public void Without_a_page_tree_every_page_object_is_listed_in_file_order()
    {
        PdfDocument doc = Load("""
            7 0 obj <</Type /Page /N 7 /Resources <</R 7>> /Contents 9 0 R>> endobj
            3 0 obj <</Type /Pages /N 3>> endobj
            2 0 obj <</Type /Page /N 2>> endobj
            9 0 obj <<>> stream
            x
            endstream endobj
            8 0 obj <</Type /Catalog /Pages 99 0 R>> endobj
            """);
        List<PdfPage> pages = doc.Pages();
        Assert.Equal([7, 2], pages.Select(p => doc.NumberOf(p.Dict["N"])));
        Assert.Equal(7, doc.NumberOf(pages[0].Resources!["R"]));
        Assert.Null(pages[1].Resources);
        Assert.Single(pages[0].Contents);
    }

    [Fact]
    public void File_with_no_pages_has_none()
    {
        Assert.Empty(Load("1 0 obj 5 endobj").Pages());
        Assert.Empty(new PdfDocument().Pages());
    }

    [Theory]
    [InlineData("", "None")]
    [InlineData("/Filter /FlateDecode", "Flate")]
    [InlineData("/Filter /Fl", "Flate")]
    [InlineData("/Filter [/FlateDecode]", "Flate")]
    [InlineData("/Filter [1 0 R]", "Flate")]
    [InlineData("/Filter 1 0 R", "Flate")]
    [InlineData("/Filter []", "None")]
    [InlineData("/Filter [/FlateDecode /FlateDecode]", "Other")]
    [InlineData("/Filter /LZWDecode", "Lzw")]
    [InlineData("/Filter /LZW", "Lzw")]
    [InlineData("/Filter [/LZWDecode] /DecodeParms [null]", "Lzw")]
    [InlineData("/Filter /LZWDecode /DecodeParms <</Predictor 1>>", "Lzw")]
    [InlineData("/Filter /LZWDecode /DecodeParms <</Predictor 2>>", "Other")]
    [InlineData("/Filter /ASCII85Decode", "Ascii85")]
    [InlineData("/Filter [/A85]", "Ascii85")]
    [InlineData("/Filter [/ASCII85Decode /LZWDecode]", "Ascii85Lzw")]
    [InlineData("/Filter [/ASCII85Decode /LZWDecode] /DecodeParms [null <</Predictor 12>>]", "Other")]
    [InlineData("/Filter [/ASCII85Decode /LZWDecode] /DecodeParms [<</Predictor 12>>]", "Ascii85Lzw")]
    [InlineData("/Filter [/A85 /Fl]", "Ascii85Flate")]
    [InlineData("/Filter [/ASCII85Decode 1 0 R]", "Ascii85Flate")]
    [InlineData("/Filter [/ASCII85Decode /FlateDecode] /DecodeParms [null <</Predictor 12>>]", "Other")]
    [InlineData("/Filter [/FlateDecode /ASCII85Decode]", "Other")]
    [InlineData("/Filter [/ASCII85Decode /ASCII85Decode]", "Other")]
    [InlineData("/Filter [/ASCII85Decode /DCTDecode]", "Other")]
    [InlineData("/Filter [/ASCII85Decode 9 0 R]", "Other")]
    [InlineData("/Filter [/ASCII85Decode /LZWDecode /FlateDecode]", "Other")]
    [InlineData("/Filter [/DCTDecode]", "Other")]
    [InlineData("/Filter 5", "Other")]
    [InlineData("/Filter 9 0 R", "None")]
    [InlineData("/Filter [9 0 R]", "None")]
    public void Filters_are_told_apart(string filter, string expected)
    {
        PdfDocument doc = Load($"1 0 obj /FlateDecode endobj 2 0 obj <<{filter}>> endobj");
        Assert.Equal(expected, doc.FilterOf(doc.Dict(new PdfRef(2))!).ToString());
    }

    [Theory]
    [InlineData("/Filter /LZWDecode", 1)]
    [InlineData("/Filter /LZWDecode /DecodeParms <</EarlyChange 1>>", 1)]
    [InlineData("/Filter /LZWDecode /DecodeParms <</EarlyChange 0>>", 0)]
    [InlineData("/Filter [/ASCII85Decode /LZWDecode] /DecodeParms [null <</EarlyChange 0>>]", 0)]
    [InlineData("/Filter [/ASCII85Decode /LZWDecode] /DecodeParms [<</EarlyChange 0>> null]", 1)]
    public void Early_change_is_read_from_the_last_filters_parameters(string dict, int expected)
    {
        PdfDocument doc = Load($"2 0 obj <<{dict}>> endobj");
        Assert.Equal(expected, doc.EarlyChange(doc.Dict(new PdfRef(2))!));
    }

    [Fact]
    public void References_are_followed_but_not_forever()
    {
        PdfDocument doc = Load("1 0 obj 2 0 R endobj 2 0 obj 3 0 R endobj 3 0 obj 42 endobj 4 0 obj 5 0 R endobj 5 0 obj 4 0 R endobj 6 0 obj 9 0 R endobj");
        Assert.Equal(42, Number(doc, 1));
        Assert.Null(Get(doc, 4));
        Assert.Null(Get(doc, 6));
        Assert.Null(doc.Resolve(null));
        Assert.Equal(7, doc.NumberOf(new PdfNumber(7)));
    }

    [Fact]
    public void References_can_be_16_long()
    {
        var sb = new StringBuilder();
        for (int i = 1; i <= 15; i++)
        {
            sb.Append($"{i} 0 obj {i + 1} 0 R endobj ");
        }

        sb.Append("16 0 obj 99 endobj 17 0 obj 1 0 R endobj");
        PdfDocument doc = Load(sb.ToString());
        Assert.Equal(99, Number(doc, 1)); // 16 hops
        Assert.Null(Get(doc, 17)); // 17 hops
    }

    [Fact]
    public void Dict_is_a_dictionary_or_a_streams()
    {
        PdfDocument doc = Load("1 0 obj <</A 1>> endobj 2 0 obj <</B 2>> stream\nx\nendstream endobj 3 0 obj 5 endobj");
        Assert.Equal(1, doc.NumberOf(doc.Dict(new PdfRef(1))!["A"]));
        Assert.Equal(2, doc.NumberOf(doc.Dict(new PdfRef(2))!["B"]));
        Assert.Null(doc.Dict(new PdfRef(3)));
        Assert.Null(doc.NameOf(new PdfRef(3)));
        Assert.Null(doc.NumberOf(new PdfRef(1)));
    }

    [Fact]
    public void Parser_reads_references_only_where_they_are_whole()
    {
        Assert.Equal(5, Assert.IsType<PdfRef>(Parse("5 0 R")).Number);
        Assert.Equal(5, Assert.IsType<PdfNumber>(Parse("5 0 Rx")).Value);
        Assert.Equal(5, Assert.IsType<PdfNumber>(Parse("5 0")).Value);
        Assert.Equal(5, Assert.IsType<PdfNumber>(Parse("5 65536 R")).Value);
        Assert.Equal(5, Assert.IsType<PdfRef>(Parse("5 65535 R")).Number);
        Assert.Equal(5, Assert.IsType<PdfNumber>(Parse("5 -1 R")).Value);
        Assert.Equal(-5, Assert.IsType<PdfNumber>(Parse("-5 0 R")).Value);
        Assert.Equal(0, Assert.IsType<PdfRef>(Parse("0 0 R")).Number);
        Assert.Equal(2147483648, Assert.IsType<PdfNumber>(Parse("2147483648 0 R")).Value);
        Assert.Equal(int.MaxValue, Assert.IsType<PdfRef>(Parse("2147483647 0 R")).Number);
        Assert.Equal(5, Assert.IsType<PdfNumber>(Parse("5 0.0 R")).Value);
        Assert.Equal(5.5, Assert.IsType<PdfNumber>(Parse("5.5 0 R")).Value);
    }

    [Fact]
    public void Parser_keeps_what_follows_a_number_that_isnt_a_reference()
    {
        var array = Assert.IsType<PdfArray>(Parse("[1 2 3 0 R 4 /x]"));
        Assert.Equal(5, array.Items.Count);
        Assert.Equal(1, Assert.IsType<PdfNumber>(array.Items[0]).Value);
        Assert.Equal(2, Assert.IsType<PdfNumber>(array.Items[1]).Value);
        Assert.Equal(3, Assert.IsType<PdfRef>(array.Items[2]).Number);
        Assert.Equal(4, Assert.IsType<PdfNumber>(array.Items[3]).Value);
        Assert.Equal("x", Assert.IsType<PdfName>(array.Items[^1]).Value);
    }

    [Fact]
    public void Parser_reads_every_kind_of_value()
    {
        var dict = Assert.IsType<PdfDict>(Parse("<</N 1.5 /S (a\\)b) /H <4142> /A [/x true] /D <</K null>> /Z null /K#20x false 5 /Y>>"));
        Assert.Equal(1.5, Assert.IsType<PdfNumber>(dict["N"]).Value);
        var s = Assert.IsType<PdfString>(dict["S"]);
        Assert.False(s.Hex);
        Assert.Equal((13, 4), (s.Start, s.Length));
        var h = Assert.IsType<PdfString>(dict["H"]);
        Assert.True(h.Hex);
        Assert.Equal(2, Assert.IsType<PdfArray>(dict["A"]).Items.Count);
        Assert.Equal("true", Assert.IsType<PdfKeyword>(Assert.IsType<PdfArray>(dict["A"]).Items[1]).Value);
        Assert.Empty(Assert.IsType<PdfDict>(dict["D"]).Items);
        Assert.False(dict.Items.ContainsKey("Z"));
        Assert.Equal("false", Assert.IsType<PdfKeyword>(dict["K x"]).Value);
        Assert.False(dict.Items.ContainsKey("Y"));
        Assert.Equal(["N", "S", "H", "A", "D", "K x"], dict.Items.Keys);
    }

    [Fact]
    public void Null_value_removes_an_earlier_key()
    {
        var dict = Assert.IsType<PdfDict>(Parse("<</A 1 /B 2 /A null>>"));
        Assert.Equal(["B"], dict.Items.Keys);
        Assert.Same(PdfKeyword.Null, Parse("null"));
        Assert.Equal("null", PdfKeyword.Null.Value);
    }

    [Fact]
    public void Parser_stops_unclosed_objects_at_keywords_that_end_them()
    {
        foreach (string end in new[] { "endobj", "stream", "endstream", "obj", "trailer", "xref" })
        {
            var lex = new PdfLexer(Latin1($"[1 2 {end} 3]"));
            var array = Assert.IsType<PdfArray>(PdfParser.Parse(ref lex));
            Assert.Equal(2, array.Items.Count);
            Assert.Equal(PdfTokenKind.Keyword, lex.Next());
            Assert.Equal(end, Encoding.Latin1.GetString(lex.Token));

            lex = new PdfLexer(Latin1($"<</A 1 {end} /B 2>>"));
            var dict = Assert.IsType<PdfDict>(PdfParser.Parse(ref lex));
            Assert.Equal(["A"], dict.Items.Keys);
            Assert.Equal(PdfTokenKind.Keyword, lex.Next());
            Assert.Equal(end, Encoding.Latin1.GetString(lex.Token));
        }
    }

    [Fact]
    public void Other_keywords_inside_objects_are_kept_or_skipped()
    {
        var array = Assert.IsType<PdfArray>(Parse("[1 endobjx >> 2]"));
        Assert.Equal(3, array.Items.Count);
        Assert.Equal("endobjx", Assert.IsType<PdfKeyword>(array.Items[1]).Value);

        var dict = Assert.IsType<PdfDict>(Parse("<</A 1 junk 5 [x] /B 2>>"));
        Assert.Equal(["A", "B"], dict.Items.Keys);
    }

    [Theory]
    [InlineData("[1 2")]
    [InlineData("<</A 1")]
    [InlineData("<</A")]
    [InlineData("<</A>>")]
    public void Objects_cut_off_by_the_end_are_kept(string text)
    {
        Assert.NotNull(Parse(text));
    }

    [Fact]
    public void Parser_returns_null_at_the_end_and_for_closing_marks()
    {
        Assert.Null(Parse(""));
        Assert.Null(Parse("]"));
        Assert.Null(Parse(">>"));
    }

    [Fact]
    public void Nesting_is_limited()
    {
        Assert.NotNull(Parse(new string('[', PdfParser.MaxDepth) + "1"));
        Assert.Throws<InvalidDataException>(() => Parse(new string('[', PdfParser.MaxDepth + 1) + "1"));
        Assert.NotNull(Parse(string.Concat(Enumerable.Repeat("<</A ", PdfParser.MaxDepth)) + "1"));
        Assert.Throws<InvalidDataException>(() => Parse(string.Concat(Enumerable.Repeat("<</A ", PdfParser.MaxDepth + 1)) + "1"));
    }

    [Fact]
    public void Too_deeply_nested_object_is_skipped_but_the_file_is_read()
    {
        PdfDocument doc = Load($"1 0 obj {new string('[', 40)} endobj 2 0 obj 2 endobj");
        Assert.Null(Get(doc, 1));
        Assert.Equal(2, Number(doc, 2));
    }

    [Fact]
    public void String_bytes_are_unescaped_or_decoded()
    {
        byte[] source = Latin1("(a\\101b) <41 42>");
        var lex = new PdfLexer(source);
        var literal = Assert.IsType<PdfString>(PdfParser.Parse(ref lex));
        var hex = Assert.IsType<PdfString>(PdfParser.Parse(ref lex));
        Assert.Equal("aAb", Encoding.Latin1.GetString(literal.Bytes(source)));
        Assert.Equal("AB", Encoding.Latin1.GetString(hex.Bytes(source)));
        Assert.Equal("(a\\101b) <41 42>", Encoding.Latin1.GetString(source)); // the source isn't changed
        Assert.Empty(hex.Bytes(source.AsSpan(0, 14)));
        Assert.Equal("AB", Encoding.Latin1.GetString(hex.Bytes(source.AsSpan(0, 15))));
    }

    [Fact]
    public void Decrypted_stream_can_be_shorter()
    {
        PdfStream s = Assert.Single(Load("1 3 obj <</Length 5>> stream\nabcde\nendstream endobj").Streams);
        Assert.Equal(3, s.Generation);
        s.Decrypted(2);
        Assert.Equal(2, s.Length);
    }

    [Fact]
    public void Built_files_read_back()
    {
        var b = new PdfBuilder();
        int font = b.Helvetica();
        int content = b.AddStream("", Latin1("BT ET"));
        int root = b.Pages($"<</Font <</F1 {font} 0 R>>>>", content);
        PdfDocument doc = PdfDocument.Load(b.Build(root), CancellationToken.None);
        PdfPage page = Assert.Single(doc.Pages());
        Assert.Equal(PdfFilter.Flate, doc.FilterOf(Assert.Single(page.Contents).Dict));
        Assert.NotNull(doc.Dict(page.Resources!["Font"]));
    }

    [Fact]
    public void Loading_can_be_cancelled()
    {
        var sb = new StringBuilder();
        for (int i = 1; i <= 5000; i++)
        {
            sb.Append($"{i} 0 obj {i} endobj\n");
        }

        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        byte[] file = Latin1(sb.ToString());
        Assert.Throws<OperationCanceledException>(() => PdfDocument.Load(file, cancel.Token));
        Assert.Equal(4095, PdfDocument.Load(Latin1(string.Join("\n", Enumerable.Range(1, 4095).Select(i => $"{i} 0 obj 1 endobj"))), cancel.Token).FileObjects.Count);
    }
}
