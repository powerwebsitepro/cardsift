using System.IO.Compression;

namespace Cardsift.Scanning;

/// <summary>Opening a ZIP or gzip file inside a ZIP or gzip file, one level deep.</summary>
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
    private EntryOutcome ReadInnerZip(Stream data, int n, string? name, long sizeHint, Action<FileEvent> onEvent,
        ScanPause? pause, CancellationToken cancellation)
    {
        int limit = NestedArchiveLimit;
        if (n > limit)
        {
            onEvent(FileEvent.NotScanned(name, NotScannedReason.Container)); // too large to open
            return EntryOutcome.Skipped;
        }

        int capacity = (int)Math.Clamp(sizeHint > 0 ? sizeHint : 2L * n, n, limit);
        LockedBuffer? copy = CreateLockedBuffer(capacity);
        if (copy is null)
        {
            return NotLocked(name, onEvent);
        }

        try
        {
            _buffer.AsSpan(0, n).CopyTo(copy.Segment);
            int length = n;
            while (true)
            {
                int read;
                if (length < copy.Segment.Count)
                {
                    read = data.Read(copy.Segment.Array!, copy.Segment.Offset + length, copy.Segment.Count - length);
                    if (read == 0)
                    {
                        break;
                    }

                    if (_expanded + read > _budget)
                    {
                        return EntryOutcome.TooLarge;
                    }
                }
                else
                {
                    // Full: more data means a bigger buffer, up to the limit.
                    read = data.Read(_storage, _buffer.Offset, _buffer.Count);
                    if (read == 0)
                    {
                        break;
                    }

                    if (_expanded + read > _budget)
                    {
                        return EntryOutcome.TooLarge;
                    }

                    if ((long)length + read > limit)
                    {
                        onEvent(FileEvent.NotScanned(name, NotScannedReason.Container)); // too large to open
                        return EntryOutcome.Skipped;
                    }

                    LockedBuffer? bigger = CreateLockedBuffer((int)Math.Min(limit, Math.Max(2L * copy.Segment.Count, (long)length + read)));
                    if (bigger is null)
                    {
                        return NotLocked(name, onEvent);
                    }

                    copy.Segment.AsSpan(0, length).CopyTo(bigger.Segment);
                    copy.Dispose(); // cleared
                    copy = bigger;
                    _buffer.AsSpan(0, read).CopyTo(copy.Segment.AsSpan(length));
                }

                _expanded += read;
                length += read;
                cancellation.ThrowIfCancellationRequested();
                pause?.WaitWhilePaused(cancellation);
            }

            using var memory = new MemoryStream(copy.Segment.Array!, copy.Segment.Offset, length, writable: false);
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
        finally
        {
            copy.Dispose();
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

        try
        {
            _buffer.AsSpan(0, n).CopyTo(start.Segment);
            using var joined = new JoinedStream(start.Segment[..n], data);
            using var gzip = new GZipStream(joined, CompressionMode.Decompress, leaveOpen: true);
            EntryOutcome outcome = ReadEntry(gzip, name, 1, 0, onEvent, pause, cancellation);
            if (outcome != EntryOutcome.Damaged)
            {
                _nestedOpened++;
            }

            return outcome;
        }
        finally
        {
            start.Dispose();
        }
    }

    private EntryOutcome NotLocked(string? name, Action<FileEvent> onEvent)
    {
        _nestedNotLocked++;
        onEvent(FileEvent.NotScanned(name, NotScannedReason.Container));
        return EntryOutcome.Skipped;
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
