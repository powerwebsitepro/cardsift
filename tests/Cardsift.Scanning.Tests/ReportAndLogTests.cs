using System.Globalization;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Cardsift.Detection;

namespace Cardsift.Scanning.Tests;

/// <summary>Checks the exact report fields, log lines and per-file results that the console and auditors rely on.</summary>
[Collection(BackupRightsTestGroup.Name)] // turns on backup rights for the process
public class ReportAndLogTests
{
    private static ScanResult Run(TempFolder t, IReadOnlyList<string>? exclusions = null, IScanProgress? progress = null,
        bool backupRights = false, CancellationToken cancellation = default) =>
        Scanner.Run(new ScanOptions
        {
            Targets = [t.Data],
            Exclusions = exclusions ?? [],
            BackgroundMode = false,
            OutputRoot = t.Output,
            RunModeOverride = RunMode.StandardUser,
            BackupRightsOverride = backupRights,
        }, progress, cancellation);

    private static List<JsonElement> Records(ScanResult r) =>
        File.ReadAllLines(r.ReportPath).Select(l => JsonElement.Parse(l)).ToList();

    [Fact]
    public void Report_has_every_scan_and_summary_field()
    {
        using var t = new TempFolder();
        string a = t.Write("a.txt", $"{TestCards.Visa}\n{TestCards.Amex}\n");
        string b = t.Write("b.txt", "clean");
        ScanResult r = Run(t);
        long bytes = new FileInfo(a).Length + new FileInfo(b).Length;

        List<JsonElement> records = Records(r);
        JsonElement scan = records[0];
        Assert.Equal("cardsift", scan.GetProperty("tool").GetString());
        Assert.Equal(Scanner.Version, scan.GetProperty("version").GetString());
        Assert.Equal([t.Data], scan.GetProperty("targets").EnumerateArray().Select(e => e.GetString()));
        Assert.False(scan.GetProperty("background_mode").GetBoolean());
        Assert.False(scan.GetProperty("backup_rights").GetBoolean());
        AssertLocalTime(scan.GetProperty("started").GetString()!);

        JsonElement summary = records[^1];
        AssertLocalTime(summary.GetProperty("ended").GetString()!);
        Assert.Equal(2, summary.GetProperty("files_scanned").GetInt64());
        Assert.Equal(bytes, summary.GetProperty("bytes_scanned").GetInt64());
        Assert.Equal(bytes, r.BytesScanned);
        Assert.Equal(2, summary.GetProperty("findings").GetInt64());
        Assert.Equal(0, summary.GetProperty("scan_errors").GetInt64());
    }

    private static void AssertLocalTime(string value)
    {
        // Local time with its UTC offset, e.g. 2026-12-06T21:40:12-05:00.
        var parsed = DateTimeOffset.Parse(value, CultureInfo.InvariantCulture);
        Assert.Equal(TimeZoneInfo.Local.GetUtcOffset(parsed), parsed.Offset);
        Assert.Matches(@"[+-]\d\d:\d\d$", value);
    }

    [Fact]
    public void Version_is_a_real_version()
    {
        Assert.Matches(@"^\d+\.\d+\.\d+(-[0-9A-Za-z.]+)?$", Scanner.Version);
        Assert.NotEqual("0.0.0", Scanner.Version);
    }

    [Fact]
    public void Exclusions_keep_their_order_with_the_output_folder_last()
    {
        using var t = new TempFolder();
        string x = Path.Join(t.Data, "x");
        string y = Path.Join(t.Data, "y");
        ScanResult r = Run(t, exclusions: [x, y]);
        Assert.Equal([x, y, t.Output], Records(r)[0].GetProperty("exclusions").EnumerateArray().Select(e => e.GetString()));
    }

    [Fact]
    public void Files_with_findings_record_count_and_first_finding()
    {
        using var t = new TempFolder();
        t.Write("a.txt", $"header\n{TestCards.Visa}\n{TestCards.Amex}\n{TestCards.Visa}\n");
        t.Write("b.txt", "clean");
        ScanResult r = Run(t);

        Assert.Equal(3, r.Findings);
        Assert.Equal(1, r.FilesWithFindings);
        FileWithFindings f = Assert.Single(r.FindingFiles);
        Assert.EndsWith(@"\a.txt", f.RedactedPath, StringComparison.Ordinal);
        Assert.Equal(3, f.Count);
        Assert.Equal("411111******1111", f.FirstMasked);
        Assert.Equal(2, f.FirstLine);
    }

