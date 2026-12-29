using System.Buffers;
using System.Globalization;

namespace Cardsift.Pdf;

/// <summary>A PDF object (ISO 32000-1, section 7.3). Strings keep no data, only where they are.</summary>
internal abstract class PdfValue
{
}

internal sealed class PdfNumber(double value) : PdfValue
{
    public double Value { get; } = value;
}

internal sealed class PdfName(string value) : PdfValue
{
    public string Value { get; } = value;
}

/// <summary>
/// A string in the file structure. Its text isn't kept, only where it is in the data it was read from (the file, or a
/// decoded object stream): it could be card data. An encrypted file's strings are decrypted where they are.
/// </summary>
internal sealed class PdfString(int start, int length, bool hex) : PdfValue
{
    /// <summary>Where the string's token starts: after the opening parenthesis or angle bracket.</summary>
    public int Start { get; } = start;

    public int Length { get; } = length;

    public bool Hex { get; } = hex;

    /// <summary>
    /// The string's bytes, read from <paramref name="source"/>, which must be what the string was read from. Only for
    /// strings that can't hold card data, such as an encryption dictionary's.
    /// </summary>
    public byte[] Bytes(ReadOnlySpan<byte> source)
    {
        if (Start + Length > source.Length)
        {
            return [];
        }

        byte[] copy = source.Slice(Start, Length).ToArray();
        return copy[..(Hex ? PdfLexer.DecodeHex(copy) : PdfLexer.UnescapeLiteral(copy))];
    }
}

internal sealed class PdfKeyword(string value) : PdfValue
{
    public static readonly PdfKeyword Null = new("null");

    public string Value { get; } = value;
}

internal sealed class PdfRef(int number) : PdfValue
{
    public int Number { get; } = number;
}

internal sealed class PdfArray : PdfValue
{
    public List<PdfValue> Items { get; } = [];
}

internal sealed class PdfDict : PdfValue
{
    public Dictionary<string, PdfValue> Items { get; } = new(StringComparer.Ordinal);

    public PdfValue? this[string key] => Items.GetValueOrDefault(key);
}

/// <summary>A stream object: its dictionary, and where its (still encoded) data is in the file.</summary>
internal sealed class PdfStream(PdfDict dict, int start, int length, int objectNumber, int generation, int position) : PdfValue
{
    public PdfDict Dict { get; } = dict;

    public int Start { get; } = start;

    public int Length { get; private set; } = length;

    public int ObjectNumber { get; } = objectNumber;

    public int Generation { get; } = generation;

    /// <summary>Where the object starts in the file (its <c>N G obj</c> line).</summary>
    public int Position { get; } = position;

    /// <summary>The data was decrypted in place, and may now be shorter (AES drops its IV and padding).</summary>
    public void Decrypted(int length) => Length = length;
}

internal enum PdfFilter
{
    None,
    Flate,
    Lzw,
    Ascii85,

    /// <summary>Compressed with Flate, then written as ASCII85.</summary>
    Ascii85Flate,

    /// <summary>Compressed with LZW, then written as ASCII85.</summary>
    Ascii85Lzw,

    /// <summary>
    /// Another filter (RunLength, DCT, ...) or chain of filters, which cardsift doesn't decode. Only ASCII85 may come
    /// before a decompressor: it can't expand data much, so what a chain decodes on the way stays in proportion to the
    /// file, even when little comes out at the end.
    /// </summary>
    Other,
}

internal static class PdfParser
{
    /// <summary>How deep arrays and dictionaries may nest: a crafted file must not overflow the stack.</summary>
    public const int MaxDepth = 32;

    /// <summary>Reads the next value; <see langword="null"/> at the end of the input.</summary>
    public static PdfValue? Parse(ref PdfLexer lex) => FromToken(ref lex, lex.Next(), 0);

