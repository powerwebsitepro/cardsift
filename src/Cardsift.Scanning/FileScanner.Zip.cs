using System.Buffers.Binary;
using System.IO.Compression;
using System.Runtime.ExceptionServices;

namespace Cardsift.Scanning;

/// <summary>Reading the entries of a ZIP file (and the formats built on it: DOCX, XLSX, JAR, APK, ...).</summary>
/// <remarks>
/// <para>Each entry is decompressed into the same pinned, locked read buffer as a plain file and gets its own
/// detection session, so a number can't run from one entry into the next and line numbers count from the start of
/// each entry. Nothing is extracted to disk. The decompressor keeps the last 32 KB it produced in its own memory,
/// which isn't locked or cleared (design.md, section 5).</para>
/// <para>Entries are checked like files on disk: images, video, audio and fonts are skipped, a PDF is opened like one
/// on disk (see FileScanner.Pdf.cs), and a ZIP or gzip file inside is opened, one level deep (see
/// FileScanner.Nested.cs). Other archives inside are listed as containers.</para>
/// </remarks>
internal sealed partial class FileScanner
{
    /// <summary>
    /// Reading a ZIP or gzip file stops once its contents have expanded to this many times the file's size. Deflate
    /// can't expand data by more than about 1,032 times, so no real file gets there; ZIP bombs whose entries share the
    /// same data do. Archives inside count against the same limit.
    /// </summary>
    internal const long MaxExpansion = 1100;

    // How much of a compressed entry is passed to the detector at a time.
    private const int EntryBlockSize = 64 << 10;

    // The file on disk is a ZIP or gzip file: ReadSoFar reports the counts below when it can't be read to its end.
    private bool _archiveStarted;

    // Per ZIP or gzip file on disk: the most its contents may expand to, how much they have, and what was read.
    private long _budget;
    private long _expanded;
    private long _entries;
    private long _nestedOpened;
    private long _nestedNotLocked;

    /// <summary>Test hook: a smaller expansion limit, so a test doesn't need a huge ZIP.</summary>
    internal long ExpansionLimit { get; init; } = MaxExpansion;

    private enum ArchiveOutcome
    {
        Read,
        Damaged,
        TooLarge,
    }

    private enum EntryOutcome
    {
        Read,

        /// <summary>Not scanned (media, or an archive inside, listed or opened); counted elsewhere if at all.</summary>
        Skipped,
        TooLarge,

        /// <summary>Corrupt compressed data or a wrong checksum. Findings before that point are already reported.</summary>
        Damaged,
    }

    /// <summary>Starts the counts for a ZIP or gzip file on disk.</summary>
    private void StartArchive(long size)
    {
        _budget = size > long.MaxValue / ExpansionLimit ? long.MaxValue : size * ExpansionLimit;
        _expanded = 0;
        _entries = 0;
        _nestedOpened = 0;
        _nestedNotLocked = 0;
        _pdfsOpened = 0;
        _pdfPages = 0;
        _pdfCopied = 0;
        PdfRepeated = 0;
        _repeatsSpent = false;
    }

    private FileScanResult ArchiveResult() => new(FileOutcome.Scanned, _expanded - _pdfCopied, IsOpenedArchive: true,
        ArchiveEntries: _entries, NestedArchives: _nestedOpened, NestedNotLocked: _nestedNotLocked,
        PdfsInside: _pdfsOpened, PdfPages: _pdfPages);

    private FileScanResult ReadZip(Stream stream, Action<FileEvent> onEvent, ScanPause? pause,
        CancellationToken cancellation, ref int used)
    {
        // The decompressor can write more into the buffer than a read reports (when an entry's stated size is wrong) or
        // write and then throw (a wrong checksum), so the whole buffer is cleared after a ZIP, not just what was read.
        used = _buffer.Count;
        StartArchive(stream.Length);
        _archiveStarted = true;
        stream.Position = 0;
        switch (ReadZipEntries(stream, null, 0, onEvent, pause, cancellation))
        {
            case ArchiveOutcome.Damaged:
                return new FileScanResult(FileOutcome.NotScanned, 0, NotScannedReason.Damaged); // like other files not scanned
            case ArchiveOutcome.TooLarge:
                onEvent(FileEvent.NotScanned(null, NotScannedReason.ArchiveTooLarge));
                break;
        }

        return ArchiveResult();
    }

