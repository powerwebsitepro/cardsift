using System.Text;

namespace Cardsift.Scanning.Tests;

/// <summary>Splitting PDF bytes into tokens, and undoing string and name escapes, see PdfLexer.cs.</summary>
public class PdfLexerTests
{
    private static byte[] Latin1(string s) => Encoding.Latin1.GetBytes(s);

    /// <summary>Each token as kind and text, with numbers as their value.</summary>
    private static List<string> Tokens(string input)
    {
        byte[] data = Latin1(input);
        var lex = new PdfLexer(data);
        var list = new List<string>();
        while (lex.Next() != PdfTokenKind.End)
        {
            string text = Encoding.Latin1.GetString(lex.Token);
            list.Add(lex.Kind switch
            {
                PdfTokenKind.Integer => $"Integer {lex.Integer}",
                PdfTokenKind.Real => FormattableString.Invariant($"Real {lex.Number}"),
                _ => $"{lex.Kind} {text}",
            });
        }

        Assert.Equal(PdfTokenKind.End, lex.Kind);
        Assert.Equal(0, lex.Length);
        Assert.Equal(data.Length, lex.Position);
        return list;
    }

    [Fact]
    public void Every_kind_of_token_is_read()
    {
        Assert.Equal(
            [
                "DictStart <<", "Name Type", "Name Page", "ArrayStart [", "Integer 1", "Integer -2", "Real 3.5", "ArrayEnd ]",
                "String a (b) c", "HexString 41 42", "Keyword obj", "Keyword }", "Keyword {", "Keyword )", "Keyword >", "DictEnd >>",
            ],
            Tokens("<</Type/Page[1 -2 3.5](a (b) c)<41 42>obj}{)> >>"));
    }

    [Fact]
    public void White_space_and_comments_are_skipped()
    {
        Assert.Equal(["Integer 1", "Integer 2", "Integer 3", "Integer 4"], Tokens("\0\t1\n\f2\r 3 % comment ( [ \r4 %last"));
        Assert.Empty(Tokens(" \t\r\n\f\0 % only a comment"));
    }

    [Fact]
    public void A_comment_ends_at_a_carriage_return_too()
    {
        Assert.Equal(["Integer 5"], Tokens("%a\r5"));
    }

    [Theory]
    [InlineData("0", "Integer 0")]
    [InlineData("+17", "Integer 17")]
    [InlineData("-17", "Integer -17")]
    [InlineData("4.", "Real 4")]
    [InlineData("-.002", "Real -0.002")]
    [InlineData("12.75", "Real 12.75")]
    [InlineData("+.5", "Real 0.5")]
    [InlineData("1.2.3", "Keyword 1.2.3")]
    [InlineData("-", "Keyword -")]
    [InlineData("+", "Keyword +")]
    [InlineData(".", "Keyword .")]
    [InlineData("1e5", "Keyword 1e5")]
    [InlineData("12a", "Keyword 12a")]
    [InlineData("--1", "Keyword --1")]
    [InlineData("true", "Keyword true")]
    [InlineData("T*", "Keyword T*")]
    public void Numbers_and_keywords_are_told_apart(string input, string expected)
    {
        Assert.Equal([expected], Tokens(input));
    }

    [Fact]
    public void Large_integers_are_capped()
    {
        var lex = new PdfLexer(Latin1("99999999999999999999 -99999999999999999999"));
        Assert.Equal(PdfTokenKind.Integer, lex.Next());
        Assert.Equal(1e15, lex.Number);
        Assert.Equal(1_000_000_000_000_000, lex.Integer);
        Assert.Equal(PdfTokenKind.Integer, lex.Next());
        Assert.Equal(-1e15, lex.Number);
        Assert.Equal(-1_000_000_000_000_000, lex.Integer);
    }

    [Fact]
    public void Token_positions_are_exact()
    {
        var lex = new PdfLexer(Latin1("  /Ab#20c (x\\)y) <0a1> 12 [ << >>"));
        Assert.Equal(PdfTokenKind.Name, lex.Next());
        Assert.Equal((3, 6, 9), (lex.Start, lex.Length, lex.Position));
        Assert.Equal(PdfTokenKind.String, lex.Next());
        Assert.Equal((11, 4, 16), (lex.Start, lex.Length, lex.Position));
        Assert.Equal(PdfTokenKind.HexString, lex.Next());
        Assert.Equal((18, 3, 22), (lex.Start, lex.Length, lex.Position));
        Assert.Equal(PdfTokenKind.Integer, lex.Next());
        Assert.Equal((23, 2, 25), (lex.Start, lex.Length, lex.Position));
        Assert.Equal(PdfTokenKind.ArrayStart, lex.Next());
        Assert.Equal((26, 1, 27), (lex.Start, lex.Length, lex.Position));
        Assert.Equal(PdfTokenKind.DictStart, lex.Next());
        Assert.Equal((28, 2, 30), (lex.Start, lex.Length, lex.Position));
        Assert.Equal(PdfTokenKind.DictEnd, lex.Next());
        Assert.Equal((31, 2, 33), (lex.Start, lex.Length, lex.Position));
        Assert.Equal(PdfTokenKind.End, lex.Next());
        Assert.Equal(33, lex.Start);
    }

    [Fact]
    public void Lexer_can_start_part_way_in()
    {
        var lex = new PdfLexer(Latin1("1 2 3"), 2);
        Assert.Equal(PdfTokenKind.Integer, lex.Next());
        Assert.Equal(2, lex.Integer);
    }

