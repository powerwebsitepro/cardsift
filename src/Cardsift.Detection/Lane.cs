using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Security.Cryptography;

namespace Cardsift.Detection;

/// <summary>
/// One way of reading the input bytes as characters: bytes (ASCII/UTF-8), or 16-bit units starting at an
/// even or an odd byte offset. Each lane turns the bytes into symbols, keeps a short carry-over between
/// chunks and runs <see cref="SymbolMatcher"/> over them.
/// </summary>
/// <remarks>
/// For the ASCII characters the detector cares about, UTF-16 little-endian read from byte 0 and big-endian
/// read from byte 1 produce the same characters (and the other way round), so two 16-bit lanes cover both
/// byte orders. Both decode as little-endian. A character whose low byte is at an even offset is reported
/// as UTF-16LE; one at an odd offset is reported as UTF-16BE starting one byte earlier. UTF-16 text that
/// does not start at an even offset is therefore reported with the other byte order.
/// </remarks>
internal sealed class Lane : IDisposable
{
    private const int InitialCapacity = 64 * 1024;

    // Like git: a NUL in the first 8000 bytes means binary data, so findings get a byte offset, not a line.
    private const int ClassifyBytes = 8000;

    private readonly bool _wide;
    private readonly int _alignment;

    private byte[] _buffer;
    private int _length;        // symbols in _buffer
    private int _cursor;        // next symbol to examine
    private long _bufferStart;  // absolute symbol index of _buffer[0]
    private long _bytesSeen;
    private int _pendingByte = -1;
    private bool? _isText;
    private long _linesCountedTo; // absolute symbol index up to which newlines are counted
    private long _newlines;
    private bool _disposed;

    /// <summary>Creates a byte lane (<paramref name="wide"/> false) or a 16-bit lane at byte 0 or 1.</summary>
    public Lane(bool wide, int alignment)
    {
        _wide = wide;
        _alignment = wide ? alignment : 0;
        Encoding = !wide ? TextEncodingKind.Utf8
            : alignment == 0 ? TextEncodingKind.Utf16LittleEndian
            : TextEncodingKind.Utf16BigEndian;
        _buffer = GC.AllocateArray<byte>(InitialCapacity, pinned: true);
    }

    public TextEncodingKind Encoding { get; }

    /// <summary>The whole buffer, used and unused, so tests can check that card data is wiped.</summary>
    internal ReadOnlySpan<byte> BufferForTests => _buffer;

    /// <summary>Symbols in use at the start of <see cref="BufferForTests"/>.</summary>
    internal int LengthForTests => _length;

    private int ClassifySymbols => _wide ? ClassifyBytes / 2 : ClassifyBytes;

    public void Reset()
    {
        CryptographicOperations.ZeroMemory(_buffer.AsSpan(0, _length));
        _length = 0;
        _cursor = 0;
        _bufferStart = 0;
        _bytesSeen = 0;
        _pendingByte = -1;
        _isText = null;
        _linesCountedTo = 0;
        _newlines = 0;
    }

    public void Append(ReadOnlySpan<byte> chunk)
    {
        if (!_wide)
        {
            EnsureCapacity(_length + chunk.Length);
            chunk.CopyTo(_buffer.AsSpan(_length));
            _length += chunk.Length;
            _bytesSeen += chunk.Length;
            return;
        }

        int i = 0;
        if (_bytesSeen < _alignment)
        {
            i = (int)Math.Min(_alignment - _bytesSeen, chunk.Length);
        }

        _bytesSeen += chunk.Length;
        EnsureCapacity(_length + ((chunk.Length - i + 1) / 2) + 1);
        byte[] buffer = _buffer;
        int length = _length;

        if (_pendingByte >= 0 && i < chunk.Length)
        {
            buffer[length++] = SymbolMatcher.ToSymbol(Unit((byte)_pendingByte, chunk[i]));
            _pendingByte = -1;
            i++;
        }

        int pairs = (chunk.Length - i) / 2;
        WideToSymbols(chunk.Slice(i, pairs * 2), buffer.AsSpan(length, pairs));
        length += pairs;
        i += pairs * 2;

        if (i < chunk.Length)
        {
            _pendingByte = chunk[i];
        }

        _length = length;
    }

    private static int Unit(byte low, byte high) => low | (high << 8);

    /// <summary>
    /// Turns little-endian 16-bit units into symbols: units below 0x80 keep their value (NUL stays 0),
    /// everything else becomes <see cref="SymbolMatcher.Other"/>. Uses 128-bit vectors (16 units at a time).
    /// </summary>
    internal static void WideToSymbols(ReadOnlySpan<byte> source, Span<byte> destination)
    {
        int count = source.Length / 2;
        int k = 0;
        if (Vector128.IsHardwareAccelerated && BitConverter.IsLittleEndian)
        {
            Vector128<ushort> limit = Vector128.Create((ushort)0x80);
            ref byte src = ref MemoryMarshal.GetReference(source);
            ref byte dst = ref MemoryMarshal.GetReference(destination);
            for (; k + 16 <= count; k += 16)
            {
                Vector128<ushort> a = Vector128.LoadUnsafe(ref src, (nuint)(k * 2)).AsUInt16();
                Vector128<ushort> b = Vector128.LoadUnsafe(ref src, (nuint)((k * 2) + 16)).AsUInt16();
                a = Vector128.ConditionalSelect(Vector128.LessThan(a, limit), a, limit);
                b = Vector128.ConditionalSelect(Vector128.LessThan(b, limit), b, limit);
                Vector128.Narrow(a, b).StoreUnsafe(ref dst, (nuint)k);
            }
        }

        for (; k < count; k++)
        {
            destination[k] = SymbolMatcher.ToSymbol(Unit(source[2 * k], source[(2 * k) + 1]));
        }
    }