    private static PdfValue? FromToken(ref PdfLexer lex, PdfTokenKind kind, int depth)
    {
        switch (kind)
        {
            case PdfTokenKind.Integer:
            {
                long n = lex.Integer;
                if (n >= 0 && n <= int.MaxValue)
                {
                    PdfLexer save = lex;
                    if (lex.Next() == PdfTokenKind.Integer && lex.Integer is >= 0 and <= 65535 && lex.Next() == PdfTokenKind.Keyword && lex.Token.SequenceEqual("R"u8))
                    {
                        return new PdfRef((int)n);
                    }

                    lex = save;
                }

                return new PdfNumber(n);
            }

            case PdfTokenKind.Real:
                return new PdfNumber(lex.Number);
            case PdfTokenKind.Name:
                return new PdfName(PdfLexer.NameString(lex.Token));
            case PdfTokenKind.String or PdfTokenKind.HexString:
                return new PdfString(lex.Start, lex.Length, kind == PdfTokenKind.HexString);
            case PdfTokenKind.ArrayStart:
            {
                if (depth >= MaxDepth)
                {
                    throw new InvalidDataException("PDF arrays nested too deep.");
                }

                var array = new PdfArray();
                for (;;) // not while (true), which mutation testing turns into a fall-through it can't compile
                {
                    PdfTokenKind k = lex.Next();
                    if (k is PdfTokenKind.End or PdfTokenKind.ArrayEnd)
                    {
                        return array;
                    }

                    if (k == PdfTokenKind.DictEnd)
                    {
                        continue; // stray
                    }

                    if (EndsObject(ref lex))
                    {
                        return array; // a damaged array that isn't closed
                    }

                    if (FromToken(ref lex, k, depth + 1) is { } v)
                    {
                        array.Items.Add(v);
                    }
                }
            }

            case PdfTokenKind.DictStart:
            {
                if (depth >= MaxDepth)
                {
                    throw new InvalidDataException("PDF dictionaries nested too deep.");
                }

                var dict = new PdfDict();
                for (;;)
                {
                    PdfTokenKind k = lex.Next();
                    if (k is PdfTokenKind.End or PdfTokenKind.DictEnd)
                    {
                        return dict;
                    }

                    if (k != PdfTokenKind.Name)
                    {
                        if (EndsObject(ref lex))
                        {
                            return dict; // a damaged dictionary that isn't closed
                        }

                        continue; // not a key: skip it
                    }

                    string key = PdfLexer.NameString(lex.Token);
                    k = lex.Next();
                    if (k is PdfTokenKind.End or PdfTokenKind.DictEnd)
                    {
                        return dict;
                    }

                    PdfValue? v = FromToken(ref lex, k, depth + 1);
                    if (v is null || v == PdfKeyword.Null)
                    {
                        dict.Items.Remove(key); // a null value means the key isn't there
                    }
                    else
                    {
                        dict.Items[key] = v;
                    }
                }
            }

            case PdfTokenKind.Keyword:
                return lex.Token.SequenceEqual("null"u8) ? PdfKeyword.Null : new PdfKeyword(System.Text.Encoding.Latin1.GetString(lex.Token));
            default:
                return null;
        }
    }

    /// <summary>
    /// True for a keyword that can't be inside an object (<c>endobj</c>, <c>stream</c>, <c>obj</c>, ...); the lexer is
    /// moved back to it, so the object's reader sees it next.
    /// </summary>
    private static bool EndsObject(ref PdfLexer lex)
    {
        if (lex.Kind == PdfTokenKind.Keyword && (lex.Token.SequenceEqual("endobj"u8) || lex.Token.SequenceEqual("stream"u8)
            || lex.Token.SequenceEqual("endstream"u8) || lex.Token.SequenceEqual("obj"u8) || lex.Token.SequenceEqual("trailer"u8)
            || lex.Token.SequenceEqual("xref"u8)))
        {
            lex.Position = lex.Start;
            return true;
        }

        return false;
    }
}

/// <summary>
/// The objects of a PDF file held in memory, found by reading the file from start to end rather than through its
/// cross-reference table, so damaged files and files with several updates can still be read. Where an object is defined
/// more than once, the definition later in the file wins, as it does after an incremental update.
/// </summary>
internal sealed class PdfDocument
{
    private const int MaxPages = 100_000;

    private readonly Dictionary<int, (PdfValue Value, long Position)> _objects = [];
    private readonly List<PdfDict> _trailers = [];

    /// <summary>Every object read from the file itself (not from object streams), in file order, including those an update replaced.</summary>
    public List<PdfFileObject> FileObjects { get; } = [];

