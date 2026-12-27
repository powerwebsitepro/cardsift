using System.Globalization;
using System.IO.Compression;
using System.Text;

namespace Cardsift.Scanning.Tests;

/// <summary>Writes small PDF files for tests: numbered objects, streams (Flate-compressed or not), an xref and a trailer.</summary>
internal sealed class PdfBuilder
{
    private readonly List<byte[]?> _objects = [null];

    /// <summary>Bytes written after the trailer, such as an incremental update.</summary>
    public List<byte[]> Updates { get; } = [];

    public static byte[] Latin1(string s) => Encoding.Latin1.GetBytes(s);

    public static byte[] Flate(byte[] data)
    {
        using var memory = new MemoryStream();
        using (var z = new ZLibStream(memory, CompressionLevel.Optimal, leaveOpen: true))
        {
            z.Write(data);
        }

        return memory.ToArray();
    }

    /// <summary>
    /// Flate data whose zlib header is valid but asks for a preset dictionary (FDICT), which PDF has no way to give.
    /// .NET's <see cref="ZLibStream"/> throws an <see cref="IOException"/> of its own for it.
    /// </summary>
    public static byte[] FlateWithDictionary(byte[] data)
    {
        byte[] flate = Flate(data);
        flate[0] = 0x78;
        flate[1] = 0x20;
        return flate;
    }

    /// <summary>
    /// LZW as PDF uses it. <paramref name="early"/> is <c>/EarlyChange</c>. A full table is cleared, or with
    /// <paramref name="clearWhenFull"/> false used as it is for the rest of the data.
    /// </summary>
    public static byte[] Lzw(byte[] data, int early = 1, bool clearWhenFull = true)
    {
        var output = new List<byte>();
        var table = new Dictionary<(int Prefix, byte Next), int>();
        long bits = 0;
        int bitCount = 0;
        int known = 257; // the last code the decoder has when it reads the next one: one behind the encoder's table
        void Write(int code)
        {
            int next = Math.Min(Math.Max(known, 257) + 1, 4096) + early;
            int width = next >= 2048 ? 12 : next >= 1024 ? 11 : next >= 512 ? 10 : 9;
            bits = (bits << width) | (uint)code;
            for (bitCount += width; bitCount >= 8; bitCount -= 8)
            {
                output.Add((byte)(bits >> (bitCount - 8)));
            }

            bits &= (1L << bitCount) - 1;
            known++;
        }

        void Clear()
        {
            Write(256);
            table.Clear();
            known = 256; // the first code after this adds nothing to the decoder's table
        }

        Clear();
        int current = -1;
        foreach (byte b in data)
        {
            if (current < 0)
            {
                current = b;
            }
            else if (table.TryGetValue((current, b), out int longer))
            {
                current = longer;
            }
            else
            {
                Write(current);
                if (table.Count < 4096 - 258)
                {
                    table[(current, b)] = 258 + table.Count;
                }

                if (clearWhenFull && table.Count == 4094 - 258)
                {
                    Clear();
                }

                current = b;
            }
        }

        if (current >= 0)
        {
            Write(current);
        }

        Write(257);
        if (bitCount > 0)
        {
            output.Add((byte)(bits << (8 - bitCount)));
        }

        return [.. output];
    }

