using System.IO.Compression;

namespace Cardsift.Scanning;

/// <summary>Opening a ZIP or gzip file inside a ZIP or gzip file, one level deep, and copying an entry into locked memory.</summary>
/// <remarks>
/// <para>.NET can only open a ZIP from a stream it can seek in, and a ZIP entry's stream can't seek, even when it's
/// stored uncompressed. So a ZIP inside is first decompressed into a <see cref="LockedBuffer"/> of its own (locked in
/// RAM, out of crash dumps, cleared afterwards) and opened from there; .NET would otherwise copy it into ordinary
/// memory. Its entries are then read through the read buffer like any other. A ZIP inside larger than
/// <see cref="NestedArchiveLimit"/> isn't opened. A gzip file inside is decompressed as it's read, so it has no
/// size limit; only its first read is kept in a small locked buffer.</para>
/// <para>If Windows won't lock the buffer, the archive inside is listed as a container rather than read into memory
/// that could be written to the page file, and the log says so. An archive inside an archive inside is a container
/// too. Everything counts against the expansion limit of the file on disk.</para>
/// </remarks>
internal sealed partial class FileScanner
{
    /// <summary>The largest ZIP inside an archive that's opened (decompressed size).</summary>
    internal const int MaxNestedArchive = 64 << 20;

    /// <summary>Test hook: a smaller size limit for a ZIP inside.</summary>
    internal int NestedArchiveLimit { get; init; } = MaxNestedArchive;

    /// <summary>Test hook: creates the locked buffer for an archive inside; <see langword="null"/> when Windows refuses.</summary>
    internal Func<int, LockedBuffer?> CreateLockedBuffer { get; init; } = LockedBuffer.TryCreate;

    /// <summary>
    /// Opens the ZIP whose first <paramref name="n"/> bytes are in the read buffer and the rest in <paramref name="data"/>.
    /// </summary>
    private EntryOutcome ReadInnerZip(Stream data, int n, string? name, Action<FileEvent> onEvent, ScanPause? pause,
        CancellationToken cancellation)
    {
        using var copy = new EntryCopy();
        switch (CopyEntry(data, n, NestedArchiveLimit, copy, pause, cancellation))
        {
            case CopyOutcome.OverLimit:
                onEvent(FileEvent.NotScanned(name, NotScannedReason.Container)); // too large to open
                return EntryOutcome.Skipped;
            case CopyOutcome.NotLocked:
                return NotLocked(name, onEvent);
            case CopyOutcome.TooLarge:
                return EntryOutcome.TooLarge;
        }

        ArraySegment<byte> zip = copy.Data;
        using var memory = new MemoryStream(zip.Array!, zip.Offset, zip.Count, writable: false);
        switch (ReadZipEntries(memory, name, 1, onEvent, pause, cancellation))
        {
            case ArchiveOutcome.Damaged:
                return EntryOutcome.Damaged;
            case ArchiveOutcome.TooLarge:
                return EntryOutcome.TooLarge;
            default:
                _nestedOpened++;
                return EntryOutcome.Skipped; // its entries are counted, not the ZIP itself
        }
    }

    /// <summary>
    /// Decompresses the gzip file whose first <paramref name="n"/> bytes are in the read buffer and the rest in
    /// <paramref name="data"/>, and reads what's inside like an entry.
    /// </summary>
    private EntryOutcome ReadInnerGzip(Stream data, int n, string? name, Action<FileEvent> onEvent,
        ScanPause? pause, CancellationToken cancellation)
    {
        // The first read has to move out of the read buffer, which the decompressed data goes into.
        LockedBuffer? start = CreateLockedBuffer(n);
        if (start is null)
        {
            return NotLocked(name, onEvent);
        }

        using (start)
        {
            _buffer.AsSpan(0, n).CopyTo(start.Segment);
            using var joined = new JoinedStream(start.Segment[..n], data);
            using var gzip = new GZipStream(joined, CompressionMode.Decompress, leaveOpen: true);
            EntryOutcome outcome = ReadEntry(gzip, InflateRead, name, 1, onEvent, pause, cancellation);
            if (outcome != EntryOutcome.Damaged)
            {
                _nestedOpened++;
            }

            return outcome;
        }
    }

    private enum CopyOutcome
    {
        Copied,

        /// <summary>Larger than the limit; nothing more is read.</summary>
        OverLimit,

        /// <summary>Windows wouldn't lock a buffer for it; nothing more is read.</summary>
        NotLocked,

        /// <summary>Past the expansion limit of the file on disk.</summary>
        TooLarge,
    }

