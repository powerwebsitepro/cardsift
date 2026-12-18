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
    /// <summary>The largest CMap that's read.</summary>
    public const int MaxCMap = 4 << 20;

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

    private readonly List<(int Bytes, uint Low, uint High)> _codespace = [];
    private readonly Dictionary<uint, string> _toUnicode = [];
    private readonly List<(uint Low, uint High, string? Start, string[]? List)> _toUnicodeRanges = [];
    private readonly Dictionary<uint, double> _widths = [];
    private readonly List<(uint Low, uint High, double Width)> _widthRanges = [];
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
        if (_codespace.Count == 0)
        {
            int n = Composite && i + 1 < s.Length ? 2 : 1;
            code = n == 2 ? (uint)((s[i] << 8) | s[i + 1]) : s[i];
            return n;
        }

        code = 0;
        for (int n = 1; n <= 4 && i + n <= s.Length; n++)
        {
            code = (code << 8) | s[i + n - 1];
            foreach (var r in _codespace)
            {
                if (r.Bytes == n && code >= r.Low && code <= r.High)
                {
                    return n;
                }
            }
        }

        // No range matches: take the shortest code length, as section 9.7.6.3 suggests.
        int shortest = Math.Min(_codespace.Min(r => r.Bytes), s.Length - i);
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
        if (_toUnicode.TryGetValue(code, out string? s))
        {
            return s;
        }

        foreach (var r in _toUnicodeRanges)
        {
            if (code < r.Low || code > r.High)
            {
                continue;
            }

            uint delta = code - r.Low;
            if (r.List is { } list)
            {
                return delta < list.Length ? list[delta] : null;
            }

            string start = r.Start!;
            return start.Length == 0 ? null : string.Concat(start.AsSpan(0, start.Length - 1), ((char)(start[^1] + delta)).ToString());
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

        foreach (var r in _widthRanges)
        {
            if (code >= r.Low && code <= r.High)
            {
                return r.Width;
            }
        }

        return _defaultWidth;
    }

    /// <summary>
    /// Reads the font dictionary <paramref name="font"/>. <paramref name="decode"/> decodes a stream (a CMap) into
    /// ordinary memory, or returns <see langword="null"/>.
    /// </summary>
    public static PdfFont Load(PdfDocument doc, PdfDict font, Func<PdfStream, byte[]?> decode)
    {
        string? subtype = doc.NameOf(font["Subtype"]);
        PdfFont f = new() { Composite = subtype == "Type0" };
        if (f.Composite)
        {
            switch (doc.Resolve(font["Encoding"]))
            {
                case PdfStream cmap when decode(cmap) is { } data:
                    f.ReadCMap(data, codespaceOnly: true);
                    Array.Clear(data);
                    break;
                default:
                    break; // Identity-H, Identity-V and the predefined CMaps: 2-byte codes
            }

            PdfDict? cid = doc.Resolve(font["DescendantFonts"]) is PdfArray { Items.Count: > 0 } d ? doc.Dict(d.Items[0]) : null;
            if (cid is not null)
            {
                f._defaultWidth = doc.NumberOf(cid["DW"]) ?? 1000;
                f.ReadCidWidths(doc, doc.Resolve(cid["W"]) as PdfArray);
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

        if (doc.Resolve(font["ToUnicode"]) is PdfStream toUnicode && decode(toUnicode) is { } map)
        {
            f.ReadCMap(map, codespaceOnly: false);
            Array.Clear(map); // a damaged file could point it at other data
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
            foreach (PdfValue v in differences.Items)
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

    /// <summary>Reads a CID font's <c>/W</c> array (section 9.7.4.3): <c>c [w1 w2 ...]</c> and <c>cfirst clast w</c>.</summary>
    private void ReadCidWidths(PdfDocument doc, PdfArray? w)
    {
        if (w is null)
        {
            return;
        }

        List<PdfValue> items = w.Items;
        for (int i = 0; i + 1 < items.Count;)
        {
            double first = doc.NumberOf(items[i]) ?? -1;
            if (first < 0)
            {
                i++;
                continue;
            }

            if (doc.Resolve(items[i + 1]) is PdfArray list)
            {
                for (int k = 0; k < list.Items.Count && _widths.Count < 1_000_000; k++)
                {
                    if (doc.NumberOf(list.Items[k]) is double width)
                    {
                        _widths[(uint)first + (uint)k] = width;
                    }
                }

                i += 2;
            }
            else if (i + 2 < items.Count && doc.NumberOf(items[i + 1]) is double last && doc.NumberOf(items[i + 2]) is double width && last >= first)
            {
                _widthRanges.Add(((uint)first, (uint)Math.Min(last, uint.MaxValue), width));
                i += 3;
            }
            else
            {
                i++;
            }
        }
    }

    /// <summary>
    /// Reads a CMap (section 9.10.3 and Adobe technical note 5411): its code space, and unless
    /// <paramref name="codespaceOnly"/>, its <c>bfchar</c> and <c>bfrange</c> mappings to Unicode.
    /// </summary>
    /// <remarks>
    /// The code space is taken only for a composite font that doesn't have one yet. A simple font's codes are always
    /// 1 byte, though Acrobat and InDesign write <c>&lt;0000&gt; &lt;FFFF&gt;</c> in its <c>/ToUnicode</c> map.
    /// </remarks>
    private void ReadCMap(byte[] data, bool codespaceOnly)
    {
        var lex = new PdfLexer(data);
        var operands = new List<object?>();
        bool haveCodespace = !Composite || _codespace.Count > 0;
        while (lex.Next() != PdfTokenKind.End)
        {
            switch (lex.Kind)
            {
                case PdfTokenKind.HexString:
                    operands.Add(PdfLexer.HexBytes(lex.Token));
                    break;
                case PdfTokenKind.ArrayStart:
                {
                    var list = new List<string>();
                    while (lex.Next() is not (PdfTokenKind.End or PdfTokenKind.ArrayEnd))
                    {
                        list.Add(lex.Kind == PdfTokenKind.HexString ? Utf16(PdfLexer.HexBytes(lex.Token)) : "");
                    }

                    operands.Add(list.ToArray());
                    break;
                }

                case PdfTokenKind.Keyword:
                    if (lex.Token.SequenceEqual("endcodespacerange"u8) && !haveCodespace)
                    {
                        for (int i = 0; i + 1 < operands.Count; i += 2)
                        {
                            if (operands[i] is byte[] { Length: >= 1 and <= 4 } low && operands[i + 1] is byte[] high && high.Length == low.Length)
                            {
                                _codespace.Add((low.Length, Code(low), Code(high)));
                            }
                        }
                    }
                    else if (!codespaceOnly && lex.Token.SequenceEqual("endbfchar"u8))
                    {
                        for (int i = 0; i + 1 < operands.Count; i += 2)
                        {
                            if (operands[i] is byte[] { Length: >= 1 and <= 4 } src && operands[i + 1] is byte[] dst)
                            {
                                _toUnicode[Code(src)] = Utf16(dst);
                            }
                        }
                    }
                    else if (!codespaceOnly && lex.Token.SequenceEqual("endbfrange"u8))
                    {
                        for (int i = 0; i + 2 < operands.Count; i += 3)
                        {
                            if (operands[i] is byte[] { Length: >= 1 and <= 4 } low && operands[i + 1] is byte[] { Length: >= 1 and <= 4 } high
                                && Code(high) >= Code(low))
                            {
                                switch (operands[i + 2])
                                {
                                    case byte[] dst:
                                        _toUnicodeRanges.Add((Code(low), Code(high), Utf16(dst), null));
                                        break;
                                    case string[] list:
                                        _toUnicodeRanges.Add((Code(low), Code(high), null, list));
                                        break;
                                }
                            }
                        }
                    }

                    operands.Clear();
                    break;
                default:
                    operands.Add(null);
                    break;
            }
        }
    }

    private static uint Code(byte[] bytes)
    {
        uint c = 0;
        foreach (byte b in bytes)
        {
            c = (c << 8) | b;
        }

        return c;
    }

    private static string Utf16(byte[] bytes) => Encoding.BigEndianUnicode.GetString(bytes, 0, bytes.Length & ~1);
}