    [Fact]
    public void Unclosed_strings_end_at_the_end_of_the_input()
    {
        Assert.Equal(["String a(b)"], Tokens("(a(b)"));
        Assert.Equal(["HexString 4142"], Tokens("<4142"));
        Assert.Equal(["String ab\\"], Tokens("(ab\\"));
        Assert.Equal(["Name "], Tokens("/"));
        Assert.Equal(["Name a", "Name b"], Tokens("/a/b"));
    }

    [Fact]
    public void Single_angle_brackets_at_the_end_are_not_dictionary_marks()
    {
        Assert.Equal(["HexString "], Tokens("<"));
        Assert.Equal(["Keyword >"], Tokens(">"));
    }

    [Fact]
    public void Names_stop_at_delimiters_and_white_space()
    {
        Assert.Equal(
            ["Name a", "String x", "Name b", "HexString 00", "Name c", "ArrayStart [", "Name d", "Name e", "Name f", "Keyword {", "Name g", "Keyword }"],
            Tokens("/a(x)/b<00>/c[/d /e%x\n/f{/g}"));
    }

    [Fact]
    public void Is_matches_only_the_whole_keyword()
    {
        var lex = new PdfLexer(Latin1("ID IDs /ID (ID)"));
        lex.Next();
        Assert.True(lex.Is("ID"u8));
        lex.Next();
        Assert.False(lex.Is("ID"u8));
        lex.Next();
        Assert.False(lex.Is("ID"u8));
        lex.Next();
        Assert.False(lex.Is("ID"u8));
    }

    [Fact]
    public void Character_classes_are_as_the_standard_has_them()
    {
        byte[] white = [0, 9, 10, 12, 13, 32];
        byte[] delimiters = Latin1("()<>[]{}/%");
        for (int b = 0; b < 256; b++)
        {
            Assert.Equal(white.Contains((byte)b), PdfLexer.IsWhite((byte)b));
            Assert.Equal(delimiters.Contains((byte)b), PdfLexer.IsDelimiter((byte)b));
            Assert.Equal(!white.Contains((byte)b) && !delimiters.Contains((byte)b), PdfLexer.IsRegular((byte)b));
        }
    }

    private static string Unescape(string s)
    {
        byte[] data = Latin1(s);
        int n = PdfLexer.UnescapeLiteral(data);
        return Encoding.Latin1.GetString(data, 0, n);
    }

    [Theory]
    [InlineData(@"plain", "plain")]
    [InlineData(@"a\nb\rc\td\be\ff", "a\nb\rc\td\be\ff")]
    [InlineData(@"\(\)\\", @"()\")]
    [InlineData(@"\q", "q")]
    [InlineData(@"\101\60\7", "A0\a")]
    [InlineData(@"\0612", "12")]
    [InlineData(@"\1234", "S4")]
    [InlineData(@"\8", "8")]
    [InlineData(@"\777", "\u00ff")]
    [InlineData(@"\18", "\u00018")]
    [InlineData(@"end\", @"end\")]
    public void Literal_escapes_are_undone(string input, string expected)
    {
        Assert.Equal(expected, Unescape(input));
    }

    [Theory]
    [InlineData("a\rb", "a\nb")]
    [InlineData("a\r\nb", "a\nb")]
    [InlineData("a\nb", "a\nb")]
    [InlineData("a\r", "a\n")]
    [InlineData("a\r\r\nb", "a\n\nb")]
    [InlineData("a\\\rb", "ab")]
    [InlineData("a\\\r\nb", "ab")]
    [InlineData("a\\\nb", "ab")]
    [InlineData("a\\\r", "a")]
    [InlineData("a\\\r\r", "a\n")]
    public void Line_ends_in_literals_become_line_feeds(string input, string expected)
    {
        Assert.Equal(expected, Unescape(input));
    }

    private static byte[] Hex(string s)
    {
        byte[] data = Latin1(s);
        return data[..PdfLexer.DecodeHex(data)];
    }

    [Theory]
    [InlineData("", "")]
    [InlineData("41", "41")]
    [InlineData("4a 4B\n0f", "4A4B0F")]
    [InlineData("abcdef", "ABCDEF")]
    [InlineData("ABCDEF", "ABCDEF")]
    [InlineData("09", "09")]
    [InlineData("4", "40")]
    [InlineData("414", "4140")]
    [InlineData("4g1", "41")]
    [InlineData("G@/:`", "")]
    public void Hex_strings_are_decoded(string input, string expected)
    {
        Assert.Equal(expected, Convert.ToHexString(Hex(input)));
        Assert.Equal(expected, Convert.ToHexString(PdfLexer.HexBytes(Latin1(input))));
    }

    [Theory]
    [InlineData("Plain", "Plain")]
    [InlineData("A#20B", "A B")]
    [InlineData("#41#42", "AB")]
    [InlineData("#4a#4B", "JK")]
    [InlineData("a#2", "a#2")]
    [InlineData("a#", "a#")]
    [InlineData("#zz1", "#zz1")]
    [InlineData("#4z", "#4z")]
    [InlineData("x#41", "xA")]
    [InlineData("\u00e9#41", "\u00e9A")]
    public void Name_escapes_are_undone(string input, string expected)
    {
        Assert.Equal(expected, PdfLexer.NameString(Latin1(input)));
    }
}
