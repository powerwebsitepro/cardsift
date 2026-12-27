using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using Cardsift.Detection;

namespace Cardsift.Scanning;

/// <summary>Receives progress while a scan runs.</summary>
public interface IScanProgress
{
    /// <summary>
    /// Called for each file, in the order files are listed, before its results are recorded. Files are read a few at
    /// a time, so the file may already be read or still being read. The path is already redacted.
    /// </summary>
    void CurrentFile(string redactedPath, ScanProgress progress);
}

/// <summary>How far a scan has got.</summary>
/// <param name="BytesDone">Size of the files handled so far (scanned or skipped), from the folder listing.</param>
/// <param name="BytesTotal">Size of all files to scan, or <see langword="null"/> while it is still being counted.</param>
/// <param name="Elapsed">Time since the scan started.</param>
public readonly record struct ScanProgress(long BytesDone, long? BytesTotal, TimeSpan Elapsed);

/// <summary>Thrown when the scan can't start, for example when the report can't be created.</summary>
public sealed class ScanSetupException : Exception
{
    /// <summary>Creates the exception.</summary>
    public ScanSetupException(string message, Exception? inner = null)
        : base(message, inner)
    {
    }

    /// <summary>Creates the exception.</summary>
    public ScanSetupException()
    {
    }

    /// <summary>Creates the exception.</summary>
    public ScanSetupException(string message)
        : base(message)
    {
    }
}