    [Fact]
    public void Findings_get_levels_and_high_confidence_files_are_listed_first()
    {
        using var t = new TempFolder();
        t.Write("a-test.txt", $"{TestCards.Visa}\n{TestCards.Amex}\n");                     // found first: test numbers
        t.WriteBytes("b-binary.bin", [0, 1, 2, 0, .. Encoding.ASCII.GetBytes($" {TestCards.GeneratedMastercard} ")]); // low
        t.Write("c-real.txt", $"{TestCards.Visa}\norder {TestCards.GeneratedVisa}\n");     // high, after a test number
        ScanResult r = Run(t);

        Assert.Equal(5, r.Findings);
        Assert.Equal(1, r.HighConfidenceFindings);
        Assert.Equal(1, r.LowConfidenceFindings);
        Assert.Equal(3, r.TestNumberFindings);

        Assert.Equal([Confidence.High, Confidence.Low, Confidence.Test], r.FindingFiles.Select(f => f.Level));
        FileWithFindings real = r.FindingFiles[0];
        Assert.EndsWith("c-real.txt", real.RedactedPath, StringComparison.Ordinal);
        Assert.Equal(2, real.Count);
        Assert.Equal("400012******9017", real.FirstMasked); // the first high-confidence finding, not the test number before it
        Assert.Equal(2, real.FirstLine);

        List<JsonElement> records = Records(r);
        Assert.Equal(["test", "test", "low", "test", "high"],
            records.Where(e => e.GetProperty("type").GetString() == "finding").Select(e => e.GetProperty("level").GetString()));
        Assert.Equal(["test_number", "test_number", "binary", "test_number", ""],
            records.Where(e => e.GetProperty("type").GetString() == "finding")
                .Select(e => string.Join(',', e.GetProperty("evidence").EnumerateArray().Select(v => v.GetString()))));
        JsonElement levels = records[^1].GetProperty("findings_by_level");
        Assert.Equal(1, levels.GetProperty("high").GetInt64());
        Assert.Equal(1, levels.GetProperty("low").GetInt64());
        Assert.Equal(3, levels.GetProperty("test").GetInt64());
    }

    [Fact]
    public void Each_level_keeps_its_own_20_files()
    {
        // 21 files of test numbers found first must not crowd out a high-confidence file found later.
        using var t = new TempFolder();
        for (int i = 0; i < ScanResult.FindingFilesShown + 1; i++)
        {
            t.Write($"a{i:00}.txt", TestCards.Visa);
        }

        t.Write("z-real.txt", TestCards.GeneratedVisa);
        ScanResult r = Run(t);
        Assert.Equal(ScanResult.FindingFilesShown + 2, r.FilesWithFindings);
        Assert.Equal(ScanResult.FindingFilesShown, r.FindingFiles.Count);
        Assert.EndsWith("z-real.txt", r.FindingFiles[0].RedactedPath, StringComparison.Ordinal);
    }

    [Fact]
    public void Clean_scan_lists_no_files_with_findings()
    {
        using var t = new TempFolder();
        t.Write("a.txt", "clean");
        ScanResult r = Run(t);
        Assert.Equal(0, r.FilesWithFindings);
        Assert.Empty(r.FindingFiles);
    }

    [Fact]
    public void At_most_20_files_with_findings_are_kept_but_all_are_counted()
    {
        using var t = new TempFolder();
        for (int i = 0; i < ScanResult.FindingFilesShown + 1; i++)
        {
            t.Write($"f{i:00}.txt", TestCards.Visa);
        }

        ScanResult r = Run(t);
        Assert.Equal(ScanResult.FindingFilesShown + 1, r.FilesWithFindings);
        Assert.Equal(ScanResult.FindingFilesShown, r.FindingFiles.Count);
    }

    [Fact]
    public void Scan_error_names_the_exception_type_and_the_log()
    {
        using var t = new TempFolder();
        string bad = t.Write("bad.txt", "x");
        ScanResult r = Scanner.Run(new ScanOptions
        {
            Targets = [t.Data],
            BackgroundMode = false,
            OutputRoot = t.Output,
            RunModeOverride = RunMode.StandardUser,
            OpenFileOverride = _ => throw new InvalidOperationException("boom"),
        }, null, CancellationToken.None);

        JsonElement error = Records(r).Single(e => e.GetProperty("type").GetString() == "scan_error");
        Assert.Equal(typeof(InvalidOperationException).FullName, error.GetProperty("error").GetString());
        Assert.Equal(Path.GetFileName(r.LogPath), error.GetProperty("log").GetString());
        Assert.Contains($"Unexpected error scanning {bad}", File.ReadAllText(r.LogPath), StringComparison.Ordinal);
    }

