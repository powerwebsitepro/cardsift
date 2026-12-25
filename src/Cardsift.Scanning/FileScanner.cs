using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Cardsift.Detection;

namespace Cardsift.Scanning;

internal enum FileOutcome
{
    Scanned,
    NotScanned,
    Error,
}

internal readonly record struct FileScanResult(FileOutcome Outcome, long Bytes, NotScannedReason Reason = default, Exception? Error = null, bool IsContainer = false, bool IsImage = false, bool IsVideo = false, bool IsAudio = false, bool IsFont = false, bool IsArchive = false, bool IsOpenedArchive = false, long ArchiveEntries = 0, long NestedArchives = 0, long NestedNotLocked = 0, bool IsPdf = false, long PdfPages = 0, bool PdfNotLocked = false, long PdfsInside = 0);

/// <summary>
/// Scans one file at a time with one reusable, pinned read buffer and one detection session.
/// One instance per scanning thread.
/// </summary>
internal sealed partial class FileScanner : IDisposable
{
    public const int BufferSize = 1 << 20;

    private static readonly FileStreamOptions OpenOptions = new()
    {
        Mode = FileMode.Open,
        Access = FileAccess.Read,
        Share = FileShare.ReadWrite | FileShare.Delete, // read files other programs have open, unless locked exclusively
        BufferSize = 0,
        Options = FileOptions.SequentialScan,
    };

    // The read buffer is a page-aligned window inside a pinned array one page larger, so it has its pages to itself.
    // Two pinned arrays can share the page where one ends and the next begins; locking one and unlocking the other
    // would then unlock the page they share, and the second unlock would fail and leave its pages locked.
    private readonly byte[] _storage = GC.AllocateUninitializedArray<byte>(BufferSize + PdfWorkSize + Environment.SystemPageSize, pinned: true);
    private readonly ArraySegment<byte> _locked;

    // The two parts of the window: the read buffer, and work memory for decoding PDF streams (see PdfDecodeStream).
    private readonly ArraySegment<byte> _buffer;
    private readonly ArraySegment<byte> _pdfWork;
    private readonly DetectionSession _session = new();
    private readonly List<Finding> _findings = [];
    private readonly Func<string, Stream> _open;

    public FileScanner()
        : this(static path => new FileStream(path, OpenOptions))
    {
    }

    /// <summary>Test hook: lets tests supply a stream that fails part way.</summary>
    internal FileScanner(Func<string, Stream> open)
    {
        _open = open;
        CryptographicOperations.ZeroMemory(_storage);
        int page = Environment.SystemPageSize;
        long address = Marshal.UnsafeAddrOfPinnedArrayElement(_storage, 0);
        _locked = new ArraySegment<byte>(_storage, (int)((page - (address % page)) % page), BufferSize + PdfWorkSize);
        _buffer = _locked[..BufferSize];
        _pdfWork = _locked[BufferSize..];
        ExcludedFromCrashDumps = CrashDumps.Exclude(_locked);
        LockedInMemory = MemoryLock.TryLock(_locked);
    }

    /// <summary>Whether Windows accepted keeping the read buffer out of crash dumps.</summary>
    internal bool ExcludedFromCrashDumps { get; }

    /// <summary>Whether the read buffer is locked in RAM, so it's never written to the page file.</summary>
    internal bool LockedInMemory { get; }

    /// <summary>The read buffer and the PDF work memory, for tests that check they're cleared after each file.</summary>
    internal ReadOnlySpan<byte> Buffer => _locked;

    /// <summary>
    /// Scans <paramref name="path"/> and passes each finding to <paramref name="onFinding"/>. When
    /// <paramref name="finalPath"/> is given, the file is read only if the opened file's real path is that one
    /// (see <see cref="PathCheck"/>); otherwise it isn't read, with reason <c>redirected</c>.
    /// </summary>
    public FileScanResult Scan(string path, Action<Finding> onFinding, CancellationToken cancellation, ScanPause? pause = null,
        string? finalPath = null) =>
        ScanEvents(path, e =>
        {
            if (e.Finding is { } f)
            {
                onFinding(f);
            }
        }, cancellation, pause, finalPath);

    /// <summary>
    /// Like <see cref="Scan"/>, but also passes on where in a ZIP each finding is, and ZIP entries that weren't scanned.
    /// </summary>
    public FileScanResult ScanEvents(string path, Action<FileEvent> onEvent, CancellationToken cancellation, ScanPause? pause = null,
        string? finalPath = null)
    {
        Stream stream;
        try
        {
            stream = _open(path);
        }
        catch (Exception ex) when (BelongsToFile(ex))
        {
            return Failed(ex);
        }

        using (stream)
        {
            // Checked on the handle that is read, so nothing can change between the check and the read.
            if (finalPath is not null && stream is FileStream file && !PathCheck.Matches(PathCheck.FinalPath(file.SafeFileHandle), finalPath))
            {
                return new FileScanResult(FileOutcome.NotScanned, 0, NotScannedReason.Redirected);
            }

            return Read(stream, onEvent, pause, cancellation);
        }
    }

