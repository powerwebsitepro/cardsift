using System.Globalization;
using Cardsift.Detection;
using Cardsift.Scanning;

namespace Cardsift.Cli;

/// <summary>The command-line program, separated from <c>Main</c> so tests can run it.</summary>
internal static class App
{
    public static int Run(IReadOnlyList<string> args, TextWriter output, TextWriter error, CancellationToken cancellation,
        string? outputRoot = null, RunMode? runMode = null, bool showProgress = true)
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

        var options = new ScanOptions
        {
            Targets = targets,
            Exclusions = cli.Exclusions,
            BackgroundMode = !cli.Fast,
            OutputRoot = outputRoot ?? ScanOptions.DefaultOutputRoot,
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
        ScanResult result;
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
            progress.Clear();
        }

        WriteSummary(output, result);
        return result.ExitCode;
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
        output.WriteLine($"  Finished:         {ProgressText.FormatTime(r.Finished)} (took {ProgressText.FormatDuration(r.Finished - r.Started)})");
        output.WriteLine(string.Format(c, "  Files scanned:    {0:N0} ({1})", r.FilesScanned, FormatBytes(r.BytesScanned)));
        output.WriteLine(string.Format(c, "  Card data found:  {0:N0}", r.Findings));
        output.WriteLine(string.Format(c, "  Skipped:          {0:N0} (locked, access denied, ...: listed in the report)", r.NotScanned));
        output.WriteLine(string.Format(c, "  Containers:       {0:N0} (ZIP, DOCX, PDF, ...: files inside not opened)", r.Containers));
        output.WriteLine(string.Format(c, "  Errors:           {0:N0}", r.ScanErrors));
        output.WriteLine($"  Report:           {Redactor.Redact(r.ReportPath)}");
        if (r.ScanErrors > 0 || r.Status == ScanStatus.Failed)
        {
            output.WriteLine($"  Log:              {Redactor.Redact(r.LogPath)}");
        }
    }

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