/// <summary>Runs a scan: walks files, scans them, writes the report and log.</summary>
public static class Scanner
{
    /// <summary>cardsift version, for example <c>1.2.3-beta.4</c>.</summary>
    public static string Version { get; } =
        (typeof(Scanner).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0")
            .Split('+')[0];

    /// <summary>
    /// Runs the scan. Per-file problems never stop the scan; they are recorded in the report.
    /// Throws <see cref="ScanSetupException"/> when the report or log can't be created.
    /// </summary>
    public static ScanResult Run(ScanOptions options, IScanProgress? progress, CancellationToken cancellation)
    {
        ArgumentNullException.ThrowIfNull(options);
        bool heapLeftOut = CrashDumps.LeaveOutHeap();
        DateTimeOffset started = DateTimeOffset.Now;
        RunMode runMode = options.RunModeOverride ?? NativeMethods.CurrentRunMode();

        string outputRoot = PathRules.Normalize(options.OutputRoot);
        string[] targets = [.. options.Targets.Select(PathRules.Normalize)];
        string[] own = options.ProgramFile is { } program ? [outputRoot, PathRules.Normalize(program)] : [outputRoot];
        string[] exclusions = [.. options.Exclusions.Select(PathRules.Normalize).Concat(own).Distinct(StringComparer.OrdinalIgnoreCase)];

        FileStream reportStream;
        FileStream logStream;
        try
        {
            (reportStream, logStream) = OutputFiles.Create(outputRoot, started);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            throw new ScanSetupException($"Can't create the report in {Redactor.Redact(outputRoot)}: {Redactor.Redact(ex.Message)}", ex);
        }

        var result = new ScanResult { ReportPath = reportStream.Name, LogPath = logStream.Name, RunMode = runMode, Started = started };
        using var report = new ReportWriter(reportStream);
        using var log = new ScanLog(logStream, Path.GetFileName(logStream.Name));
        using var awake = KeepAwake.Start();
        using BackupRights? backupRights = (options.BackupRightsOverride ?? runMode == RunMode.Administrator)
            ? BackupRights.TryEnable()
            : null;
        var details = new FileDetailsReader();
        Func<FileScanner> createScanner = () => options.CreateScannerOverride is { } create ? create()
            : options.OpenFileOverride is { } open ? new FileScanner(open)
            : backupRights is not null ? new FileScanner(BackupRights.Open)
            : new FileScanner();
        int threads = Math.Clamp(options.ScanThreads ?? (options.BackgroundMode ? ScanOptions.BackgroundThreads : ScanOptions.FastThreads), 1, ScanOptions.MaxThreads);
        using var workers = new FileScanWorkers(threads, createScanner, options.Pause, cancellation);

        // Only needed for the console's "time left"; counting lists folders but never reads files.
        ScanPause? pause = options.Pause;
        using SizeEstimate? estimate = progress is null ? null : SizeEstimate.Start(targets, exclusions, cancellation, pause);
        var clock = Stopwatch.StartNew();
        long bytesDone = 0;

        try
        {
            bool background = options.BackgroundMode && NativeMethods.EnterBackgroundMode();
            log.Write($"Crash dumps: heap left out {heapLeftOut}; read buffers excluded {workers.Scanners.All(s => s.ExcludedFromCrashDumps)}. Page file: read buffers locked in RAM {workers.Scanners.All(s => s.LockedInMemory)}. Scanning threads {threads}. Idle sleep held off {awake.Active}");
            if (CrashDumps.DotNetDumpSetting() is { } dumpVariable)
            {
                log.Write($"Warning: {dumpVariable}=1 turns on .NET crash dumps; a crash could write file contents to disk.");
            }

            string lastAccess = LastAccessUpdates.Read();
            log.Write($"cardsift {Version} started; run mode {runMode}; background mode {background}; backup rights {backupRights is not null}; last-access updates {lastAccess}");
            report.WriteScan(Version, started, runMode, targets, exclusions, background, backupRights is not null, lastAccess);

            // Files are read ahead of the report by the workers. Up to this many walk items wait to be recorded, in
            // walk order, so the report comes out in the same order whatever the number of threads.
            var pending = new Queue<(WalkItem Item, FileScanWorkers.Job? Job)>();
            int window = threads * 4;
            foreach (WalkItem item in FileWalker.Walk(targets, exclusions))
            {
                cancellation.ThrowIfCancellationRequested();
                pause?.WaitWhilePaused(cancellation);
                FileScanWorkers.Job? job = null;
                if (item.Kind == WalkItemKind.File)
                {
                    job = workers.Start(item.Path, item.FinalPath);
                }

                pending.Enqueue((item, job));
                while (pending.Count > 0 && (pending.Count > window || pending.Peek().Job is not { } head || head.Done.Task.IsCompleted))
                {
                    Collect(pending.Dequeue());
                }
            }

            while (pending.Count > 0)
            {
                Collect(pending.Dequeue());
            }

            // Files skipped for an expected reason (locked, access denied, ...) are listed as not_scanned but
            // don't make the scan incomplete; only unexpected errors do.
            result.Status = result.ScanErrors == 0 ? ScanStatus.Complete : ScanStatus.Incomplete;
        }
        catch (OperationCanceledException)
        {
            result.Status = ScanStatus.Interrupted;
            log.Write("Scan interrupted by the user.");
        }
#pragma warning disable CA1031 // a crash must still try to leave a summary
        catch (Exception ex)
#pragma warning restore CA1031
        {
            result.Status = ScanStatus.Failed;
            TryLog(log, $"Scan failed: {ex}");
        }

        workers.Dispose(); // stops any file still being read after an interruption, and wipes the read buffers

        try
        {
            result.Finished = DateTimeOffset.Now;
            result.PausedTime = pause?.PausedTime ?? TimeSpan.Zero;
            report.WriteSummary(result.Finished, result);
            log.Write($"Finished: {result.Status}; files {result.FilesScanned}; archives opened {result.ArchivesOpened}, entries scanned {result.ArchiveEntriesScanned}; PDFs opened {result.PdfsOpened}, pages {result.PdfPagesScanned}; findings {result.Findings}; not scanned {result.NotScanned}; errors {result.ScanErrors}; images skipped {result.ImagesSkipped}; videos skipped {result.VideosSkipped}; audio skipped {result.AudioSkipped}; fonts skipped {result.FontsSkipped}; paused {(long)result.PausedTime.TotalSeconds} s; active {(long)result.ActiveTime.TotalSeconds} s; {(result.BytesPerSecond / (1024 * 1024)).ToString("0.0", CultureInfo.InvariantCulture)} MB/s");
        }
        catch (IOException ex)
        {
            result.Status = ScanStatus.Failed;
            TryLog(log, $"Couldn't write the summary: {ex}");
        }

        return result;

        ScanProgress CurrentProgress() => progress is null ? default
            : new ScanProgress(bytesDone, estimate?.Total, clock.Elapsed - (pause?.PausedTime ?? TimeSpan.Zero));

        void RecordWalkItem(WalkItem item)
        {
            switch (item.Kind)
            {
                case WalkItemKind.LinkSkipped:
                    result.LinksSkipped++;
                    break;
                case WalkItemKind.NotScanned:
                    RecordNotScanned(item.Path, item.Reason, runMode, report, result);
                    break;
                default:
                    RecordError(item.Path, item.Error!, report, log, result);
                    break;
            }
        }

        void Collect((WalkItem Item, FileScanWorkers.Job? Job) entry)
        {
            if (entry.Job is not { } job)
            {
                RecordWalkItem(entry.Item);
                return;
            }

            progress?.CurrentFile(Redactor.Redact(job.Path), CurrentProgress());
            var findings = new FileFindings(job.Path, details, report, log, result);
            FileScanResult outcome = FileScanWorkers.Collect(job, findings.Add, cancellation);
            RecordOutcome(job.Path, outcome, findings, report, log, result, runMode);
            bytesDone += entry.Item.Length;
        }
    }

    /// <summary>
    /// Writes a file's findings, and ZIP entries that weren't scanned, to the report as they come and counts them.
    /// </summary>
    private sealed class FileFindings(string path, FileDetailsReader detailsReader, ReportWriter report, ScanLog log, ScanResult result)
    {
        private FileDetails? _details; // read once, only for files with findings

        public long Count { get; private set; }

        public Finding? First { get; private set; }

        /// <summary>The ZIP entry of <see cref="First"/>, if it's in one.</summary>
        public string? FirstEntry { get; private set; }

        public void Add(FileEvent e)
        {
            if (e.Finding is not { } f)
            {
                // A ZIP entry (or, with no entry, the rest of a ZIP or gzip file) that wasn't scanned. Like containers on
                // disk, archives inside a ZIP or gzip file are a known gap, counted separately.
                report.WriteNotScanned(path, e.Reason, e.Entry, e.Entries);
                if (e.Error is { } error)
                {
                    string pdf = e.Entry is null ? path : $"{path} > {e.Entry}";
                    log.Write($"PDF reader failed on {pdf}: {error}");
                }

                if (e.Reason == NotScannedReason.Container)
                {
                    result.Containers++;
                }
                else
                {
                    result.NotScanned++;
                }

                return;
            }

            _details ??= detailsReader.Read(path);
            report.WriteFinding(path, e.Entry, f, _details.Value);
            result.Findings++;
            switch (f.Confidence)
            {
                case Confidence.High:
                    result.HighConfidenceFindings++;
                    break;
                case Confidence.Low:
                    result.LowConfidenceFindings++;
                    break;
                default:
                    result.TestNumberFindings++;
                    break;
            }

            Count++;
            if (First is null || f.Confidence < First.Confidence)
            {
                First = f; // the first finding at the best level seen so far
                FirstEntry = e.Entry;
            }
        }
    }

    private static void RecordOutcome(string path, FileScanResult outcome, FileFindings findings, ReportWriter report, ScanLog log,
        ScanResult result, RunMode runMode)
    {
        if (outcome.IsImage)
        {
            result.ImagesSkipped++;
            return;
        }

        if (outcome.IsVideo)
        {
            result.VideosSkipped++;
            return;
        }

        if (outcome.IsAudio)
        {
            result.AudioSkipped++;
            return;
        }

        if (outcome.IsFont)
        {
            result.FontsSkipped++;
            return;
        }

        if (outcome.IsArchive)
        {
            // Not read past the first bytes, but listed: an archive may hold card data that phase 1 can't see.
            report.WriteNotScanned(path, NotScannedReason.Container);
            result.Containers++;
            return;
        }

        if (findings.First is { } first)
        {
            result.FilesWithFindings++;
            result.AddFindingFile(new FileWithFindings(
                Redactor.Redact(path), findings.Count, first.MaskedPan, first.Line, first.ByteOffset, first.Confidence)
            {
                FirstEntry = findings.FirstEntry is { } entry ? Redactor.Redact(entry) : null,
            });
        }

        if (outcome.IsOpenedArchive)
        {
            result.ArchivesOpened += 1 + outcome.NestedArchives;
            result.ArchiveEntriesScanned += outcome.ArchiveEntries;
            result.PdfsOpened += outcome.PdfsInside;
            result.PdfPagesScanned += outcome.PdfPages;
        }

        if (outcome.IsPdf)
        {
            result.PdfsOpened++;
            result.PdfPagesScanned += outcome.PdfPages;
            result.ArchivesOpened += outcome.NestedArchives; // ZIPs attached to the PDF
            result.ArchiveEntriesScanned += outcome.ArchiveEntries;
        }

        if (outcome.PdfNotLocked)
        {
            log.Write($"PDF {path} not opened: Windows wouldn't lock memory for it (scanned raw, listed as a container).");
        }

        if (outcome.NestedNotLocked > 0)
        {
            log.Write($"{outcome.NestedNotLocked} archive(s), PDF(s) or PDF part(s) inside {path} not opened: Windows wouldn't lock memory for them (listed as containers).");
        }

        result.BytesScanned += outcome.Bytes;
        switch (outcome.Outcome)
        {
            case FileOutcome.Scanned:
                result.FilesScanned++;
                if (outcome.IsContainer)
                {
                    // Listed in the report, but counted separately: a known gap, not a scan problem.
                    report.WriteNotScanned(path, NotScannedReason.Container);
                    result.Containers++;
                }

                break;
            case FileOutcome.NotScanned:
                RecordNotScanned(path, outcome.Reason, runMode, report, result);
                break;
            default:
                RecordError(path, outcome.Error!, report, log, result);
                break;
        }
    }

    private static void RecordNotScanned(string path, NotScannedReason reason, RunMode runMode, ReportWriter report, ScanResult result)
    {
        // A standard-user scan skips files the user can't read without recording them (limited scan).
        if (reason == NotScannedReason.AccessDenied && runMode == RunMode.StandardUser)
        {
            return;
        }

        report.WriteNotScanned(path, reason);
        result.NotScanned++;
    }

    private static void RecordError(string path, Exception error, ReportWriter report, ScanLog log, ScanResult result)
    {
        log.Write($"Unexpected error scanning {path}: {error}");
        report.WriteScanError(path, error, log.FileName);
        result.ScanErrors++;
    }

    private static void TryLog(ScanLog log, string message)
    {
        try
        {
            log.Write(message);
        }
        catch (IOException)
        {
            // best effort
        }
    }
}
