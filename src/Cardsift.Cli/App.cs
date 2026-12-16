using System.Globalization;
using Cardsift.Detection;
using Cardsift.Scanning;

namespace Cardsift.Cli;

/// <summary>The command-line program, separated from <c>Main</c> so tests can run it.</summary>
internal static class App
{
    public static int Run(IReadOnlyList<string> args, TextWriter output, TextWriter error, CancellationToken cancellation,
        string? outputRoot = null, RunMode? runMode = null, bool showProgress = true, bool pauseKey = false)
    {
        (CliOptions cli, string? parseError) = CliOptions.Parse(args);
        if (parseError is not null)
        {
            error.WriteLine(Redactor.Redact(parseError));
            error.WriteLine("Run cardsift --help for usage.");
            return ExitCodes.Error;
        }

        if (cli.Help)
        {
            output.WriteLine(CliOptions.Usage);
            return ExitCodes.Clean;
        }

        if (cli.Version)
        {
            output.WriteLine($"cardsift {Scanner.Version}");
            return ExitCodes.Clean;
        }

        List<string> targets = cli.Targets.Count > 0 ? cli.Targets : [PathRules.SupportedRoot];
        foreach (string target in targets)
        {
            if (PathRules.ValidateTarget(target) is { } problem)
            {
                error.WriteLine(Redactor.Redact(problem));
                return ExitCodes.Error;
            }
        }

        using var pause = new ScanPause();
        var options = new ScanOptions
        {
            Pause = pause,
            Targets = targets,
            Exclusions = cli.Exclusions,
            BackgroundMode = !cli.Fast,
            ScanThreads = cli.Threads,
            OutputRoot = outputRoot ?? ScanOptions.DefaultOutputRoot,
            ProgramFile = ScanOptions.RunningProgram,
            RunModeOverride = runMode,
        };

        output.WriteLine($"cardsift {Scanner.Version}");
        output.WriteLine($"Scan started:     {ProgressText.FormatTime(DateTimeOffset.Now)}");
        RunMode mode = runMode ?? NativeMethods.CurrentRunMode();
        if (mode == RunMode.StandardUser)
        {
            output.WriteLine("Limited scan: running as a standard user, so files you can't read are skipped.");
            output.WriteLine("Run as administrator for a full scan.");
        }

        var progress = new ConsoleProgress(output);
        if (pauseKey)
        {
            output.WriteLine("Press P to pause, Ctrl+C to stop.");
        }

        ScanResult result;
        using var scanDone = new CancellationTokenSource();
        Thread? keys = pauseKey ? StartPauseKey(pause, progress, scanDone.Token) : null;
        try
        {
            result = Scanner.Run(options, showProgress ? progress : null, cancellation);
        }
        catch (ScanSetupException ex)
        {
            error.WriteLine(Redactor.Redact(ex.Message));
            return ExitCodes.Error;
        }
        finally
        {
            scanDone.Cancel();
            keys?.Join();
            progress.Clear();
        }

        WriteSummary(output, result);
        return result.ExitCode;
    }

    /// <summary>Reads keys while the scan runs: P pauses or resumes. Other keys are ignored.</summary>
    private static Thread StartPauseKey(ScanPause pause, ConsoleProgress progress, CancellationToken scanDone)
    {
        var thread = new Thread(() =>
        {
            while (!scanDone.IsCancellationRequested)
            {
                if (Console.KeyAvailable)
                {
                    HandleKey(Console.ReadKey(intercept: true).Key, pause, progress);
                }
                else
                {
                    scanDone.WaitHandle.WaitOne(100);
                }
            }
        })
        {
            IsBackground = true,
            Name = "cardsift pause key",
        };
        thread.Start();
        return thread;
    }

    internal static void HandleKey(ConsoleKey key, ScanPause pause, ConsoleProgress progress)
    {
        if (key == ConsoleKey.P)
        {
            progress.SetPaused(pause.Toggle());
        }
    }

