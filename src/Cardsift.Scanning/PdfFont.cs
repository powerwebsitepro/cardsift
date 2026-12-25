using System.Text;

namespace Cardsift.Scanning;

/// <summary>
/// What cardsift needs of a PDF font to rebuild text: how the bytes of a string split into character codes, the text
/// each code stands for, and each glyph's width, to tell where spaces and line breaks were (ISO 32000-1, section 9).
/// </summary>
/// <remarks>
/// <para>The text comes from the font's <c>/ToUnicode</c> map when it has one (Chrome, Word and most programs write
/// one). Otherwise a simple font's <c>/Encoding</c> is used: WinAnsi, MacRoman or Standard, with <c>/Differences</c>.
/// A composite font without a map gives no text, because its codes are glyph numbers inside the embedded font
/// program, which cardsift doesn't read.</para>
/// <para>Font programs, glyph shapes and CMaps hold no card data, so they're read into ordinary memory.</para>
/// </remarks>
internal sealed class PdfFont
{
    private static readonly string[] AsciiGlyphNames =
    [
        "space", "exclam", "quotedbl", "numbersign", "dollar", "percent", "ampersand", "quotesingle", "parenleft",
        "parenright", "asterisk", "plus", "comma", "hyphen", "period", "slash", "zero", "one", "two", "three", "four",
        "five", "six", "seven", "eight", "nine", "colon", "semicolon", "less", "equal", "greater", "question", "at",
    ];

    private static readonly Dictionary<string, string> GlyphNames = BuildGlyphNames();

    // cp1252 0x80-0x9F, as WinAnsiEncoding has them (Appendix D); unused codes are null.
    private static readonly string?[] WinAnsiHigh =
    [
        "€", null, "‚", "ƒ", "„", "…", "†", "‡", "ˆ", "‰", "Š", "‹", "Œ", null, "Ž", null,
        null, "‘", "’", "“", "”", "•", "–", "—", "˜", "™", "š", "›", "œ", null, "ž", "Ÿ",
    ];

    // How much of a /Differences array is read: twice what it takes to give each of the 256 codes its own number and
    // name. Thousands of fonts can share one array.
    private const int MaxDifferences = 1024;

    // The longest glyph name that's read: uniXXXX... for the most text one code stands for.
    private const int MaxGlyphName = 3 + (4 * PdfCMap.MaxText);

    // How much of a font's name is looked at: the longest a PDF name may be (Annex C).
    private const int MaxFontName = 127;

    private readonly Dictionary<uint, double> _widths = []; // a simple font's

    // Shared with the other fonts that use the same maps and widths.
    private PdfCidWidths? _cidWidths;
    private PdfCodespace _codespace = new();
    private PdfCMap? _toUnicode;
    private string?[]? _simple;
    private double _defaultWidth = 500;

    private PdfFont()
    {
    }

    /// <summary>For text shown before any font is chosen, or with a font that can't be found: ASCII, 500 units wide.</summary>
    public static PdfFont Fallback { get; } = new() { _simple = BaseEncoding(null) };

    /// <summary>A composite (Type0) font, whose codes are usually 2 bytes.</summary>
    public bool Composite { get; private init; }

    /// <summary>Glyph space units per text space unit: 1/1000, except for Type3 fonts, which set their own.</summary>
    public double Scale { get; private set; } = 0.001;

    /// <summary>Reads the code starting at <paramref name="i"/> and returns how many bytes it has.</summary>
    public int NextCode(ReadOnlySpan<byte> s, int i, out uint code)
    {
        if (_codespace.IsEmpty)
        {
            int n = Composite && i + 1 < s.Length ? 2 : 1;
            code = n == 2 ? (uint)((s[i] << 8) | s[i + 1]) : s[i];
            return n;
        }

        code = 0;
        for (int n = 1; n <= PdfCodespace.MaxBytes && i + n <= s.Length; n++)
        {
            code = (code << 8) | s[i + n - 1];
            if (_codespace.Contains(n, code))
            {
                return n;
            }
        }

        // No range matches: take the shortest code length, as section 9.7.6.3 suggests.
        int shortest = Math.Min(_codespace.Shortest, s.Length - i);
        code = 0;
        for (int k = 0; k < shortest; k++)
        {
            code = (code << 8) | s[i + k];
        }

        return shortest;
    }