    /// <summary>ASCII85 with a line break every 75 characters and the end marker.</summary>
    public static byte[] Ascii85(byte[] data)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < data.Length; i += 4)
        {
            int n = Math.Min(4, data.Length - i);
            uint value = 0;
            for (int k = 0; k < 4; k++)
            {
                value = (value << 8) | (k < n ? data[i + k] : (byte)0);
            }

            if (value == 0 && n == 4)
            {
                sb.Append('z');
            }
            else
            {
                char[] group = new char[5];
                for (int k = 4; k >= 0; k--)
                {
                    group[k] = (char)('!' + (value % 85));
                    value /= 85;
                }

                sb.Append(group, 0, n + 1);
            }

            if (i % 60 == 56)
            {
                sb.Append('\n');
            }
        }

        return Latin1(sb.Append("~>").ToString());
    }

    /// <summary>Reserves an object number, to fill in later with <see cref="Set"/>.</summary>
    public int Reserve()
    {
        _objects.Add(null);
        return _objects.Count - 1;
    }

    public int Add(string body)
    {
        int n = Reserve();
        Set(n, body);
        return n;
    }

    public void Set(int number, string body) => _objects[number] = Latin1(body);

    /// <summary>
    /// Adds a stream. <paramref name="dict"/> is the inside of its dictionary, without <c>/Length</c> or
    /// <c>/Filter</c>; <paramref name="filter"/> is written as given (<c>/FlateDecode</c> compresses the data).
    /// </summary>
    public int AddStream(string dict, byte[] data, string? filter = "/FlateDecode", int number = 0)
    {
        if (number == 0)
        {
            number = Reserve();
        }

        _objects[number] = Stream(dict, data, filter);
        return number;
    }

    public static byte[] Stream(string dict, byte[] data, string? filter = "/FlateDecode")
    {
        byte[] body = filter == "/FlateDecode" ? Flate(data) : data;
        string f = filter is null ? "" : $"/Filter {filter} ";
        return [.. Latin1($"<<{dict} {f}/Length {body.Length.ToString(CultureInfo.InvariantCulture)}>>\nstream\n"), .. body, .. Latin1("\nendstream")];
    }

    public void SetRaw(int number, byte[] body) => _objects[number] = body;

    /// <summary>A catalog and page tree for pages with the given content streams and resources.</summary>
    public int Pages(string resources, params int[] contents)
    {
        int pagesNumber = Reserve();
        var kids = new List<int>();
        foreach (int c in contents)
        {
            kids.Add(Add($"<</Type /Page /Parent {pagesNumber} 0 R /MediaBox [0 0 612 792] /Contents {c} 0 R>>"));
        }

        Set(pagesNumber, $"<</Type /Pages /Resources {resources} /Count {kids.Count} /Kids [{string.Join(" ", kids.Select(k => $"{k} 0 R"))}]>>");
        return Add($"<</Type /Catalog /Pages {pagesNumber} 0 R>>");
    }

    public byte[] Build(int root, string trailerExtra = "")
    {
        using var output = new MemoryStream();
        void Write(byte[] b) => output.Write(b);
        Write(Latin1("%PDF-1.7\n%âãÏÓ\n"));
        var offsets = new long[_objects.Count];
        for (int i = 1; i < _objects.Count; i++)
        {
            if (_objects[i] is not { } body)
            {
                continue;
            }

            offsets[i] = output.Position;
            Write(Latin1($"{i} 0 obj\n"));
            Write(body);
            Write(Latin1("\nendobj\n"));
        }

        long xref = output.Position;
        var sb = new StringBuilder($"xref\n0 {_objects.Count}\n0000000000 65535 f \n");
        for (int i = 1; i < _objects.Count; i++)
        {
            sb.Append(CultureInfo.InvariantCulture, $"{offsets[i]:D10} 00000 n \n");
        }

        sb.Append(CultureInfo.InvariantCulture, $"trailer\n<</Size {_objects.Count} /Root {root} 0 R {trailerExtra}>>\nstartxref\n{xref}\n%%EOF\n");
        Write(Latin1(sb.ToString()));
        foreach (byte[] update in Updates)
        {
            Write(update);
        }

        return output.ToArray();
    }

    /// <summary>A simple WinAnsi Helvetica font resource named /F1.</summary>
    public int Helvetica() => Add("<</Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding>>");

    /// <summary>
    /// A composite font like the ones Chrome writes: Identity-H codes that are glyph numbers (here the character minus
    /// 29, as in Chrome's Times subset), a /ToUnicode map back to the characters, and widths for each glyph.
    /// </summary>
    public int ChromeStyleFont(string characters) => ChromeStyleFont(characters, map => AddStream("", map));

    /// <summary>As <see cref="ChromeStyleFont(string)"/>, with <paramref name="addMap"/> adding the map's stream.</summary>
    public int ChromeStyleFont(string characters, Func<byte[], int> addMap)
    {
        var map = new StringBuilder("/CIDInit /ProcSet findresource begin\n12 dict begin\nbegincmap\n1 begincodespacerange\n<0000> <FFFF>\nendcodespacerange\n");
        map.Append(CultureInfo.InvariantCulture, $"{characters.Length} beginbfchar\n");
        foreach (char c in characters)
        {
            map.Append(CultureInfo.InvariantCulture, $"<{c - 29:X4}> <{(int)c:X4}>\n");
        }

        map.Append("endbfchar\nendcmap\nCMapName currentdict /CMap defineresource pop\nend\nend\n");
        int toUnicode = addMap(Latin1(map.ToString()));
        string widths = string.Join(" ", characters.Select(c => $"{c - 29} [{(c == ' ' ? 250 : 500)}]"));
        int cid = Add($"<</Type /Font /Subtype /CIDFontType2 /BaseFont /AAAAAA+TimesNewRomanPSMT /CIDSystemInfo <</Registry (Adobe) /Ordering (Identity) /Supplement 0>> /DW 0 /W [{widths}]>>");
        return Add($"<</Type /Font /Subtype /Type0 /BaseFont /AAAAAA+TimesNewRomanPSMT /Encoding /Identity-H /DescendantFonts [{cid} 0 R] /ToUnicode {toUnicode} 0 R>>");
    }

    /// <summary>
    /// Content that draws <paramref name="text"/> the way Chrome does: glyph numbers in hex, and each run of the same
    /// character drawn on its own with <c>Td</c> to where the previous glyph ended (500 units at 16 pt = 8 pt).
    /// </summary>
    public static byte[] ChromeStyleContent(string text)
    {
        var sb = new StringBuilder("BT\n/F4 16 Tf\n1 0 0 -1 8 22 Tm\n");
        double pending = 0;
        foreach (char c in text)
        {
            if (pending > 0)
            {
                sb.Append(CultureInfo.InvariantCulture, $"{pending} 0 Td ");
            }

            sb.Append(CultureInfo.InvariantCulture, $"<{c - 29:X4}> Tj\n");
            pending = c == ' ' ? 4 : 8;
        }

        sb.Append("ET\n");
        return Latin1(sb.ToString());
    }
}
