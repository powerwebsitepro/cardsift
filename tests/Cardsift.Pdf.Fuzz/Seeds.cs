using System.Globalization;
using System.Text;
using Cardsift.Pdf.Tests;
using static Cardsift.Pdf.Tests.PdfBuilder;

namespace Cardsift.Pdf.Fuzz;

/// <summary>
/// The PDFs fuzzing starts from, one for each part of the parser. They're built here rather than kept as files, and
/// hold published test card numbers only.
/// </summary>
internal static class Seeds
{
    private const string Card = "4111 1111 1111 1111";

    public static IReadOnlyList<(string Name, byte[] Data)> All { get; } =
    [
        ("plain", Page(null, Text)),
        ("flate", Page("/FlateDecode", Text)),
        ("lzw", Page("/LZWDecode", Lzw(Text))),
        ("ascii85", Page("/ASCII85Decode", Ascii85(Text))),
        ("ascii85-flate", Page("[/ASCII85Decode /FlateDecode]", Ascii85(Flate(Text)))),
        ("ascii85-lzw", Page("[/ASCII85Decode /LZWDecode]", Ascii85(Lzw(Text)))),
        ("composite-font", CompositeFont()),
        ("font-ranges", FontRanges()),
        ("simple-font", SimpleFont()),
        ("forms", Forms()),
        ("object-stream", ObjectStream()),
        ("rc4-40", Encrypted(PdfEncryption.Rc4(2, 40))),
        ("rc4-128", Encrypted(PdfEncryption.Rc4(3, 128))),
        ("aes-128", Encrypted(PdfEncryption.Aes128())),
        ("aes-256", Encrypted(PdfEncryption.Aes256())),
    ];

    private static byte[] Text => Latin1(
        $"q 1 0 0 1 0 0 cm BT /F1 12 Tf 14 TL 1 Tc 2 Tw 90 Tz 1 Ts 72 700 Td ({Card}) Tj T* [(3782 ) -250 (822463) 20 <3130303035>] TJ "
        + "(a\\(b\\)\\101) ' 1 2 (c) \" 1 0 0 1 72 600 Tm 0 -14 TD (end) Tj ET Q BI /W 1 /H 1 ID x EI ");

    private static byte[] Page(string? filter, byte[] content)
    {
        var pdf = new PdfBuilder();
        int font = pdf.Helvetica();
        int stream = pdf.AddStream("", content, filter);
        return pdf.Build(pdf.Pages($"<</Font <</F1 {font} 0 R>>>>", stream));
    }

    private static byte[] CompositeFont()
    {
        var pdf = new PdfBuilder();
        int font = pdf.ChromeStyleFont(" 0123456789", map => pdf.AddStream("", map, null));
        int stream = pdf.AddStream("", ChromeStyleContent(Card), null);
        return pdf.Build(pdf.Pages($"<</Font <</F4 {font} 0 R>>>>", stream));
    }

    /// <summary>A composite font whose map and widths are ranges, with codes of one and two bytes.</summary>
    private static byte[] FontRanges()
    {
        var pdf = new PdfBuilder();
        int map = pdf.AddStream("", Latin1("begincmap 2 begincodespacerange <00> <7F> <8000> <FFFF> endcodespacerange "
            + "2 beginbfrange <30> <39> <0030> <8000> <8002> [<0034> <0031> <D83DDE00>] endbfrange endcmap"), null);
        int cid = pdf.Add("<</Type /Font /Subtype /CIDFontType2 /DW 1000 /W [48 57 500 32768 [250 500 750]]>>");
        int font = pdf.Add($"<</Type /Font /Subtype /Type0 /Encoding {map} 0 R /DescendantFonts [{cid} 0 R] /ToUnicode {map} 0 R>>");
        int stream = pdf.AddStream("", Latin1("BT /F1 12 Tf <8000313131 8001 8002> Tj ET"), null);
        return pdf.Build(pdf.Pages($"<</Font <</F1 {font} 0 R>>>>", stream));
    }