    /// <summary>The text for <paramref name="code"/>; <see langword="null"/> when the font doesn't say.</summary>
    public string? Text(uint code)
    {
        if (_toUnicode is not null && _toUnicode.TryGetText(code, out string? s))
        {
            return s;
        }

        return _simple is { } table && code < 256 ? table[code] : null;
    }

    /// <summary>The glyph's width in glyph space units (multiply by <see cref="Scale"/> for text space).</summary>
    public double Width(uint code)
    {
        if (_widths.TryGetValue(code, out double w))
        {
            return w;
        }

        return _cidWidths?.Width(code) ?? _defaultWidth;
    }

    /// <summary>
    /// Reads the font dictionary <paramref name="font"/>, with its CMaps and CID widths from <paramref name="maps"/>.
    /// </summary>
    /// <remarks>
    /// The code space is the one in <c>/Encoding</c>, or if that has none, in <c>/ToUnicode</c>, and only for a composite
    /// font. A simple font's codes are always 1 byte, though Acrobat and InDesign write <c>&lt;0000&gt; &lt;FFFF&gt;</c> in
    /// its <c>/ToUnicode</c> map. The text comes from <c>/ToUnicode</c> alone.
    /// </remarks>
    public static PdfFont Load(PdfDocument doc, PdfDict font, PdfCMaps maps)
    {
        string? subtype = doc.NameOf(font["Subtype"]);
        PdfFont f = new() { Composite = subtype == "Type0" };
        if (f.Composite)
        {
            // Otherwise Identity-H, Identity-V or another predefined CMap: 2-byte codes.
            if (doc.Resolve(font["Encoding"]) is PdfStream encoding && maps.Get(encoding) is { } cmap)
            {
                f._codespace = cmap.Codespace;
            }

            PdfDict? cid = doc.Resolve(font["DescendantFonts"]) is PdfArray { Items.Count: > 0 } d ? doc.Dict(d.Items[0]) : null;
            if (cid is not null)
            {
                f._defaultWidth = doc.NumberOf(cid["DW"]) ?? 1000;
                f._cidWidths = doc.Resolve(cid["W"]) is PdfArray w ? maps.Widths(doc, w) : null;
            }
            else
            {
                f._defaultWidth = 1000;
            }
        }
        else
        {
            f._simple = SimpleEncoding(doc, font);
            f.ReadSimpleWidths(doc, font);
            if (subtype == "Type3" && doc.Resolve(font["FontMatrix"]) is PdfArray { Items.Count: 6 } matrix
                && doc.NumberOf(matrix.Items[0]) is double a && Math.Abs(a) > 1e-9)
            {
                f.Scale = Math.Abs(a);
            }
        }

        if (doc.Resolve(font["ToUnicode"]) is PdfStream toUnicode && maps.Get(toUnicode) is { } map)
        {
            f._toUnicode = map;
            if (f.Composite && f._codespace.IsEmpty)
            {
                f._codespace = map.Codespace;
            }
        }

        return f;
    }

    private static string?[] SimpleEncoding(PdfDocument doc, PdfDict font)
    {
        PdfValue? encoding = doc.Resolve(font["Encoding"]);
        if (encoding is PdfName name)
        {
            return BaseEncoding(name.Value);
        }

        if (encoding is not PdfDict dict)
        {
            return BaseEncoding(null);
        }

        string?[] table = BaseEncoding(doc.NameOf(dict["BaseEncoding"]));
        if (doc.Resolve(dict["Differences"]) is PdfArray differences)
        {
            int code = 0;
            foreach (PdfValue v in differences.Items.Take(MaxDifferences))
            {
                switch (doc.Resolve(v))
                {
                    case PdfNumber n:
                        code = (int)n.Value;
                        break;
                    case PdfName glyph:
                        if (code is >= 0 and < 256)
                        {
                            table[code] = GlyphText(glyph.Value);
                        }

                        code++;
                        break;
                }
            }
        }

        return table;
    }

