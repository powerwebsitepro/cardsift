using System.Buffers.Binary;
using System.IO.Compression;

namespace Cardsift.Scanning;

/// <summary>Reading the entries of a ZIP file (and the formats built on it: DOCX, XLSX, JAR, APK, ...).</summary>
/// <remarks>
/// <para>Each entry is decompressed into the same pinned, locked read buffer as a plain file and gets its own
/// detection session, so a number can't run from one entry into the next and line numbers count from the start of
/// each entry. Nothing is extracted to disk. The decompressor keeps the last 32 KB it produced in its own memory,
/// which isn't locked or cleared (design.md, section 5).</para>
/// <para>Entries are checked like files on disk: images, video, audio and fonts are skipped, a PDF is scanned raw and
/// listed as a container, and an archive inside the ZIP is listed as a container without being opened, because .NET
/// would copy it into ordinary memory to open it.</para>
/// </remarks>
internal sealed partial class FileScanner
{
    /// <summary>
    /// Reading a ZIP or gzip file stops once its contents have expanded to this many times the file's size. Deflate
    /// can't expand data by more than about 1,032 times, so no real file gets there; ZIP bombs whose entries share the
    /// same data do.
    /// </summary>
    internal const long MaxExpansion = 1100;

    /// <summary>Test hook: a smaller expansion limit, so a test doesn't need a huge ZIP.</summary>
    internal long ExpansionLimit { get; init; } = MaxExpansion;

    private FileScanResult ReadZip(Stream stream, Action<FileEvent> onEvent, ScanPause? pause,
        CancellationToken cancellation, ref int used)
    {
        // The decompressor can write more into the buffer than a read reports (when an entry's stated size is wrong) or
        // write and then throw (a wrong checksum), so the whole buffer is cleared after a ZIP, not just what was read.
        used = _buffer.Count;
        long size = stream.Length;
        long budget = Budget(size);
        stream.Position = 0;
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
            return new FileScanResult(FileOutcome.NotScanned, 0, NotScannedReason.Damaged); // like other files not scanned
        }

        using (archive)
        {
            long total = 0;
            long entries = 0;
            ushort[]? methods = null;
            bool methodsRead = false;
            int index = -1;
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
                    onEvent(FileEvent.NotScanned(name, unsupported ? NotScannedReason.UnsupportedCompression : NotScannedReason.Damaged));
                    continue;
                }

                using (data)
                {
                    switch (ReadEntry(data, name, budget, ref total, onEvent, pause, cancellation))
                    {
                        case EntryOutcome.Read:
                            entries++;
                            break;
                        case EntryOutcome.TooLarge:
                            onEvent(FileEvent.NotScanned(null, NotScannedReason.ArchiveTooLarge));
                            return new FileScanResult(FileOutcome.Scanned, total, IsOpenedArchive: true, ArchiveEntries: entries);
                        case EntryOutcome.Damaged:
                            onEvent(FileEvent.NotScanned(name, NotScannedReason.Damaged));
                            break;
                        default:
                            break;
                    }
                }
            }

            return new FileScanResult(FileOutcome.Scanned, total, IsOpenedArchive: true, ArchiveEntries: entries);
        }
    }

    private long Budget(long size) => size > long.MaxValue / ExpansionLimit ? long.MaxValue : size * ExpansionLimit;

    private enum EntryOutcome
    {
        Read,
        Skipped,
        TooLarge,

        /// <summary>Corrupt compressed data or a wrong checksum. Findings before that point are already reported.</summary>
        Damaged,
    }

    /// <summary>
    /// Reads one decompressed entry (<paramref name="name"/> is <see langword="null"/> for a gzip file, which holds one),
    /// checking its first bytes like a file on disk. <paramref name="total"/> counts decompressed bytes against
    /// <paramref name="budget"/>.
    /// </summary>
    private EntryOutcome ReadEntry(Stream data, string? name, long budget, ref long total, Action<FileEvent> onEvent,
        ScanPause? pause, CancellationToken cancellation)
    {
        _session.Reset();
        _findings.Clear();
        bool first = true;
        try
        {
            int n;
            while ((n = data.Read(_storage, _buffer.Offset, _buffer.Count)) > 0)
            {
                if (total + n > budget)
                {
                    return EntryOutcome.TooLarge;
                }

                total += n;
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
                        onEvent(FileEvent.NotScanned(name, NotScannedReason.Container)); // an archive inside: not opened
                        return EntryOutcome.Skipped;
                    }

                    if (ContainerFormats.IsPdf(start))
                    {
                        onEvent(FileEvent.NotScanned(name, NotScannedReason.Container)); // scanned raw, like a PDF on disk
                    }
                }

                _session.Feed(_buffer.AsSpan(0, n), _findings);
                Emit(onEvent, name);
                cancellation.ThrowIfCancellationRequested();
                pause?.WaitWhilePaused(cancellation);
            }

            _session.Complete(_findings);
            Emit(onEvent, name);
            return EntryOutcome.Read;
        }
        catch (InvalidDataException)
        {
            _findings.Clear();
            return EntryOutcome.Damaged;
        }
        finally
        {
            _session.Reset();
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
