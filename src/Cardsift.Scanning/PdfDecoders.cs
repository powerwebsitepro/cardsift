using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Cardsift.Scanning;

/// <summary>
/// Decodes a PDF stream in a filter .NET has no decoder for. Read-only, forward only.
/// </summary>
/// <remarks>
/// Damaged data gives an <see cref="InvalidDataException"/>, like .NET's decompressors, but only once everything decoded
/// before it has been returned. Data that just ends, without its end marker, is the end and not damage. What's decoded on
/// the way is kept only in the memory the caller gives, which is cleared when the stream is disposed.
/// </remarks>
internal abstract class PdfDecodeStream(ArraySegment<byte> work) : Stream
{
    private ArraySegment<byte> _pending;
    private bool _ended;
    private bool _damaged;

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    /// <summary>The next decoded bytes, in the work memory; empty at the end.</summary>
    protected abstract ArraySegment<byte> Next();

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        int n = 0;
        while (n < buffer.Length && !_ended)
        {
            if (_pending.Count == 0 && !TryNext())
            {
                if (_damaged && n == 0)
                {
                    throw new InvalidDataException("Damaged data in a PDF stream.");
                }

                break;
            }

            int take = Math.Min(_pending.Count, buffer.Length - n);
            _pending.AsSpan(0, take).CopyTo(buffer[n..]);
            _pending = _pending[take..];
            n += take;
        }

        return n;
    }

    private bool TryNext()
    {
        if (_damaged)
        {
            return false;
        }

        try
        {
            _pending = Next();
            _ended = _pending.Count == 0;
            return !_ended;
        }
        catch (InvalidDataException)
        {
            _damaged = true;
            return false;
        }
    }

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        CryptographicOperations.ZeroMemory(work);
        _pending = default;
        _ended = true;
        base.Dispose(disposing);
    }
}

/// <summary>ASCII85Decode (ISO 32000-1, section 7.4.3): each 4 bytes written as 5 characters, <c>~&gt;</c> at the end.</summary>
internal sealed class PdfAscii85Stream(ArraySegment<byte> input, ArraySegment<byte> work) : PdfDecodeStream(work)
{
    /// <summary>How much work memory it needs: one decoded group.</summary>
    public const int WorkSize = 4;

    private readonly ArraySegment<byte> _group = work[..WorkSize];
    private int _position;

    protected override ArraySegment<byte> Next()
    {
        ulong value = 0;
        int count = 0;
        while (_position < input.Count)
        {
            byte c = input[_position++];
            if (PdfLexer.IsWhite(c))
            {
                continue;
            }

            if (c == '~')
            {
                _position = input.Count;
                break;
            }

            if (c == 'z' && count == 0)
            {
                return Group(0, 4); // short for four zero bytes
            }

            if (c is < (byte)'!' or > (byte)'u')
            {
                throw new InvalidDataException("Not an ASCII85 character.");
            }

            value = (value * 85) + c - '!';
            if (++count == 5)
            {
                return Group(value, 4);
            }
        }

        if (count < 2)
        {
            return default; // a single character left over can't hold a byte
        }

        // The last, shorter group: one character more than it has bytes.
        for (int i = count; i < 5; i++)
        {
            value = (value * 85) + 84;
        }

        return Group(value, count - 1);
    }

    private ArraySegment<byte> Group(ulong value, int bytes)
    {
        if (value > uint.MaxValue)
        {
            throw new InvalidDataException("ASCII85 group out of range.");
        }

        BinaryPrimitives.WriteUInt32BigEndian(_group, (uint)value);
        return _group[..bytes];
    }
}

/// <summary>LZWDecode (ISO 32000-1, section 7.4.4), as used before Flate: codes of 9 to 12 bits, high bit first.</summary>
/// <remarks>
/// The table of strings is made of the decoded text, so it's kept in the work memory too. With
/// <paramref name="earlyChange"/> (1 unless <c>/EarlyChange 0</c>), codes get longer one code sooner than they need to.
/// </remarks>
internal sealed class PdfLzwStream(Stream input, int earlyChange, ArraySegment<byte> work) : PdfDecodeStream(work)
{
    private const int MaxCodes = 4096;
    private const int Clear = 256;
    private const int End = 257;
    private const int FirstFree = 258;

    /// <summary>How much work memory it needs: the table, the string being decoded and a block of input.</summary>
    public const int WorkSize = 5 * MaxCodes;

    // Each string is an earlier one (its code in _prefixes) and one more byte (in _suffixes).
    private readonly ArraySegment<byte> _suffixes = work[..MaxCodes];
    private readonly ArraySegment<byte> _prefixes = work.Slice(MaxCodes, 2 * MaxCodes);

    // A string is found from its last byte to its first, so it's written here from the end. It always fits: each is at
    // most one byte longer than the longest before it, and there are fewer than MaxCodes.
    private readonly ArraySegment<byte> _text = work.Slice(3 * MaxCodes, MaxCodes);
    private readonly ArraySegment<byte> _input = work.Slice(4 * MaxCodes, MaxCodes);
    private int _inputPosition;
    private int _inputLength;
    private uint _bits;
    private int _bitCount;
    private int _next = FirstFree;
    private int _previous = -1; // none yet, or none since the table was cleared

    protected override ArraySegment<byte> Next()
    {
        int code = ReadCode();
        while (code == Clear)
        {
            _next = FirstFree;
            _previous = -1;
            code = ReadCode();
        }

        if (code is < 0 or End)
        {
            return default;
        }

        // The one code that may not be in the table yet is the next: the previous string and its own first byte again.
        bool isNext = code == _next && _previous >= 0;
        if (code >= _next && !isNext)
        {
            throw new InvalidDataException("LZW code not in the table.");
        }

        Span<ushort> prefixes = MemoryMarshal.Cast<byte, ushort>(_prefixes.AsSpan());
        int start = isNext ? MaxCodes - 1 : MaxCodes;
        int at = isNext ? _previous : code;
        while (at >= FirstFree)
        {
            _text[--start] = _suffixes[at];
            at = prefixes[at];
        }

        _text[--start] = (byte)at;
        if (isNext)
        {
            _text[MaxCodes - 1] = (byte)at;
        }

        if (_previous >= 0 && _next < MaxCodes)
        {
            prefixes[_next] = (ushort)_previous;
            _suffixes[_next] = (byte)at;
            _next++;
        }

        _previous = code;
        return _text[start..];
    }

    /// <summary>The next code; -1 at the end of the input.</summary>
    private int ReadCode()
    {
        int width = (_next + earlyChange) switch
        {
            >= 2048 => 12,
            >= 1024 => 11,
            >= 512 => 10,
            _ => 9,
        };
        while (_bitCount < width)
        {
            if (_inputPosition == _inputLength)
            {
                _inputPosition = 0;
                _inputLength = input.Read(_input);
                if (_inputLength == 0)
                {
                    return -1;
                }
            }

            _bits = (_bits << 8) | _input[_inputPosition++];
            _bitCount += 8;
        }

        _bitCount -= width;
        return (int)(_bits >> _bitCount) & ((1 << width) - 1);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            input.Dispose();
        }

        _bits = 0;
        base.Dispose(disposing);
    }
}