    /// <summary>
    /// A simple font's code table. The printable ASCII range is the same in all three encodings, except for the two
    /// quotes in StandardEncoding, which don't matter to card numbers.
    /// </summary>
    private static string?[] BaseEncoding(string? name)
    {
        var table = new string?[256];
        for (int c = 0x20; c < 0x7F; c++)
        {
            table[c] = ((char)c).ToString();
        }

        if (name == "WinAnsiEncoding")
        {
            for (int c = 0x80; c < 0xA0; c++)
            {
                table[c] = WinAnsiHigh[c - 0x80];
            }

            for (int c = 0xA1; c < 0x100; c++)
            {
                table[c] = ((char)c).ToString();
            }

            table[0xA0] = " "; // non-breaking space
        }
        else if (name == "MacRomanEncoding")
        {
            table[0xCA] = " "; // non-breaking space; the rest of the upper half doesn't matter to card numbers
        }

        return table;
    }

    /// <summary>The text for a glyph name (section 9.10.2, Adobe Glyph List): ASCII names, <c>uniXXXX</c> and <c>uXXXX</c>.</summary>
    private static string? GlyphText(string name)
    {
        if (name.Length > MaxGlyphName)
        {
            return null;
        }

        int dot = name.IndexOf('.', StringComparison.Ordinal);
        if (dot > 0)
        {
            name = name[..dot]; // zero.oldstyle, one.tf
        }

        if (GlyphNames.TryGetValue(name, out string? text))
        {
            return text;
        }

        if (name.Length >= 7 && name.StartsWith("uni", StringComparison.Ordinal) && (name.Length - 3) % 4 == 0)
        {
            var sb = new StringBuilder();
            for (int i = 3; i < name.Length; i += 4)
            {
                if (!ushort.TryParse(name.AsSpan(i, 4), System.Globalization.NumberStyles.AllowHexSpecifier, null, out ushort u))
                {
                    return null;
                }

                sb.Append((char)u);
            }

            return sb.ToString();
        }

        if (name.Length is >= 5 and <= 7 && name[0] == 'u'
            && int.TryParse(name.AsSpan(1), System.Globalization.NumberStyles.AllowHexSpecifier, null, out int cp)
            && cp is >= 0 and <= 0x10FFFF && cp is < 0xD800 or > 0xDFFF)
        {
            return char.ConvertFromUtf32(cp);
        }

        return null;
    }

    private static Dictionary<string, string> BuildGlyphNames()
    {
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        for (int i = 0; i < AsciiGlyphNames.Length; i++)
        {
            names[AsciiGlyphNames[i]] = ((char)(0x20 + i)).ToString();
        }

        for (char c = 'A'; c <= 'Z'; c++)
        {
            names[c.ToString()] = c.ToString();
            names[char.ToLowerInvariant(c).ToString()] = char.ToLowerInvariant(c).ToString();
        }

        string[] more =
        [
            "bracketleft", "[", "backslash", "\\", "bracketright", "]", "asciicircum", "^", "underscore", "_",
            "grave", "`", "braceleft", "{", "bar", "|", "braceright", "}", "asciitilde", "~", "minus", "-",
            "nbspace", " ", "nonbreakingspace", " ", "endash", "–", "emdash", "—", "quoteright", "’",
            "quoteleft", "‘", "hyphensoft", "-", "sfthyphen", "-",
        ];
        for (int i = 0; i < more.Length; i += 2)
        {
            names[more[i]] = more[i + 1];
        }

        return names;
    }

    private void ReadSimpleWidths(PdfDocument doc, PdfDict font)
    {
        PdfDict? descriptor = doc.Dict(font["FontDescriptor"]);
        string baseFont = doc.NameOf(font["BaseFont"]) ?? "";
        baseFont = baseFont[..Math.Min(baseFont.Length, MaxFontName)];

        // The 14 standard fonts may have no widths. Close enough for spacing: Courier is 600 units throughout, and
        // Times digits 500; Helvetica digits are 556.
        _defaultWidth = doc.NumberOf(descriptor?["MissingWidth"]) is double { } missing and > 0 ? missing
            : baseFont.Contains("Courier", StringComparison.OrdinalIgnoreCase) ? 600
            : baseFont.Contains("Times", StringComparison.OrdinalIgnoreCase) ? 500
            : 556;

        if (doc.Resolve(font["Widths"]) is PdfArray widths && doc.NumberOf(font["FirstChar"]) is double first && first is >= 0 and < 256)
        {
            for (int i = 0; i < widths.Items.Count && first + i < 256; i++)
            {
                if (doc.NumberOf(widths.Items[i]) is double w)
                {
                    _widths[(uint)(first + i)] = w;
                }
            }
        }
    }
}