    /// <summary>
    /// Reads every entry of the ZIP in <paramref name="stream"/>. <paramref name="outer"/> is the entry the ZIP itself
    /// is in, put in front of its entries' names (<c>inner.zip &gt; docs/a.csv</c>); <see langword="null"/> for a ZIP
    /// on disk or in a gzip file on disk. <paramref name="depth"/> is 0 for a ZIP on disk and 1 for one inside.
    /// </summary>
    private ArchiveOutcome ReadZipEntries(Stream stream, string? outer, int depth, Action<FileEvent> onEvent,
        ScanPause? pause, CancellationToken cancellation)
    {
        ZipArchive? archive = null;
        IReadOnlyList<ZipArchiveEntry> list;
        try
        {
            archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
            list = archive.Entries; // the central directory may be read only now
        }
        catch (InvalidDataException)
        {
            archive?.Dispose();
            return ArchiveOutcome.Damaged;
        }

        using (archive)
        {
            ushort[]? methods = null;
            bool methodsRead = false;
            int index = -1;

            // Entries in a compression method .NET can't read are listed once per ZIP, not once each: some apps keep
            // their data in ZIPs of thousands of entries in their own method, which would bury the rest of the report.
            string? firstUnsupported = null;
            int unsupportedCount = 0;
            void ListUnsupported()
            {
                if (unsupportedCount > 0)
                {
                    onEvent(FileEvent.NotScanned(firstUnsupported, NotScannedReason.UnsupportedCompression, unsupportedCount));
                }
            }

            foreach (ZipArchiveEntry entry in list)
            {
                index++;
                cancellation.ThrowIfCancellationRequested();
                pause?.WaitWhilePaused(cancellation);
                string name = entry.FullName;
                if (entry.Length == 0 && (name.EndsWith('/') || name.EndsWith('\\')))
                {
                    continue; // a folder
                }

                if (outer is not null)
                {
                    name = $"{outer} > {name}";
                }

                if (entry.IsEncrypted)
                {
                    onEvent(FileEvent.NotScanned(name, NotScannedReason.Encrypted));
                    continue;
                }

                Stream data;
                try
                {
                    data = entry.Open();
                }
                catch (InvalidDataException)
                {
                    // .NET doesn't say why; the central directory does. Read only when needed: this is rare.
                    if (!methodsRead)
                    {
                        methods = ReadCompressionMethods(stream);
                        methodsRead = true;
                    }

                    bool unsupported = methods is not null && index < methods.Length && methods[index] is not (0 or 8 or 9);
                    if (unsupported)
                    {
                        firstUnsupported ??= name;
                        unsupportedCount++;
                    }
                    else
                    {
                        onEvent(FileEvent.NotScanned(name, NotScannedReason.Damaged));
                    }

                    continue;
                }

                using (data)
                {
                    // Data stored uncompressed can't turn out damaged, so it's read in large reads: each one goes to the disk.
                    bool stored = data is not DeflateStream && entry.CompressedLength == entry.Length;
                    switch (ReadEntry(data, stored ? _buffer.Count : InflateRead, name, depth, onEvent, pause, cancellation))
                    {
                        case EntryOutcome.Read:
                            _entries++;
                            break;
                        case EntryOutcome.TooLarge:
                            ListUnsupported();
                            return ArchiveOutcome.TooLarge;
                        case EntryOutcome.Damaged:
                            onEvent(FileEvent.NotScanned(name, NotScannedReason.Damaged));
                            break;
                        default:
                            break;
                    }
                }
            }

            ListUnsupported();
            return ArchiveOutcome.Read;
        }
    }

    /// <summary>
    /// Reads one decompressed entry (<paramref name="name"/> is <see langword="null"/> for a gzip file on disk, which
    /// holds one), <paramref name="readSize"/> bytes at a time, checking its first bytes like a file on disk.
    /// Decompressed bytes count against the archive's expansion limit. When the data turns out damaged, can't be read
    /// any further or goes past that limit, what was read before that is scanned as if the entry ended there.
    /// </summary>
    private EntryOutcome ReadEntry(Stream data, int readSize, string? name, int depth, Action<FileEvent> onEvent,
        ScanPause? pause, CancellationToken cancellation)
    {
        _session.Reset();
        _findings.Clear();
        bool first = true;
        try
        {
            EntryBlock block;
            do
            {
                // One read is enough to see what the entry is: an image isn't decompressed any further.
                block = ReadBlock(data, first ? 1 : EntryBlockSize, readSize);
                int n = block.Length;
                if (n == 0)
                {
                    break;
                }

                if (first)
                {
                    first = false;
                    ReadOnlySpan<byte> start = _buffer.AsSpan(0, n);
                    if (ImageFormats.IsImage(start) || VideoFormats.IsVideo(start) || AudioFormats.IsAudio(start) || FontFormats.IsFont(start))
                    {
                        return EntryOutcome.Skipped;
                    }

                    if (ContainerFormats.IsArchive(start))
                    {
                        if (depth == 0 && ContainerFormats.IsZip(start))
                        {
                            return ReadInnerZip(data, n, name, onEvent, pause, cancellation);
                        }

                        if (depth == 0 && ContainerFormats.IsGzip(start))
                        {
                            return ReadInnerGzip(data, n, name, onEvent, pause, cancellation);
                        }

                        onEvent(FileEvent.NotScanned(name, NotScannedReason.Container)); // not opened: see ContainerFormats
                        return EntryOutcome.Skipped;
                    }

                    if (ContainerFormats.IsPdf(start))
                    {
                        if (!_inPdf)
                        {
                            if (ReadInnerPdf(data, n, name, depth, onEvent, pause, cancellation) is { } pdf)
                            {
                                return pdf;
                            }

                            continue; // not opened: the start is scanned raw, and the rest below
                        }

                        onEvent(FileEvent.NotScanned(name, NotScannedReason.Container)); // a PDF in a PDF: scanned raw
                    }
                }

                _session.Feed(_buffer.AsSpan(0, n), _findings);
                Emit(onEvent, name);
                cancellation.ThrowIfCancellationRequested();
                pause?.WaitWhilePaused(cancellation);
            }
            while (block.End is null && block.Error is null);

            _session.Complete(_findings);
            Emit(onEvent, name);
            block.Error?.Throw();
            return block.End ?? EntryOutcome.Read;
        }
        catch (InvalidDataException)
        {
            _findings.Clear(); // an archive inside whose own data is damaged: ReadBlock handles this entry's
            return EntryOutcome.Damaged;
        }
        finally
        {
            _session.Reset();
        }
    }