    /// <summary>Every stream object in the file, in file order, including those an update replaced.</summary>
    public List<PdfStream> Streams { get; } = [];

    /// <summary>
    /// True when the file is encrypted: its strings and streams can't be read without decrypting them first
    /// (section 7.6).
    /// </summary>
    public bool Encrypted { get; private set; }

    public static PdfDocument Load(ReadOnlySpan<byte> file, CancellationToken cancellation)
    {
        var doc = new PdfDocument();
        int p = 0;
        int found = 0;
        while (p < file.Length)
        {
            int i = file[p..].IndexOf("obj"u8);
            if (i < 0)
            {
                break;
            }

            i += p;
            int after = i + 3;
            p = after;
            if (after < file.Length && PdfLexer.IsRegular(file[after]))
            {
                continue;
            }

            if (!TryReadHeader(file, i, out int number, out int generation, out int start))
            {
                continue;
            }

            if (++found % 4096 == 0)
            {
                cancellation.ThrowIfCancellationRequested();
            }

            var lex = new PdfLexer(file, after);
            PdfValue? value = ParseObject(ref lex); // not "is not { } value", which mutation testing can't compile
            if (value is null)
            {
                continue;
            }

            p = lex.Position;
            if (value is PdfDict dict && lex.Next() == PdfTokenKind.Keyword && lex.Token.SequenceEqual("stream"u8))
            {
                PdfStream stream = doc.ReadStream(file, dict, lex.Position, number, generation, start, out p);
                doc.Streams.Add(stream);
                value = stream;
            }

            doc.FileObjects.Add(new PdfFileObject(number, generation, value));
            doc.Set(number, value, start);
        }

        doc.ReadTrailers(file);
        doc.Encrypted = doc._trailers.Exists(t => t.Items.ContainsKey("Encrypt"))
            || doc.Streams.Exists(s => s.Dict.Items.ContainsKey("Encrypt") && doc.NameOf(s.Dict["Type"]) == "XRef");
        return doc;
    }

    /// <summary>The object after <c>N G obj</c>; <see langword="null"/> if there's none or it's nested too deep.</summary>
    private static PdfValue? ParseObject(ref PdfLexer lex)
    {
        try
        {
            return PdfParser.Parse(ref lex);
        }
        catch (InvalidDataException)
        {
            return null;
        }
    }

    /// <summary>Reads <c>N G</c> backwards from the <c>obj</c> keyword at <paramref name="i"/>.</summary>
    private static bool TryReadHeader(ReadOnlySpan<byte> file, int i, out int number, out int generation, out int start)
    {
        number = 0;
        generation = 0;
        start = 0;
        int j = i - 1;
        if (j < 0 || !PdfLexer.IsWhite(file[j]))
        {
            return false;
        }

        int genEnd = SkipWhiteBack(file, j) + 1;
        j = SkipDigitsBack(file, genEnd - 1, 6, out int digits); // the generation
        if (digits == 0 || j < 0 || !PdfLexer.IsWhite(file[j])
            || !int.TryParse(file[(j + 1)..genEnd], NumberStyles.None, CultureInfo.InvariantCulture, out generation))
        {
            return false;
        }

        int end = SkipWhiteBack(file, j) + 1;
        j = SkipDigitsBack(file, end - 1, 10, out digits); // the object number
        if (digits == 0 || (j >= 0 && PdfLexer.IsRegular(file[j])))
        {
            return false;
        }

        start = j + 1;
        return int.TryParse(file[start..end], NumberStyles.None, CultureInfo.InvariantCulture, out number);
    }

    /// <summary>The last position at or before <paramref name="j"/> that isn't white space; -1 if none.</summary>
    private static int SkipWhiteBack(ReadOnlySpan<byte> file, int j)
    {
        while (j >= 0 && PdfLexer.IsWhite(file[j]))
        {
            j--;
        }

        return j;
    }

    /// <summary>Moves back over up to <paramref name="max"/> digits ending at <paramref name="j"/>.</summary>
    private static int SkipDigitsBack(ReadOnlySpan<byte> file, int j, int max, out int digits)
    {
        digits = 0;
        while (j >= 0 && file[j] is >= (byte)'0' and <= (byte)'9' && digits < max)
        {
            j--;
            digits++;
        }

        return j;
    }