    [Fact]
    public void Log_has_timestamped_lines_without_a_byte_order_mark()
    {
        using var t = new TempFolder();
        t.Write("a.txt", "x");
        ScanResult r = Run(t);

        byte[] raw = File.ReadAllBytes(r.LogPath);
        Assert.NotEqual(0xEF, raw[0]);
        string[] lines = Encoding.UTF8.GetString(raw).Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        Assert.All(lines, l => Assert.Matches(@"^\d{4}-\d\d-\d\d \d\d:\d\d:\d\d\.\d{3} [+-]\d\d:\d\d \S", l));
        string log = string.Join('\n', lines);
        Assert.Contains("Crash dumps: heap left out", log, StringComparison.Ordinal);
        Assert.Contains("Idle sleep held off True", log, StringComparison.Ordinal);
        Assert.Contains($"cardsift {Scanner.Version} started; run mode StandardUser; background mode False; backup rights False",
            log, StringComparison.Ordinal);
        Assert.Contains("Finished: Complete; files 1; archives opened 0, entries scanned 0; PDFs opened 0, pages 0; findings 0", log, StringComparison.Ordinal);
        Assert.Matches(@"images skipped 0; videos skipped 0; audio skipped 0; fonts skipped 0; paused 0 s; active \d+ s; \d+\.\d MB/s", log);
    }

    [Fact]
    public void Backup_rights_are_used_when_windows_grants_them()
    {
        // Granted only to an elevated process (as on the CI runner); a normal run checks that nothing is claimed.
        bool granted;
        using (BackupRights? probe = BackupRights.TryEnable())
        {
            granted = probe is not null;
        }

        using var t = new TempFolder();
        t.Write("a.txt", TestCards.Visa);
        ScanResult r = Run(t, backupRights: true);
        Assert.Equal(1, r.Findings);
        Assert.Equal(granted, Records(r)[0].GetProperty("backup_rights").GetBoolean());
        Assert.Contains($"backup rights {granted}", File.ReadAllText(r.LogPath), StringComparison.Ordinal);
    }

    [Fact]
    public void Cancelling_stops_before_the_next_file()
    {
        using var t = new TempFolder();
        t.Write("a.txt", "");
        t.Write("b.txt", "");
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        ScanResult r = Run(t, cancellation: cts.Token);
        Assert.Equal(ScanStatus.Interrupted, r.Status);
        Assert.Equal(0, r.FilesScanned);
        Assert.Contains("Scan interrupted by the user.", File.ReadAllText(r.LogPath), StringComparison.Ordinal);
    }

    [Fact]
    public void Interrupted_scan_writes_its_summary_when_the_log_cant_be_written()
    {
        using var t = new TempFolder();
        t.Write("a.txt", "x");
        using var cts = new CancellationTokenSource();
        using var logLock = new LogLock();
        ScanResult r = Scanner.Run(new ScanOptions
        {
            Targets = [t.Data],
            BackgroundMode = false,
            OutputRoot = t.Output,
            RunModeOverride = RunMode.StandardUser,
            BackupRightsOverride = false,
            OpenFileOverride = path =>
            {
                logLock.Take(Assert.Single(Directory.GetFiles(Path.Join(t.Output, "logs"))));
                cts.Cancel();
                return File.OpenRead(path);
            },
        }, null, cts.Token);

        Assert.Equal(ExitCodes.Error, r.ExitCode); // the log is incomplete, as when the disk is full
        JsonElement summary = Records(r)[^1];
        Assert.Equal("summary", summary.GetProperty("type").GetString());
        Assert.Equal("interrupted", summary.GetProperty("status").GetString());
        Assert.DoesNotContain("Scan interrupted by the user.", logLock.ReadLog(), StringComparison.Ordinal);
    }

    /// <summary>
    /// Stands in for a full disk: locks the log from its current end on, so that every later write to it fails.
    /// </summary>
    private sealed class LogLock : IDisposable
    {
        private FileStream? _log;

        public void Take(string path)
        {
            _log = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            _log.Lock(_log.Length, 1 << 20);
        }

        public string ReadLog()
        {
            Assert.NotNull(_log);
            _log.Position = 0;
            var text = new byte[_log.Length];
            _log.ReadExactly(text);
            return Encoding.UTF8.GetString(text);
        }

        public void Dispose() => _log?.Dispose();
    }