    /// <summary>
    /// What <see cref="ReadBlock"/> read. <paramref name="End"/> is set when there's no more to read, and why;
    /// <paramref name="Error"/> when the file on disk couldn't be read any further.
    /// </summary>
    private readonly record struct EntryBlock(int Length, EntryOutcome? End, ExceptionDispatchInfo? Error);

    /// <summary>
    /// Reads at least <paramref name="atLeast"/> bytes of an entry into the read buffer, or up to its end, and counts
    /// them against the expansion limit. Compressed data needs a small <paramref name="readSize"/>, because a read that
    /// runs into damaged data gives nothing; what the reads before it gave is kept.
    /// </summary>
    private EntryBlock ReadBlock(Stream data, int atLeast, int readSize)
    {
        int length = 0;
        try
        {
            while (length < atLeast)
            {
                int n = data.Read(_storage, _buffer.Offset + length, Math.Min(readSize, _buffer.Count - length));
                if (n == 0)
                {
                    return new EntryBlock(length, EntryOutcome.Read, null);
                }

                if (_expanded + n > _budget)
                {
                    return new EntryBlock(length, EntryOutcome.TooLarge, null);
                }

                _expanded += n;
                length += n;
            }

            return new EntryBlock(length, null, null);
        }
        catch (InvalidDataException)
        {
            return new EntryBlock(length, EntryOutcome.Damaged, null);
        }
        catch (Exception ex) when (BelongsToFile(ex))
        {
            return new EntryBlock(length, null, ExceptionDispatchInfo.Capture(ex));
        }
    }

    /// <summary>
    /// The compression method of each entry, in central directory order (the order of <see cref="ZipArchive.Entries"/>);
    /// <see langword="null"/> when the directory can't be read. Only the end of the file is read into the read buffer:
    /// it can hold an entry's uncompressed data.
    /// </summary>
    private ushort[]? ReadCompressionMethods(Stream stream)
    {
        try
        {
            long length = stream.Length;
            int tailLength = (int)Math.Min(length, 22 + ushort.MaxValue); // the end record, plus a comment of up to 64 KB
            Span<byte> tail = _buffer.AsSpan(0, tailLength); // cleared with the rest of the buffer after the ZIP
            stream.Position = length - tailLength;
            stream.ReadExactly(tail);

            int end = tail.Length - 22;
            while (end >= 0 && !tail[end..].StartsWith("PK\u0005\u0006"u8))
            {
                end--;
            }

            if (end < 0)
            {
                return null;
            }

            long count = BinaryPrimitives.ReadUInt16LittleEndian(tail[(end + 10)..]);
            long offset = BinaryPrimitives.ReadUInt32LittleEndian(tail[(end + 16)..]);
            if ((count == ushort.MaxValue || offset == uint.MaxValue) && end >= 20 && tail[(end - 20)..].StartsWith("PK\u0006\u0007"u8))
            {
                // ZIP64: the real count and offset are in another record, which the locator points to.
                long record = (long)BinaryPrimitives.ReadUInt64LittleEndian(tail[(end - 20 + 8)..]);
                Span<byte> zip64 = stackalloc byte[56];
                stream.Position = record;
                stream.ReadExactly(zip64);
                if (!zip64.StartsWith("PK\u0006\u0006"u8))
                {
                    return null;
                }

                count = (long)BinaryPrimitives.ReadUInt64LittleEndian(zip64[32..]);
                offset = (long)BinaryPrimitives.ReadUInt64LittleEndian(zip64[48..]);
            }

            if (count < 0 || count > length / 46 || offset < 0 || offset > length)
            {
                return null;
            }

            var methods = new ushort[count];
            Span<byte> header = stackalloc byte[46];
            long position = offset;
            for (long i = 0; i < count; i++)
            {
                stream.Position = position;
                stream.ReadExactly(header);
                if (!header.StartsWith("PK\u0001\u0002"u8))
                {
                    return null;
                }

                methods[i] = BinaryPrimitives.ReadUInt16LittleEndian(header[10..]);
                position += 46 + BinaryPrimitives.ReadUInt16LittleEndian(header[28..]) // name
                    + BinaryPrimitives.ReadUInt16LittleEndian(header[30..])             // extra field
                    + BinaryPrimitives.ReadUInt16LittleEndian(header[32..]);            // comment
            }

            return methods;
        }
        catch (IOException)
        {
            return null; // includes EndOfStreamException: the directory runs past the end of the file
        }
    }
}