    /// <summary>
    /// Copies the entry whose first <paramref name="n"/> bytes are in the read buffer and the rest in
    /// <paramref name="data"/> into a locked buffer of its own, up to <paramref name="limit"/> bytes. Every byte read
    /// counts against the expansion limit. When it stops part way, or a read throws, <paramref name="copy"/> holds the
    /// start of the entry; for <see cref="CopyOutcome.OverLimit"/> and <see cref="CopyOutcome.NotLocked"/>, the read
    /// buffer holds the next <see cref="EntryCopy.Pending"/> bytes.
    /// </summary>
    /// <remarks>
    /// The buffer starts at twice what's been read and doubles as data arrives. The size the ZIP states for the entry
    /// isn't used: a tiny entry that claims 64 MB would have that much allocated and locked for it.
    /// </remarks>
    private CopyOutcome CopyEntry(Stream data, int n, int limit, EntryCopy copy, ScanPause? pause,
        CancellationToken cancellation)
    {
        copy.Pending = n;
        if (n > limit)
        {
            return CopyOutcome.OverLimit;
        }

        LockedBuffer? first = CreateLockedBuffer((int)Math.Min(2L * n, limit));
        if (first is null)
        {
            return CopyOutcome.NotLocked;
        }

        var buffer = new GrowingBuffer(first, CreateLockedBuffer);
        copy.Buffer = buffer;
        _buffer.AsSpan(0, n).CopyTo(first.Segment);
        copy.Length = n;
        copy.Pending = 0;
        while (true)
        {
            ArraySegment<byte> target = buffer.Current.Segment;
            int room = Math.Min(target.Count, limit) - copy.Length; // the buffer is rounded up to whole pages

            // Full: more data means a bigger buffer, up to the limit, so it's read into the read buffer first.
            int read = room > 0
                ? data.Read(target.Array!, target.Offset + copy.Length, Math.Min(room, InflateRead))
                : data.Read(_storage, _buffer.Offset, InflateRead);
            if (read == 0)
            {
                return CopyOutcome.Copied;
            }

            if (_expanded + read > _budget)
            {
                return CopyOutcome.TooLarge;
            }

            _expanded += read;
            if (room <= 0)
            {
                copy.Pending = read;
                if ((long)copy.Length + read > limit)
                {
                    return CopyOutcome.OverLimit;
                }

                if (!buffer.TryGrow((int)Math.Min(limit, Math.Max(2L * target.Count, (long)copy.Length + read)), copy.Length))
                {
                    return CopyOutcome.NotLocked;
                }

                _buffer.AsSpan(0, read).CopyTo(buffer.Current.Segment.AsSpan(copy.Length));
                copy.Pending = 0;
            }

            copy.Length += read;
            cancellation.ThrowIfCancellationRequested();
            pause?.WaitWhilePaused(cancellation);
        }
    }

    /// <summary>An entry copied into locked memory by <see cref="CopyEntry"/>; cleared and freed when disposed.</summary>
    private sealed class EntryCopy : IDisposable
    {
        public GrowingBuffer? Buffer { get; set; }

        /// <summary>How many bytes of the entry are in <see cref="Buffer"/>.</summary>
        public int Length { get; set; }

        /// <summary>How many bytes read after those are still in the read buffer, when the copy stopped part way.</summary>
        public int Pending { get; set; }

        public ArraySegment<byte> Data => Buffer is null ? default : Buffer.Current.Segment[..Length];

        public void Dispose() => Buffer?.Dispose();
    }

    private EntryOutcome NotLocked(string? name, Action<FileEvent> onEvent)
    {
        _nestedNotLocked++;
        onEvent(FileEvent.NotScanned(name, NotScannedReason.Container));
        return EntryOutcome.Skipped;
    }

    /// <summary>The locked buffer for a ZIP inside, swapped for a bigger one as the ZIP turns out larger.</summary>
    private sealed class GrowingBuffer(LockedBuffer first, Func<int, LockedBuffer?> create) : IDisposable
    {
        public LockedBuffer Current { get; private set; } = first;

        /// <summary>
        /// Moves the first <paramref name="keep"/> bytes into a new buffer of <paramref name="size"/> bytes and clears
        /// the old one. False, keeping the old one, when Windows won't lock the new one.
        /// </summary>
        public bool TryGrow(int size, int keep)
        {
            LockedBuffer? bigger = create(size);
            if (bigger is null)
            {
                return false;
            }

            Current.Segment.AsSpan(0, keep).CopyTo(bigger.Segment);
            Current.Dispose();
            Current = bigger;
            return true;
        }

        public void Dispose() => Current.Dispose();
    }

    /// <summary>Reads <paramref name="start"/>, then the rest of <paramref name="rest"/>. Read-only, forward only.</summary>
    private sealed class JoinedStream(ArraySegment<byte> start, Stream rest) : Stream
    {
        private int _position;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            if (_position < start.Count)
            {
                int n = Math.Min(buffer.Length, start.Count - _position);
                start.AsSpan(_position, n).CopyTo(buffer);
                _position += n;
                return n;
            }

            return rest.Read(buffer);
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