    /// <summary>Matches everything that can be decided now; with <paramref name="final"/> the input has ended.</summary>
    public void Process(bool final, List<Finding> output)
    {
        if (final && _pendingByte >= 0)
        {
            // A lone last byte: big-endian text read from an odd offset ends with the low byte of its
            // last character and no partner byte, so treat the missing byte as zero.
            EnsureCapacity(_length + 1);
            _buffer[_length++] = SymbolMatcher.ToSymbol(_pendingByte);
            _pendingByte = -1;
        }

        if (_isText is null)
        {
            if (_bufferStart + _length < ClassifySymbols && !final)
            {
                return; // wait until the start of the file can be classified as text or binary
            }

            int check = (int)Math.Min(_length, ClassifySymbols - _bufferStart);
            _isText = _buffer.AsSpan(0, check).IndexOf((byte)0) < 0;
        }

        ReadOnlySpan<byte> s = _buffer.AsSpan(0, _length);
        while (_cursor < _length)
        {
            int rel = s[_cursor..].IndexOfAny(SymbolMatcher.StartSymbols);
            if (rel < 0)
            {
                _cursor = _length;
                break;
            }

            int p = _cursor + rel;
            if (!final && _length - p < SymbolMatcher.Lookahead)
            {
                _cursor = p; // not enough data yet to decide; try again with the next chunk
                break;
            }

            if (SymbolMatcher.TryMatch(s, p, out SymbolMatch match))
            {
                output.Add(ToFinding(match));
                _cursor = match.End;
            }
            else
            {
                _cursor = SymbolMatcher.NextCandidate(s, p);
            }
        }

        Compact();
    }

    private Finding ToFinding(SymbolMatch match)
    {
        long symbol = _bufferStart + match.Start;
        // Little-endian at even offsets; big-endian (high byte first, one byte earlier) at odd offsets.
        long offset = _wide ? 2 * symbol : symbol;
        long? line = null;
        if (_isText == true)
        {
            CountNewlinesTo(symbol);
            line = _newlines + 1;
        }

        Evidence evidence = Explain(match, line is not null);
        return new Finding(match.Kind, match.Brand, match.MaskedPan, Encoding, offset, line)
        {
            Confidence = Rate(evidence),
            Evidence = evidence,
        };
    }

    // Every rule that applies to a match. The masked number has one character per digit, so its length is the
    // number of digits.
    internal static Evidence Explain(SymbolMatch match, bool inText) =>
        (match.IsTestNumber ? Evidence.TestNumber : Evidence.None)
        | (inText ? Evidence.None : Evidence.Binary)
        | (match.MaskedPan.Length is 12 or 13 or >= 17 ? Evidence.UnusualLength : Evidence.None)
        | (match.AfterHyphenatedWord ? Evidence.HyphenatedWord : Evidence.None)
        | (match.InNumberList ? Evidence.NumberList : Evidence.None)
        | (match.AfterIdPrefix ? Evidence.IdPrefix : Evidence.None);

    // A test number is "test" whatever else applies; any other rule makes it "low".
    internal static Confidence Rate(Evidence evidence) =>
        (evidence & Evidence.TestNumber) != 0 ? Confidence.Test
        : evidence != Evidence.None ? Confidence.Low
        : Confidence.High;

    private void CountNewlinesTo(long absolute)
    {
        int from = (int)(_linesCountedTo - _bufferStart);
        int count = (int)(absolute - _linesCountedTo);
        if (count > 0)
        {
            _newlines += _buffer.AsSpan(from, count).Count((byte)'\n');
            _linesCountedTo = absolute;
        }
    }

    // Drops symbols that are no longer needed, keeping the symbols before the cursor that the boundary checks read.
    private void Compact()
    {
        int keep = Math.Max(0, _cursor - SymbolMatcher.LookBehind);
        if (keep == 0)
        {
            return;
        }

        if (_isText == true)
        {
            CountNewlinesTo(_bufferStart + keep);
        }

        int remaining = _length - keep;
        _buffer.AsSpan(keep, remaining).CopyTo(_buffer);
        CryptographicOperations.ZeroMemory(_buffer.AsSpan(remaining, keep));
        _length = remaining;
        _cursor -= keep;
        _bufferStart += keep;
    }

    private void EnsureCapacity(int needed)
    {
        if (needed <= _buffer.Length)
        {
            return;
        }

        int size = Math.Max(needed, _buffer.Length * 2);
        byte[] bigger = GC.AllocateArray<byte>(size, pinned: true);
        _buffer.AsSpan(0, _length).CopyTo(bigger);
        CryptographicOperations.ZeroMemory(_buffer);
        _buffer = bigger;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        CryptographicOperations.ZeroMemory(_buffer);
        _disposed = true;
    }
}
