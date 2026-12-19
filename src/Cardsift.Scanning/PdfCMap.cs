using System.Security.Cryptography;
using System.Text;

namespace Cardsift.Scanning;

/// <summary>
/// A CMap (ISO 32000-1, section 9.10.3, and Adobe technical note 5411): its code space, and its <c>bfchar</c> and
/// <c>bfrange</c> mappings to Unicode. It doesn't change once read, so the fonts that use it share it.
/// </summary>
internal sealed class PdfCMap
{
    /// <summary>The largest CMap that's read.</summary>
    public const int MaxSize = 4 << 20;

    private readonly Dictionary<uint, string> _chars = [];
    private readonly List<(uint Low, uint High, string? Start, string[]? List)> _ranges = [];

    private PdfCMap()
    {
    }

    /// <summary>The ranges of character codes of each length; empty when the CMap has none.</summary>
    public List<(int Bytes, uint Low, uint High)> Codespace { get; } = [];

    /// <summary>
    /// Whether the CMap covers <paramref name="code"/>. Its <paramref name="text"/> can still be
    /// <see langword="null"/>, when the range it's in has no text for it.
    /// </summary>
    public bool TryGetText(uint code, out string? text)
    {
        if (_chars.TryGetValue(code, out text))
        {
            return true;
        }

        foreach (var r in _ranges)
        {
            if (code < r.Low || code > r.High)
            {
                continue;
            }

            uint delta = code - r.Low;
            if (r.List is { } list)
            {
                text = delta < list.Length ? list[delta] : null;
                return true;
            }

            string start = r.Start!;
            text = start.Length == 0 ? null : string.Concat(start.AsSpan(0, start.Length - 1), ((char)(start[^1] + delta)).ToString());
            return true;
        }

        return false;
    }

    /// <summary>Reads the decoded CMap <paramref name="data"/>.</summary>
    public static PdfCMap Read(ReadOnlySpan<byte> data)
    {
        var map = new PdfCMap();
        var lex = new PdfLexer(data);
        var operands = new List<object?>();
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
                    if (lex.Token.SequenceEqual("endcodespacerange"u8))
                    {
                        for (int i = 0; i + 1 < operands.Count; i += 2)
                        {
                            if (operands[i] is byte[] { Length: >= 1 and <= 4 } low && operands[i + 1] is byte[] high && high.Length == low.Length)
                            {
                                map.Codespace.Add((low.Length, Code(low), Code(high)));
                            }
                        }
                    }
                    else if (lex.Token.SequenceEqual("endbfchar"u8))
                    {
                        for (int i = 0; i + 1 < operands.Count; i += 2)
                        {
                            if (operands[i] is byte[] { Length: >= 1 and <= 4 } src && operands[i + 1] is byte[] dst)
                            {
                                map._chars[Code(src)] = Utf16(dst);
                            }
                        }
                    }
                    else if (lex.Token.SequenceEqual("endbfrange"u8))
                    {
                        for (int i = 0; i + 2 < operands.Count; i += 3)
                        {
                            if (operands[i] is byte[] { Length: >= 1 and <= 4 } low && operands[i + 1] is byte[] { Length: >= 1 and <= 4 } high
                                && Code(high) >= Code(low))
                            {
                                switch (operands[i + 2])
                                {
                                    case byte[] dst:
                                        map._ranges.Add((Code(low), Code(high), Utf16(dst), null));
                                        break;
                                    case string[] list:
                                        map._ranges.Add((Code(low), Code(high), null, list));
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

        return map;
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

/// <summary>
/// The CMaps of one PDF's fonts. <paramref name="decode"/> decodes a stream into ordinary memory, or returns
/// <see langword="null"/> when it can't. It's called once per stream, however many fonts use it and whether or not it
/// worked, so the work stays in proportion to the size of the PDF.
/// </summary>
internal sealed class PdfCMaps(Func<PdfStream, byte[]?> decode)
{
    private readonly Dictionary<PdfStream, PdfCMap?> _maps = new(ReferenceEqualityComparer.Instance);

    /// <summary>The CMap in <paramref name="stream"/>; <see langword="null"/> when it can't be decoded.</summary>
    public PdfCMap? Get(PdfStream stream)
    {
        if (!_maps.TryGetValue(stream, out PdfCMap? map))
        {
            byte[]? data = decode(stream);
            try
            {
                map = data is null ? null : PdfCMap.Read(data);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(data); // a damaged file could point it at other data
            }

            _maps[stream] = map;
        }

        return map;
    }
}