    /// <summary>
    /// Finds where the stream's data starts and ends. <c>/Length</c> is used when it's a number, or an object already
    /// read, and the data really ends there; otherwise the data runs to the next <c>endstream</c>.
    /// </summary>
    private PdfStream ReadStream(ReadOnlySpan<byte> file, PdfDict dict, int afterKeyword, int number, int generation, int position,
        out int next)
    {
        int q = afterKeyword;
        while (q < file.Length && file[q] == ' ')
        {
            q++; // not allowed, but written by some programs
        }

        if (q < file.Length && file[q] == '\r')
        {
            q++;
        }

        if (q < file.Length && file[q] == '\n')
        {
            q++;
        }

        long length = Resolve(dict["Length"]) is PdfNumber n ? (long)n.Value : -1;
        if (length >= 0 && q + length <= file.Length)
        {
            int e = q + (int)length;
            while (e < file.Length && PdfLexer.IsWhite(file[e]))
            {
                e++;
            }

            if (file[e..].StartsWith("endstream"u8))
            {
                next = e + 9;
                return new PdfStream(dict, q, (int)length, number, generation, position);
            }
        }

        int end = file[q..].IndexOf("endstream"u8);
        if (end < 0)
        {
            next = file.Length;
            return new PdfStream(dict, q, file.Length - q, number, generation, position);
        }

        end += q;
        next = end + 9;
        int dataEnd = end;
        if (dataEnd > q && file[dataEnd - 1] == '\n')
        {
            dataEnd--;
        }

        if (dataEnd > q && file[dataEnd - 1] == '\r')
        {
            dataEnd--;
        }

        return new PdfStream(dict, q, dataEnd - q, number, generation, position);
    }

    private void ReadTrailers(ReadOnlySpan<byte> file)
    {
        int p = 0;
        while (p < file.Length)
        {
            int i = file[p..].IndexOf("trailer"u8);
            if (i < 0)
            {
                return;
            }

            i += p;
            p = i + 7;
            if (InStream(i))
            {
                continue;
            }

            var lex = new PdfLexer(file, p);
            try
            {
                if (PdfParser.Parse(ref lex) is PdfDict d)
                {
                    _trailers.Add(d);
                    p = lex.Position;
                }
            }
            catch (InvalidDataException)
            {
                // not a trailer after all: keep looking
            }
        }
    }

    /// <summary>Whether <paramref name="offset"/> is in a stream's data, as first read.</summary>
    public bool InStream(int offset)
    {
        int lo = 0;
        int hi = Streams.Count - 1;
        while (lo <= hi)
        {
            int mid = (lo + hi) >>> 1;
            PdfStream s = Streams[mid];
            if (offset < s.Start)
            {
                hi = mid - 1;
            }
            else if (offset >= s.Start + s.Length)
            {
                lo = mid + 1;
            }
            else
            {
                return true;
            }
        }

        return false;
    }

    private void Set(int number, PdfValue value, long position)
    {
        if (!_objects.TryGetValue(number, out var old) || position >= old.Position)
        {
            _objects[number] = (value, position);
        }
    }

    private static readonly SearchValues<byte> PositionTableBytes = SearchValues.Create("0123456789 \r\n\t\f\0"u8);

