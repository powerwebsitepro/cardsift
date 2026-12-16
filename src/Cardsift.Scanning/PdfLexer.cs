using System.Text;

namespace Cardsift.Scanning;

internal enum PdfTokenKind
{
    End,
    Integer,
    Real,
    Name,
    String,
    HexString,
    ArrayStart,
    ArrayEnd,
    DictStart,
    DictEnd,
    Keyword,
}

/// <summary>
/// Splits PDF bytes into tokens (ISO 32000-1, section 7.2). Works the same for files, object streams, content streams
/// and CMaps. Never allocates: a token is a position and a length in the input.
/// </summary>
/// <remarks>
/// For a literal string, the token is what's between the parentheses, escapes not yet undone; for a hex string, what's
/// between the angle brackets; for a name, what follows the slash. A string or hex string that runs to the end of the
/// input ends there.
/// </remarks>
internal ref struct PdfLexer
{
    private readonly ReadOnlySpan<byte> _data;

    public PdfLexer(ReadOnlySpan<byte> data, int position = 0)
    {
        _data = data;
        Position = position;
    }

    /// <summary>Where the next token starts looking.</summary>
    public int Position;

    public PdfTokenKind Kind;

    public int Start;

    public int Length;

    /// <summary>The value of an <see cref="PdfTokenKind.Integer"/> or <see cref="PdfTokenKind.Real"/> token.</summary>
    public double Number;

    /// <summary>The value of an <see cref="PdfTokenKind.Integer"/> token, capped at ±10^15.</summary>
    public long Integer;

    public readonly ReadOnlySpan<byte> Data => _data;

    public readonly ReadOnlySpan<byte> Token => _data.Slice(Start, Length);

    public static bool IsWhite(byte b) => b is 0 or 9 or 10 or 12 or 13 or 32;

    public static bool IsDelimiter(byte b) => b is (byte)'(' or (byte)')' or (byte)'<' or (byte)'>' or (byte)'[' or (byte)']'
        or (byte)'{' or (byte)'}' or (byte)'/' or (byte)'%';

    public static bool IsRegular(byte b) => !IsWhite(b) && !IsDelimiter(b);

    /// <summary>True if the token is the keyword <paramref name="word"/>.</summary>
    public readonly bool Is(ReadOnlySpan<byte> word) => Kind == PdfTokenKind.Keyword && Token.SequenceEqual(word);

    public PdfTokenKind Next()
    {
        ReadOnlySpan<byte> d = _data;
        int p = Position;
        while (p < d.Length)
        {
            if (IsWhite(d[p]))
            {
                p++;
            }
            else if (d[p] == '%')
            {
                while (p < d.Length && d[p] is not (10 or 13))
                {
                    p++;
                }
            }
            else
            {
                break;
            }
        }

        Start = p;
        if (p >= d.Length)
        {
            Position = p;
            Length = 0;
            return Kind = PdfTokenKind.End;
        }

        byte c = d[p];
        switch (c)
        {
            case (byte)'[':
                return Single(p, PdfTokenKind.ArrayStart);
            case (byte)']':
                return Single(p, PdfTokenKind.ArrayEnd);
            case (byte)'{' or (byte)'}' or (byte)')':
                return Single(p, PdfTokenKind.Keyword); // PostScript braces, or a stray parenthesis
            case (byte)'<' when p + 1 < d.Length && d[p + 1] == '<':
                Length = 2;
                Position = p + 2;
                return Kind = PdfTokenKind.DictStart;
            case (byte)'<':
            {
                int end = d[(p + 1)..].IndexOf((byte)'>');
                end = end < 0 ? d.Length : p + 1 + end;
                Start = p + 1;
                Length = end - Start;
                Position = Math.Min(end + 1, d.Length);
                return Kind = PdfTokenKind.HexString;
            }

            case (byte)'>' when p + 1 < d.Length && d[p + 1] == '>':
                Length = 2;
                Position = p + 2;
                return Kind = PdfTokenKind.DictEnd;
            case (byte)'>':
                return Single(p, PdfTokenKind.Keyword);
            case (byte)'(':
            {
                int depth = 1;
                int i = p + 1;
                while (i < d.Length)
                {
                    byte b = d[i];
                    if (b == '\\')
                    {
                        i += 2;
                        continue;
                    }

                    if (b == '(')
                    {
                        depth++;
                    }
                    else if (b == ')' && --depth == 0)
                    {
                        break;
                    }

                    i++;
                }

                i = Math.Min(i, d.Length);
                Start = p + 1;
                Length = i - Start;
                Position = Math.Min(i + 1, d.Length);
                return Kind = PdfTokenKind.String;
            }

            case (byte)'/':
            {
                int i = p + 1;
                while (i < d.Length && IsRegular(d[i]))
                {
                    i++;
                }

                Start = p + 1;
                Length = i - Start;
                Position = i;
                return Kind = PdfTokenKind.Name;
            }

            default:
            {
                int i = p;
                while (i < d.Length && IsRegular(d[i]))
                {
                    i++;
                }

                Length = i - p;
                Position = i;
                return Kind = ParseNumber(d[p..i]);
            }
        }
    }

    private PdfTokenKind Single(int p, PdfTokenKind kind)
    {
        Length = 1;
        Position = p + 1;
        return Kind = kind;
    }

    private PdfTokenKind ParseNumber(ReadOnlySpan<byte> s)
    {
        int i = 0;
        bool negative = false;
        if (s.Length > 0 && s[0] is (byte)'+' or (byte)'-')
        {
            negative = s[0] == '-';
            i = 1;
        }

        double value = 0;
        double scale = 0;
        bool digits = false;
        bool point = false;
        for (; i < s.Length; i++)
        {
            byte b = s[i];
            if (b is >= (byte)'0' and <= (byte)'9')
            {
                digits = true;
                if (point)
                {
                    scale /= 10;
                    value += (b - '0') * scale;
                }
                else
                {
                    value = Math.Min(value * 10 + (b - '0'), 1e15);
                }
            }
            else if (b == '.' && !point)
            {
                point = true;
                scale = 1;
            }
            else
            {
                return PdfTokenKind.Keyword;
            }
        }

        if (!digits)
        {
            return PdfTokenKind.Keyword;
        }

        Number = negative ? -value : value;
        Integer = (long)Number;
        return point ? PdfTokenKind.Real : PdfTokenKind.Integer;
    }

    /// <summary>
    /// Undoes the escapes of a literal string in place (section 7.3.4.2) and returns the new length. An end of line in
    /// the string becomes a line feed; a backslash before one joins the lines.
    /// </summary>
    public static int UnescapeLiteral(Span<byte> s)
    {
        int w = 0;
        for (int r = 0; r < s.Length; r++)
        {
            byte b = s[r];
            if (b == '\r')
            {
                if (r + 1 < s.Length && s[r + 1] == '\n')
                {
                    r++;
                }

                s[w++] = (byte)'\n';
                continue;
            }

            if (b != '\\' || r + 1 >= s.Length)
            {
                s[w++] = b;
                continue;
            }

            byte e = s[++r];
            switch (e)
            {
                case (byte)'n':
                    s[w++] = (byte)'\n';
                    break;
                case (byte)'r':
                    s[w++] = (byte)'\r';
                    break;
                case (byte)'t':
                    s[w++] = (byte)'\t';
                    break;
                case (byte)'b':
                    s[w++] = 8;
                    break;
                case (byte)'f':
                    s[w++] = 12;
                    break;
                case (byte)'\r':
                    if (r + 1 < s.Length && s[r + 1] == '\n')
                    {
                        r++;
                    }

                    break;
                case (byte)'\n':
                    break;
                case >= (byte)'0' and <= (byte)'7':
                {
                    int v = e - '0';
                    for (int k = 0; k < 2 && r + 1 < s.Length && s[r + 1] is >= (byte)'0' and <= (byte)'7'; k++)
                    {
                        v = v * 8 + (s[++r] - '0');
                    }

                    s[w++] = (byte)v;
                    break;
                }

                default:
                    s[w++] = e; // \( \) \\ and unknown escapes: the character itself
                    break;
            }
        }

        return w;
    }

    /// <summary>Decodes a hex string in place, ignoring white space, and returns the number of bytes.</summary>
    public static int DecodeHex(Span<byte> s)
    {
        int w = 0;
        int high = -1;
        foreach (byte b in s)
        {
            int v = HexValue(b);
            if (v < 0)
            {
                continue;
            }

            if (high < 0)
            {
                high = v;
            }
            else
            {
                s[w++] = (byte)((high << 4) | v);
                high = -1;
            }
        }

        if (high >= 0)
        {
            s[w++] = (byte)(high << 4); // an odd last digit is followed by 0
        }

        return w;
    }

    /// <summary>Decodes a hex string into a new array. Only for data that can't hold card numbers, such as CMaps.</summary>
    public static byte[] HexBytes(ReadOnlySpan<byte> s)
    {
        byte[] copy = s.ToArray();
        return copy[..DecodeHex(copy)];
    }

    /// <summary>A name with its <c>#xx</c> escapes undone.</summary>
    public static string NameString(ReadOnlySpan<byte> raw)
    {
        if (raw.IndexOf((byte)'#') < 0)
        {
            return Encoding.Latin1.GetString(raw);
        }

        var sb = new StringBuilder(raw.Length);
        for (int i = 0; i < raw.Length; i++)
        {
            if (raw[i] == '#' && i + 2 < raw.Length && HexValue(raw[i + 1]) is >= 0 and var h && HexValue(raw[i + 2]) is >= 0 and var l)
            {
                sb.Append((char)((h << 4) | l));
                i += 2;
            }
            else
            {
                sb.Append((char)raw[i]);
            }
        }

        return sb.ToString();
    }

    private static int HexValue(byte b) => b switch
    {
        >= (byte)'0' and <= (byte)'9' => b - '0',
        >= (byte)'a' and <= (byte)'f' => b - 'a' + 10,
        >= (byte)'A' and <= (byte)'F' => b - 'A' + 10,
        _ => -1,
    };
}
