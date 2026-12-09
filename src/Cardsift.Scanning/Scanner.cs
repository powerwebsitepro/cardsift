using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using Cardsift.Detection;

namespace Cardsift.Scanning;

/// <summary>Receives progress while a scan runs.</summary>
public interface IScanProgress
{
    /// <summary>Called before each file is read. The path is already redacted.</summary>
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
    /// <summary>cardsift version, for example <c>0.1.0-beta.1</c>.</summary>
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
        string[] exclusions = [.. options.Exclusions.Select(PathRules.Normalize).Append(outputRoot).Distinct(StringComparer.OrdinalIgnoreCase)];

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
        using var fileScanner = options.OpenFileOverride is { } open ? new FileScanner(open)
            : backupRights is not null ? new FileScanner(BackupRights.Open)
            : new FileScanner();

        // Only needed for the console's "time left"; counting lists folders but never reads files.
        ScanPause? pause = options.Pause;
        using SizeEstimate? estimate = progress is null ? null : SizeEstimate.Start(targets, exclusions, cancellation, pause);
        var clock = Stopwatch.StartNew();
        long bytesDone = 0;

        try
        {
            bool background = options.BackgroundMode && NativeMethods.EnterBackgroundMode();
            log.Write($"Crash dumps: heap left out {heapLeftOut}; read buffer excluded {fileScanner.ExcludedFromCrashDumps}. Page file: read buffer locked in RAM {fileScanner.LockedInMemory}. Idle sleep held off {awake.Active}");
            if (CrashDumps.DotNetDumpSetting() is { } dumpVariable)
            {
                log.Write($"Warning: {dumpVariable}=1 turns on .NET crash dumps; a crash could write file contents to disk.");
            }

            string lastAccess = LastAccessUpdates.Read();
            log.Write($"cardsift {Version} started; run mode {runMode}; background mode {background}; backup rights {backupRights is not null}; last-access updates {lastAccess}");
            report.WriteScan(Version, started, runMode, targets, exclusions, background, backupRights is not null, lastAccess);

            foreach (WalkItem item in FileWalker.Walk(targets, exclusions))
            {
                cancellation.ThrowIfCancellationRequested();
                pause?.WaitWhilePaused(cancellation);
                switch (item.Kind)
                {
                    case WalkItemKind.LinkSkipped:
                        result.LinksSkipped++;
                        break;
                    case WalkItemKind.NotScanned:
                        RecordNotScanned(item.Path, item.Reason, runMode, report, result);
                        break;
                    case WalkItemKind.Error:
                        RecordError(item.Path, item.Error!, report, log, result);
                        break;
                    default:
                        ScanProgress state = progress is null ? default
                            : new ScanProgress(bytesDone, estimate?.Total, clock.Elapsed - (pause?.PausedTime ?? TimeSpan.Zero));
                        ScanFile(item.Path, item.FinalPath, fileScanner, details, report, log, result, runMode, progress, state, pause, cancellation);
                        bytesDone += item.Length;
                        break;
                }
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

        try
        {
            result.Finished = DateTimeOffset.Now;
            result.PausedTime = pause?.PausedTime ?? TimeSpan.Zero;
            report.WriteSummary(result.Finished, result);
            log.Write($"Finished: {result.Status}; files {result.FilesScanned}; findings {result.Findings}; not scanned {result.NotScanned}; errors {result.ScanErrors}; images skipped {result.ImagesSkipped}; videos skipped {result.VideosSkipped}; audio skipped {result.AudioSkipped}; fonts skipped {result.FontsSkipped}; paused {(long)result.PausedTime.TotalSeconds} s; active {(long)result.ActiveTime.TotalSeconds} s; {(result.BytesPerSecond / (1024 * 1024)).ToString("0.0", CultureInfo.InvariantCulture)} MB/s");
        }
        catch (IOException ex)
        {
            result.Status = ScanStatus.Failed;
            TryLog(log, $"Couldn't write the summary: {ex}");
        }

        return result;
    }

    private static void ScanFile(string path, string? finalPath, FileScanner scanner, FileDetailsReader detailsReader, ReportWriter report,
        ScanLog log, ScanResult result, RunMode runMode, IScanProgress? progress, ScanProgress state, ScanPause? pause,
        CancellationToken cancellation)
    {
        progress?.CurrentFile(Redactor.Redact(path), state);
        FileDetails? details = null; // read once, only for files with findings
        long count = 0;
        Finding? first = null;
        FileScanResult outcome = scanner.Scan(path, f =>
        {
            details ??= detailsReader.Read(path);
            report.WriteFinding(path, f, details.Value);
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

            count++;
            if (first is null || f.Confidence < first.Confidence)
            {
                first = f; // the first finding at the best level seen so far
            }
        }, cancellation, pause, finalPath);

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

        if (first is not null)
        {
            result.FilesWithFindings++;
            result.AddFindingFile(new FileWithFindings(
                Redactor.Redact(path), count, first.MaskedPan, first.Line, first.ByteOffset, first.Confidence));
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