    /// <summary>
    /// Adds the objects in a decoded object stream (section 7.5.7). They count as defined where the object stream is.
    /// Returns the length of the table at its start, which gives each object's number and position: up to
    /// <c>/First</c>, and no further than the digits and white space go, so it never covers an object with text in it.
    /// </summary>
    public int AddObjectStream(ReadOnlySpan<byte> decoded, PdfStream objectStream)
    {
        if (Resolve(objectStream.Dict["N"]) is not PdfNumber { Value: > 0 and <= 1_000_000 } count
            || Resolve(objectStream.Dict["First"]) is not PdfNumber { Value: >= 0 } first || first.Value > decoded.Length)
        {
            return 0;
        }

        var lex = new PdfLexer(decoded);
        var pairs = new List<(int Number, int Offset)>();
        for (int k = 0; k < (int)count.Value; k++)
        {
            if (lex.Next() != PdfTokenKind.Integer)
            {
                break;
            }

            long number = lex.Integer;
            if (lex.Next() != PdfTokenKind.Integer)
            {
                break;
            }

            pairs.Add(((int)Math.Min(number, int.MaxValue), (int)Math.Min(lex.Integer, int.MaxValue)));
        }

        ReadOnlySpan<byte> body = decoded[(int)first.Value..];
        foreach ((int number, int offset) in pairs)
        {
            if (offset < 0 || offset >= body.Length)
            {
                continue;
            }

            var at = new PdfLexer(body, offset);
            try
            {
                if (PdfParser.Parse(ref at) is { } v and not PdfKeyword)
                {
                    Set(number, v, objectStream.Position);
                }
            }
            catch (InvalidDataException)
            {
                // a damaged object: the rest of the stream is still read
            }
        }

        ReadOnlySpan<byte> table = decoded[..(int)first.Value];
        int other = table.IndexOfAnyExcept(PositionTableBytes);
        return other < 0 ? table.Length : other;
    }

    /// <summary>Follows references to the object they name; <see langword="null"/> for a missing object.</summary>
    public PdfValue? Resolve(PdfValue? value)
    {
        for (int hops = 0; value is PdfRef r && hops < 16; hops++)
        {
            value = _objects.TryGetValue(r.Number, out var o) ? o.Value : null;
        }

        return value is PdfRef ? null : value;
    }

    /// <summary>The dictionary <paramref name="value"/> is or names, or the dictionary of the stream it names.</summary>
    public PdfDict? Dict(PdfValue? value) => Resolve(value) switch
    {
        PdfDict d => d,
        PdfStream s => s.Dict,
        _ => null,
    };

    public string? NameOf(PdfValue? value) => Resolve(value) is PdfName n ? n.Value : null;

    public double? NumberOf(PdfValue? value) => Resolve(value) is PdfNumber n ? n.Value : null;

    public PdfFilter FilterOf(PdfDict dict)
    {
        PdfValue? f = Resolve(dict["Filter"]);
        if (f is not PdfArray a)
        {
            return Supported(dict, SingleFilter(f));
        }

        switch (a.Items.Count)
        {
            case 0:
                return PdfFilter.None;
            case 1:
                return Supported(dict, SingleFilter(Resolve(a.Items[0])));
            case 2 when SingleFilter(Resolve(a.Items[0])) == PdfFilter.Ascii85:
                return Supported(dict, SingleFilter(Resolve(a.Items[1])) switch
                {
                    PdfFilter.Flate => PdfFilter.Ascii85Flate,
                    PdfFilter.Lzw => PdfFilter.Ascii85Lzw,
                    _ => PdfFilter.Other,
                });
            default:
                return PdfFilter.Other;
        }
    }

    private static PdfFilter SingleFilter(PdfValue? f) => f switch
    {
        null => PdfFilter.None,
        PdfName { Value: "FlateDecode" or "Fl" } => PdfFilter.Flate,
        PdfName { Value: "LZWDecode" or "LZW" } => PdfFilter.Lzw,
        PdfName { Value: "ASCII85Decode" or "A85" } => PdfFilter.Ascii85,
        _ => PdfFilter.Other,
    };

    /// <summary>
    /// LZW data, or data in a chain, that also went through a predictor (section 7.4.4.4) isn't decoded: it would come
    /// out as noise. Predictors are for images and cross-reference data, not text.
    /// </summary>
    private PdfFilter Supported(PdfDict dict, PdfFilter filter) =>
        filter is PdfFilter.Lzw or PdfFilter.Ascii85Lzw or PdfFilter.Ascii85Flate && DecodeParameter(dict, "Predictor") is > 1
            ? PdfFilter.Other
            : filter;

    /// <summary>
    /// 1 when LZW codes get longer one code early, as they do unless the stream says otherwise; 0 when they don't.
    /// </summary>
    public int EarlyChange(PdfDict dict) => DecodeParameter(dict, "EarlyChange") is 0 ? 0 : 1;