    private static byte[] SimpleFont()
    {
        var pdf = new PdfBuilder();
        int type1 = pdf.Add("<</Type /Font /Subtype /Type1 /BaseFont /ABCDEF+Times /FirstChar 65 /Widths [500 500 250] "
            + "/FontDescriptor <</MissingWidth 300>> /Encoding <</BaseEncoding /MacRomanEncoding /Differences [65 /four /one.tf /uni0020 /u1F600]>>>>");
        int type3 = pdf.Add("<</Type /Font /Subtype /Type3 /FontMatrix [0.01 0 0 0.01 0 0] /FirstChar 48 /Widths [50 50] /Encoding /WinAnsiEncoding>>");
        int stream = pdf.AddStream("", Latin1("BT /F1 12 Tf (ABBBCABBBD) Tj /F2 12 Tf (0101) Tj ET"), null);
        return pdf.Build(pdf.Pages($"<</Font <</F1 {type1} 0 R /F2 {type3} 0 R>>>>", stream));
    }

    /// <summary>A form that draws another, and itself.</summary>
    private static byte[] Forms()
    {
        var pdf = new PdfBuilder();
        int font = pdf.Helvetica();
        int inner = pdf.AddStream("/Type /XObject /Subtype /Form", Latin1($"BT /F1 12 Tf ({Card}) Tj ET"), null);
        int outer = pdf.Reserve();
        pdf.AddStream($"/Type /XObject /Subtype /Form /Matrix [1 0 0 1 10 10] /Resources <</Font <</F1 {font} 0 R>> /XObject <</A {inner} 0 R /B {outer} 0 R>>>>",
            Latin1("/A Do /B Do"), null, outer);
        int stream = pdf.AddStream("", Latin1("q /A Do Q /B Do"), null);
        return pdf.Build(pdf.Pages($"<</Font <</F1 {font} 0 R>> /XObject <</A {inner} 0 R /B {outer} 0 R>>>>", stream));
    }

    /// <summary>The page tree and font in an object stream, as newer programs write them, then an update of the content.</summary>
    private static byte[] ObjectStream()
    {
        var pdf = new PdfBuilder();
        int stream = pdf.AddStream("", Latin1("BT /F1 12 Tf (old) Tj ET"), null);
        string[] objects =
        [
            "<</Type /Catalog /Pages 11 0 R>>",
            "<</Type /Pages /Count 1 /Kids [12 0 R]>>",
            $"<</Type /Page /Parent 11 0 R /Contents [{stream} 0 R] /Resources <</Font <</F1 13 0 R>>>>>>",
            "<</Type /Font /Subtype /Type1 /BaseFont /Courier>>",
        ];
        var header = new StringBuilder();
        var body = new StringBuilder();
        for (int i = 0; i < objects.Length; i++)
        {
            header.Append(CultureInfo.InvariantCulture, $"{10 + i} {body.Length} ");
            body.Append(objects[i]).Append(' ');
        }

        pdf.AddStream($"/Type /ObjStm /N {objects.Length} /First {header.Length}", Latin1(header.ToString() + body), null);
        pdf.Updates.Add([.. Latin1($"{stream} 0 obj\n"), .. Stream("", Latin1($"BT /F1 12 Tf ({Card}) Tj ET"), null), .. Latin1("\nendobj\n")]);
        return pdf.Build(10);
    }

    private static byte[] Encrypted(PdfEncryption encryption)
    {
        var pdf = new PdfBuilder();
        int font = pdf.Helvetica();
        int stream = pdf.Reserve();
        pdf.SetRaw(stream, encryption.Stream(stream, "", Latin1($"BT /F1 12 Tf ({Card}) Tj ET"), null));
        int info = pdf.Reserve();
        pdf.Set(info, $"<</Title {encryption.String(info, "title")}>>");
        int encrypt = pdf.Add($"<<{encryption.Dict}>>");
        int root = pdf.Pages($"<</Font <</F1 {font} 0 R>>>>", stream);
        return pdf.Build(root, PdfEncryption.Trailer(encrypt));
    }
}