    private static void WriteSummary(TextWriter output, ScanResult r)
    {
        CultureInfo c = CultureInfo.InvariantCulture;
        string status = r.Status switch
        {
            ScanStatus.Complete => "Scan complete.",
            ScanStatus.Incomplete => "Scan finished, but some files had errors.",
            ScanStatus.Interrupted => "Scan interrupted.",
            _ => "Scan failed. See the log for details.",
        };

        output.WriteLine(status);
        output.WriteLine($"  Started:          {ProgressText.FormatTime(r.Started)}");
        output.WriteLine($"  Finished:         {ProgressText.FormatTime(r.Finished)} (took {ProgressText.FormatDuration(r.Finished - r.Started)}{Paused(r.PausedTime)})");
        output.WriteLine(r.RunMode == RunMode.Administrator
            ? "  Run as:           administrator"
            : "  Run as:           standard user (limited scan: files you can't read were skipped)");
        output.WriteLine(string.Format(c, "  Files scanned:    {0:N0} ({1}{2})", r.FilesScanned, FormatBytes(r.BytesScanned), Speed(r)));
        if (r.ArchivesOpened > 0)
        {
            output.WriteLine(string.Format(c, "  Archives:         {0:N0} opened ({1:N0} files inside scanned)", r.ArchivesOpened, r.ArchiveEntriesScanned));
        }

        if (r.PdfsOpened > 0)
        {
            output.WriteLine(string.Format(c, "  PDFs:             {0:N0} opened ({1:N0} {2} scanned)", r.PdfsOpened, r.PdfPagesScanned,
                r.PdfPagesScanned == 1 ? "page" : "pages"));
        }

        output.WriteLine(r.Findings == 0
            ? "  Card data found:  0"
            : string.Format(c, "  Card data found:  {0:N0} in {1:N0} {2} ({3})", r.Findings, r.FilesWithFindings,
                r.FilesWithFindings == 1 ? "file" : "files", Levels(r)));
        foreach (FileWithFindings f in r.FindingFiles)
        {
            output.WriteLine("    " + FindingLine(f));
        }

        if (r.FilesWithFindings > r.FindingFiles.Count)
        {
            output.WriteLine(string.Format(c, "    ...and {0:N0} more files: see the report", r.FilesWithFindings - r.FindingFiles.Count));
        }

        output.WriteLine(string.Format(c, "  Skipped:          {0:N0} (locked, access denied, ...: listed in the report)", r.NotScanned));
        output.WriteLine(string.Format(c, "  Containers:       {0:N0} (7z, RAR, ...: files inside not opened)", r.Containers));
        output.WriteLine(string.Format(c, "  Images:           {0:N0} (JPEG, PNG, ...: not scanned)", r.ImagesSkipped));
        output.WriteLine(string.Format(c, "  Videos:           {0:N0} (MP4, MOV, ...: not scanned)", r.VideosSkipped));
        output.WriteLine(string.Format(c, "  Audio:            {0:N0} (MP3, WAV, ...: not scanned)", r.AudioSkipped));
        output.WriteLine(string.Format(c, "  Fonts:            {0:N0} (TTF, OTF, ...: not scanned)", r.FontsSkipped));
        output.WriteLine(string.Format(c, "  Errors:           {0:N0}", r.ScanErrors));
        output.WriteLine($"  Report:           {Redactor.Redact(r.ReportPath)}");
        if (r.ScanErrors > 0 || r.Status == ScanStatus.Failed)
        {
            output.WriteLine($"  Log:              {Redactor.Redact(r.LogPath)}");
        }
    }

    /// <summary>
    /// "C:\path\file.csv: 2 (first: 411111******1111, line 14)", or for a ZIP "C:\backup.zip &gt; docs/orders.csv: ...",
    /// naming the entry of the first finding. Masked numbers only.
    /// </summary>
    internal static string FindingLine(FileWithFindings f)
    {
        CultureInfo c = CultureInfo.InvariantCulture;
        string where = f.FirstLine is long line
            ? string.Format(c, "line {0:N0}", line)
            : string.Format(c, "offset {0:N0}", f.FirstOffset);
        string level = f.Level switch
        {
            Confidence.Low => "low confidence, ",
            Confidence.Test => "test numbers, ",
            _ => "",
        };
        string path = f.FirstEntry is { } entry ? $"{f.RedactedPath} > {entry}" : f.RedactedPath;
        return string.Format(c, "{0}: {1:N0} ({2}first: {3}, {4})", path, f.Count, level, f.FirstMasked, where);
    }

    /// <summary>"12 high confidence, 4,100 low, 1,448 test numbers", leaving out levels with none.</summary>
    internal static string Levels(ScanResult r)
    {
        CultureInfo c = CultureInfo.InvariantCulture;
        var parts = new List<string>();
        if (r.HighConfidenceFindings > 0)
        {
            parts.Add(string.Format(c, "{0:N0} high confidence", r.HighConfidenceFindings));
        }

        if (r.LowConfidenceFindings > 0)
        {
            parts.Add(string.Format(c, "{0:N0} low", r.LowConfidenceFindings));
        }

        if (r.TestNumberFindings > 0)
        {
            parts.Add(string.Format(c, "{0:N0} test {1}", r.TestNumberFindings, r.TestNumberFindings == 1 ? "number" : "numbers"));
        }

        return string.Join(", ", parts);
    }

    /// <summary>" at 37.2 MB/s", the average speed while not paused; empty when the scan took under a second.</summary>
    internal static string Speed(ScanResult r) =>
        r.BytesPerSecond > 0 ? $" at {FormatBytes((long)r.BytesPerSecond)}/s" : "";

    /// <summary>", paused 12 min" when the scan was paused for at least a second, otherwise empty.</summary>
    internal static string Paused(TimeSpan paused) =>
        paused >= TimeSpan.FromSeconds(1) ? $", paused {ProgressText.FormatDuration(paused)}" : "";

    internal static string FormatBytes(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double value = bytes;
        int unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return string.Format(CultureInfo.InvariantCulture, unit == 0 ? "{0:0} {1}" : "{0:0.0} {1}", value, units[unit]);
    }
}