    /// <summary>A number in the parameters of the stream's last filter, the one that decompresses it.</summary>
    private double? DecodeParameter(PdfDict dict, string key)
    {
        PdfValue? parameters = Resolve(dict["DecodeParms"]);
        if (parameters is PdfArray a)
        {
            int last = Resolve(dict["Filter"]) is PdfArray filters ? filters.Items.Count - 1 : 0;
            parameters = last < a.Items.Count ? a.Items[last] : null;
        }

        return Dict(parameters) is { } d ? NumberOf(d[key]) : null;
    }

    /// <summary>
    /// An entry of the trailer (section 7.5.5): from the last trailer that has it, or else the last cross-reference stream.
    /// </summary>
    public PdfValue? TrailerValue(string key)
    {
        for (int i = _trailers.Count - 1; i >= 0; i--)
        {
            if (_trailers[i][key] is { } v)
            {
                return v;
            }
        }

        for (int i = Streams.Count - 1; i >= 0; i--)
        {
            if (NameOf(Streams[i].Dict["Type"]) == "XRef" && Streams[i].Dict[key] is { } v)
            {
                return v;
            }
        }

        return null;
    }

    /// <summary>The document catalog (section 7.7.2), from the last trailer, or else the last object that is one.</summary>
    public PdfDict? Catalog()
    {
        for (int i = _trailers.Count - 1; i >= 0; i--)
        {
            if (Dict(_trailers[i]["Root"]) is { } root)
            {
                return root;
            }
        }

        for (int i = Streams.Count - 1; i >= 0; i--)
        {
            if (NameOf(Streams[i].Dict["Type"]) == "XRef" && Dict(Streams[i].Dict["Root"]) is { } root)
            {
                return root;
            }
        }

        return _objects.Values.Where(o => o.Value is PdfDict d && NameOf(d["Type"]) == "Catalog")
            .OrderBy(o => o.Position).Select(o => (PdfDict)o.Value).LastOrDefault();
    }

    /// <summary>
    /// The pages in order, with the resources each inherits. If the page tree can't be read, every page object in the
    /// file, in file order.
    /// </summary>
    public List<PdfPage> Pages()
    {
        var pages = new List<PdfPage>();
        var seen = new HashSet<PdfDict>(ReferenceEqualityComparer.Instance);
        if (Catalog() is { } catalog)
        {
            Walk(Dict(catalog["Pages"]), null, 0, pages, seen);
        }

        if (pages.Count == 0)
        {
            IEnumerable<PdfDict> found = _objects.Values.OrderBy(o => o.Position).Select(o => o.Value).OfType<PdfDict>()
                .Where(d => NameOf(d["Type"]) == "Page").Take(MaxPages);
            pages.AddRange(found.Select(d => new PdfPage(d, Dict(d["Resources"]), ContentsOf(d))));
        }

        return pages;
    }

    private void Walk(PdfDict? node, PdfDict? resources, int depth, List<PdfPage> pages, HashSet<PdfDict> seen)
    {
        if (node is null || depth > 64 || pages.Count >= MaxPages || !seen.Add(node))
        {
            return;
        }

        resources = Dict(node["Resources"]) ?? resources;
        if (Resolve(node["Kids"]) is PdfArray kids && NameOf(node["Type"]) != "Page")
        {
            foreach (PdfValue kid in kids.Items)
            {
                Walk(Dict(kid), resources, depth + 1, pages, seen);
            }
        }
        else
        {
            pages.Add(new PdfPage(node, resources, ContentsOf(node)));
        }
    }

    private List<PdfStream> ContentsOf(PdfDict page)
    {
        var list = new List<PdfStream>();
        switch (Resolve(page["Contents"]))
        {
            case PdfStream s:
                list.Add(s);
                break;
            case PdfArray a:
                list.AddRange(a.Items.Select(Resolve).OfType<PdfStream>());
                break;
        }

        return list;
    }
}

/// <summary>An object as read from the file, with its number and generation (which make its key in an encrypted file).</summary>
internal sealed record PdfFileObject(int Number, int Generation, PdfValue Value);

/// <summary>A page: its dictionary, the resources it uses (its own or inherited) and its content streams.</summary>
internal sealed record PdfPage(PdfDict Dict, PdfDict? Resources, List<PdfStream> Contents);