    [Fact]
    public void Progress_gets_each_redacted_path_and_the_bytes_done()
    {
        using var t = new TempFolder();
        t.Write("0.txt", new string('x', 100)); // listed first: digits sort before the card-number name
        t.Write($"{TestCards.Visa}.txt", "y");
        var progress = new Recorder();
        Run(t, progress: progress);

        Assert.Equal(2, progress.Calls.Count);
        Assert.Equal(0, progress.Calls[0].Progress.BytesDone);
        Assert.Equal(100, progress.Calls[1].Progress.BytesDone);
        Assert.All(progress.Calls, c => Assert.DoesNotContain(TestCards.Visa, c.Path, StringComparison.Ordinal));
        Assert.Contains(progress.Calls, c => c.Path.EndsWith("411111******1111.txt", StringComparison.Ordinal));
    }

    private sealed class Recorder : IScanProgress
    {
        public List<(string Path, ScanProgress Progress)> Calls { get; } = [];

        public void CurrentFile(string redactedPath, ScanProgress progress) => Calls.Add((redactedPath, progress));
    }

    [Fact]
    public void Null_options_are_rejected()
    {
        Assert.Throws<ArgumentNullException>(() => Scanner.Run(null!, null, CancellationToken.None));
    }

    [Fact]
    public void Default_options_scan_all_of_c_in_background_mode()
    {
        var o = new ScanOptions();
        Assert.Equal([@"C:\"], o.Targets);
        Assert.True(o.BackgroundMode);
        Assert.Equal(
            Path.Join(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "cardsift"),
            ScanOptions.DefaultOutputRoot);
    }

    [Fact]
    public void Report_writer_flushes_each_record_and_writes_null_for_unknown_details()
    {
        using var t = new TempFolder();
        string file = t.Write("a.txt", TestCards.Visa);
        var findings = new List<Finding>();
        using (var scanner = new FileScanner())
        {
            scanner.Scan(file, findings.Add, CancellationToken.None);
        }

        using var memory = new MemoryStream();
        using var writer = new ReportWriter(new BufferedStream(memory, 4096));
        writer.WriteFinding(file, null, Assert.Single(findings), new FileDetails(null, null, null));
        Assert.True(memory.Length > 0, "each record must reach the file at once, so a crash keeps what was found");

        JsonElement record = JsonElement.Parse(Encoding.UTF8.GetString(memory.ToArray()));
        Assert.Equal(JsonValueKind.Null, record.GetProperty("modified").ValueKind);
        Assert.Equal(JsonValueKind.Null, record.GetProperty("size").ValueKind);
        Assert.Equal(JsonValueKind.Null, record.GetProperty("owner").ValueKind);
    }

    [Fact]
    public void Output_files_never_reuse_an_earlier_name()
    {
        using var t = new TempFolder();
        var started = new DateTimeOffset(2026, 12, 6, 21, 40, 12, TimeZoneInfo.Local.GetUtcOffset(new DateTime(2026, 12, 6)));
        string stamp = "cardsift-20261206-214012";

        // A report left without its log still blocks the name.
        OutputFiles.CreatePrivateDirectory(t.Output);
        OutputFiles.CreatePrivateDirectory(Path.Join(t.Output, "reports"));
        File.WriteAllText(Path.Join(t.Output, "reports", stamp + ".jsonl"), "");

        var names = new List<string>();
        for (int i = 0; i < 2; i++)
        {
            (FileStream report, FileStream log) = OutputFiles.Create(t.Output, started);
            using (report)
            using (log)
            {
                names.Add(Path.GetFileName(report.Name));
                Assert.Equal(Path.GetFileNameWithoutExtension(report.Name) + ".log", Path.GetFileName(log.Name));
            }
        }

        Assert.Equal([stamp + "-2.jsonl", stamp + "-3.jsonl"], names);
    }

    [Fact]
    public void Existing_output_folder_is_made_private()
    {
        using var t = new TempFolder();
        Directory.CreateDirectory(t.Output); // inherits the temp folder's permissions
        (FileStream report, FileStream log) = OutputFiles.Create(t.Output, DateTimeOffset.Now);
        report.Dispose();
        log.Dispose();

        using WindowsIdentity me = WindowsIdentity.GetCurrent();
        foreach (string folder in new[] { t.Output, Path.Join(t.Output, "reports"), Path.Join(t.Output, "logs") })
        {
            DirectorySecurity security = new DirectoryInfo(folder).GetAccessControl();
            Assert.True(security.AreAccessRulesProtected, folder);
            AuthorizationRuleCollection rules = security.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier));
            Assert.All(rules.Cast<FileSystemAccessRule>(), rule => Assert.Equal(me.User, rule.IdentityReference));
        }
    }
}
