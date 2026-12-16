namespace Cardsift.Scanning;

/// <summary>
/// A <see cref="LockedBuffer"/> that grows as data is added, up to a limit: each time, the data moves to a bigger locked
/// buffer and the old one is cleared. Created only when first needed. Used for decoded PDF streams.
/// </summary>
internal sealed class LockedArena(int limit, Func<int, LockedBuffer?> create) : IDisposable
{
    private LockedBuffer? _buffer;

    public enum Growth
    {
        Ok,

        /// <summary>The data would be over the limit.</summary>
        TooLarge,

        /// <summary>Windows wouldn't lock a bigger buffer.</summary>
        NotLocked,
    }

    public int Length { get; private set; }

    /// <summary>The data so far. Moves when the arena grows: don't keep it across a call to <see cref="Reserve"/>.</summary>
    public Memory<byte> Data => _buffer is null ? Memory<byte>.Empty : _buffer.Segment.AsMemory(0, Length);

    /// <summary>The space after the data: at least what the last <see cref="Reserve"/> made room for.</summary>
    public ArraySegment<byte> Free => _buffer!.Segment[Length..];

    /// <summary>Makes room for <paramref name="count"/> more bytes.</summary>
    public Growth Reserve(int count)
    {
        long needed = (long)Length + count;
        if (needed > limit)
        {
            return Growth.TooLarge;
        }

        if (_buffer is not null && needed <= _buffer.Segment.Count)
        {
            return Growth.Ok;
        }

        int size = (int)Math.Min(limit, Math.Max(needed, Math.Max(64 << 10, 2L * (_buffer?.Segment.Count ?? 0))));
        LockedBuffer? bigger = create(size);
        if (bigger is null)
        {
            return Growth.NotLocked;
        }

        if (_buffer is not null)
        {
            _buffer.Segment.AsSpan(0, Length).CopyTo(bigger.Segment);
            _buffer.Dispose();
        }

        _buffer = bigger;
        return Growth.Ok;
    }

    /// <summary>Counts <paramref name="count"/> bytes written into <see cref="Free"/> as data.</summary>
    public void Commit(int count) => Length += count;

    /// <summary>Clears the data from <paramref name="length"/> on and keeps what's before.</summary>
    public void Truncate(int length)
    {
        if (_buffer is not null && length < Length)
        {
            _buffer.Segment.AsSpan(length, Length - length).Clear();
        }

        Length = Math.Min(Length, length);
    }

    public void Dispose()
    {
        _buffer?.Dispose(); // clears it
        _buffer = null;
        Length = 0;
    }
}