    // Any failure except cancellation is recorded for this file, and the scan goes on with the next one.
    private FileScanResult Read(Stream stream, Action<FileEvent> onEvent, ScanPause? pause, CancellationToken cancellation)
    {
        int used = 0;
        long total = 0;
        bool container = false;
        bool pdfNotLocked = false;
        _archiveStarted = false;
        _pdfLength = null;
        try
        {
            _session.Reset();
            int n;
            while ((n = stream.Read(_storage, _buffer.Offset, _buffer.Count)) > 0)
            {
                used = Math.Max(used, n);
                if (total == 0)
                {
                    if (ImageFormats.IsImage(_buffer.AsSpan(0, n)))
                    {
                        return new FileScanResult(FileOutcome.Scanned, n, IsImage: true); // skipped: see ImageFormats
                    }

                    if (VideoFormats.IsVideo(_buffer.AsSpan(0, n)))
                    {
                        return new FileScanResult(FileOutcome.Scanned, n, IsVideo: true); // skipped: see VideoFormats
                    }

                    if (AudioFormats.IsAudio(_buffer.AsSpan(0, n)))
                    {
                        return new FileScanResult(FileOutcome.Scanned, n, IsAudio: true); // skipped: see AudioFormats
                    }

                    if (FontFormats.IsFont(_buffer.AsSpan(0, n)))
                    {
                        return new FileScanResult(FileOutcome.Scanned, n, IsFont: true); // skipped: see FontFormats
                    }

                    // Opened and its entries scanned. Reading a ZIP means jumping to its directory at the end, so
                    // only a stream that can seek; test streams that can't are skipped like other archives.
                    if (stream.CanSeek && ContainerFormats.IsZip(_buffer.AsSpan(0, n)))
                    {
                        return ReadZip(stream, onEvent, pause, cancellation, ref used);
                    }

                    // Decompressed from the start, so it too needs a stream that can go back there.
                    if (stream.CanSeek && ContainerFormats.IsGzip(_buffer.AsSpan(0, n)))
                    {
                        return ReadGzip(stream, onEvent, pause, cancellation, ref used);
                    }

                    if (ContainerFormats.IsArchive(_buffer.AsSpan(0, n)))
                    {
                        return new FileScanResult(FileOutcome.Scanned, n, IsContainer: true, IsArchive: true); // skipped: see ContainerFormats
                    }

                    // Its pages are read, which means jumping around in it. Larger PDFs, and test streams that can't
                    // seek, are scanned raw and listed as containers, as before.
                    if (stream.CanSeek && ContainerFormats.IsPdf(_buffer.AsSpan(0, n)) && stream.Length <= PdfLimit)
                    {
                        if (ReadPdf(stream, onEvent, pause, cancellation, ref used) is { } pdf)
                        {
                            return pdf;
                        }

                        pdfNotLocked = true; // nothing read yet: the first read is still in the buffer
                    }

                    container = ContainerFormats.IsPdf(_buffer.AsSpan(0, n));
                }

                total += n;
                _session.Feed(_buffer.AsSpan(0, n), _findings);
                Emit(onEvent, null);
                cancellation.ThrowIfCancellationRequested();
                pause?.WaitWhilePaused(cancellation); // large files can take minutes, so pause between reads
            }

            _session.Complete(_findings);
            Emit(onEvent, null);
            return new FileScanResult(FileOutcome.Scanned, total, IsContainer: container, PdfNotLocked: pdfNotLocked);
        }
        catch (Exception ex) when (BelongsToFile(ex))
        {
            used = _buffer.Count; // a failed read may have written part of the buffer without saying how much
            FileScanResult failed = Failed(ex);
            return ReadSoFar(total) with { Outcome = failed.Outcome, Reason = failed.Reason, Error = failed.Error };
        }
        finally
        {
            CryptographicOperations.ZeroMemory(_buffer.AsSpan(0, used));
            _session.Reset();
            _findings.Clear();
        }
    }

    /// <summary>
    /// The totals of a file that couldn't be read to its end, so they match the findings already reported.
    /// <paramref name="total"/> is what was read of a file scanned raw. A ZIP or gzip file counts as opened only if
    /// something in it could be read, like a damaged one.
    /// </summary>
    private FileScanResult ReadSoFar(long total) =>
        _pdfLength is { } length ? PdfResult(length)
        : _archiveStarted && _expanded > 0 ? ArchiveResult()
        : new FileScanResult(FileOutcome.Scanned, total);

    private void Emit(Action<FileEvent> onEvent, string? entry)
    {
        foreach (Finding f in _findings)
        {
            onEvent(new FileEvent(f, entry));
        }

        _findings.Clear();
    }

    // A failure of this one file, recorded so the scan goes on with the next. Cancellation stops the scan, and
    // running out of memory isn't about the file: both go to the scan's own handler, which still writes a summary.
    private static bool BelongsToFile(Exception ex) => ex is not (OperationCanceledException or OutOfMemoryException);

    private static FileScanResult Failed(Exception ex) =>
        NotScannedReasonNames.Classify(ex) is { } reason
            ? new FileScanResult(FileOutcome.NotScanned, 0, reason)
            : new FileScanResult(FileOutcome.Error, 0, Error: ex);

    public void Dispose()
    {
        CryptographicOperations.ZeroMemory(_storage);
        if (ExcludedFromCrashDumps)
        {
            _ = CrashDumps.StopExcluding(_locked);
        }

        if (LockedInMemory)
        {
            _ = MemoryLock.Unlock(_locked);
        }

        _session.Dispose();
    }
}
