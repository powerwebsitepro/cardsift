using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;

namespace Cardsift.Scanning.Tests;

[Collection(BackupRightsTestGroup.Name)] // turns on backup rights for the process
public class ScannerTests
{
    private static ScanResult Run(TempFolder t, IReadOnlyList<string>? exclusions = null,
        RunMode mode = RunMode.StandardUser, string? target = null, int threads = 1, Func<string, Stream>? open = null,
        CancellationToken cancellation = default) =>
        Scanner.Run(new ScanOptions
        {
            ScanThreads = threads,
            OpenFileOverride = open,
            Targets = [target ?? t.Data],
            Exclusions = exclusions ?? [],
            BackgroundMode = false,
            OutputRoot = t.Output,
            RunMode = mode,
            BackupRightsOverride = false, // an elevated test run would otherwise read the files the tests deny
        }, null, cancellation);

    private static List<JsonElement> Records(ScanResult r) =>
        File.ReadAllLines(r.ReportPath).Select(l => JsonElement.Parse(l)).ToList();

    private static List<JsonElement> OfType(List<JsonElement> records, string type) =>
        records.Where(r => r.GetProperty("type").GetString() == type).ToList();

    [Fact]
    public void Clean_folder_is_complete_with_exit_code_0()
    {
        using var t = new TempFolder();
        t.Write("a.txt", "nothing to see 1234567890123");
        ScanResult r = Run(t);
        Assert.Equal(ScanStatus.Complete, r.Status);
        Assert.Equal(0, r.ExitCode);
        Assert.Equal(1, r.FilesScanned);
        List<JsonElement> records = Records(r);
        Assert.Equal("scan", records[0].GetProperty("type").GetString());
        Assert.Equal("standard_user", records[0].GetProperty("run_mode").GetString());
        Assert.Contains(records[0].GetProperty("last_access_updates").GetString(), new[] { "enabled", "disabled", "unknown" });
        Assert.Equal("summary", records[^1].GetProperty("type").GetString());
        Assert.Equal("complete", records[^1].GetProperty("status").GetString());
        Assert.True(records[^1].GetProperty("limited_scan").GetBoolean());
    }

    [Fact]
    public void Finds_card_data_in_text_utf16_binary_and_tracks()
    {
        using var t = new TempFolder();
        t.Write("a.txt", $"line one\npaid {TestCards.Visa}\n");
        t.Write("u16.txt", $"x {TestCards.Amex}", Encoding.Unicode);
        t.WriteBytes("blob.bin", [0, 1, 2, 3, .. Encoding.ASCII.GetBytes($" {TestCards.Mastercard} ")]);
        t.Write(@"sub\deep\t.log", $";{TestCards.Jcb}=2512101?");
        ScanResult r = Run(t);

        Assert.Equal(1, r.ExitCode);
        Assert.Equal(4, r.Findings);
        List<JsonElement> findings = OfType(Records(r), "finding");
        Assert.Equal(4, findings.Count);

        JsonElement text = findings.Single(f => f.GetProperty("path").GetString()!.EndsWith("a.txt", StringComparison.Ordinal));
        Assert.Equal("pan", text.GetProperty("kind").GetString());
        Assert.Equal("411111******1111", text.GetProperty("masked").GetString());
        Assert.Equal("visa", text.GetProperty("brand").GetString());
        Assert.Equal(2, text.GetProperty("line").GetInt64());
        Assert.False(text.TryGetProperty("offset", out _));
        Assert.Equal("test", text.GetProperty("level").GetString()); // 4111 1111 1111 1111 is a published test number

        JsonElement wide = findings.Single(f => f.GetProperty("encoding").GetString() == "utf-16le");
        Assert.Equal("378282*****0005", wide.GetProperty("masked").GetString());

        JsonElement binary = findings.Single(f => f.GetProperty("path").GetString()!.EndsWith("blob.bin", StringComparison.Ordinal));
        Assert.Equal(5, binary.GetProperty("offset").GetInt64());
        Assert.False(binary.TryGetProperty("line", out _));

        Assert.Single(findings, f => f.GetProperty("kind").GetString() == "track2");
    }

    [Fact]
    public void Several_threads_write_the_same_report_as_one()
    {
        using var t = new TempFolder();
        for (int i = 0; i < 60; i++)
        {
            string card = TestCards.All[i % TestCards.All.Length];
            t.Write(Path.Join($"d{i % 7}", $"f{i:D3}.txt"), i % 3 == 0 ? $"line\npaid {card} and {card}\n" : "nothing here 2025-01-01");
        }

        t.WriteBytes(@"d1\pic.png", [0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 0]);
        t.WriteBytes(@"d2\doc.pdf", Encoding.ASCII.GetBytes($"%PDF-1.7 {TestCards.Visa}"));

        ScanResult one = Run(t, threads: 1);
        ScanResult four = Run(t, threads: 4);

        static IEnumerable<string> Body(ScanResult r) =>
            Records(r).Where(x => x.GetProperty("type").GetString() is not ("scan" or "summary")).Select(x => x.GetRawText());

        Assert.Equal(Body(one), Body(four));
        Assert.Equal(one.Findings, four.Findings);
        Assert.Equal(one.FilesScanned, four.FilesScanned);
        Assert.Equal(one.FilesWithFindings, four.FilesWithFindings);
        Assert.Equal(one.Containers, four.Containers);
        Assert.Equal(one.ImagesSkipped, four.ImagesSkipped);
        Assert.Equal(one.BytesScanned, four.BytesScanned);
        Assert.Equal(one.FindingFiles, four.FindingFiles);
        Assert.Equal(ScanStatus.Complete, four.Status);
    }

    [Fact]
    public void Several_threads_record_a_failing_file_and_go_on()
    {
        using var t = new TempFolder();
        for (int i = 0; i < 20; i++)
        {
            t.Write($"f{i:D2}.txt", i == 5 ? $"paid {TestCards.Visa}" : "nothing");
        }

        ScanResult r = Run(t, threads: 3, open: path =>
            path.EndsWith("f10.txt", StringComparison.Ordinal) ? throw new InvalidOperationException("boom") : File.OpenRead(path));

        Assert.Equal(ScanStatus.Incomplete, r.Status);
        Assert.Equal(1, r.ScanErrors);
        Assert.Equal(19, r.FilesScanned);
        Assert.Equal(1, r.Findings);
    }

    [Fact]
    public void Files_with_more_findings_than_a_worker_holds_are_reported_whole_and_in_order()
    {
        using var t = new TempFolder();
        int perFile = (FileScanWorkers.FindingsHeld * 3) + 7;
        string many = string.Concat(Enumerable.Repeat($"{TestCards.GeneratedVisa}\n", perFile));
        for (int i = 0; i < 6; i++)
        {
            t.Write($"f{i}.txt", many);
        }

        ScanResult r = Run(t, threads: 3);

        Assert.Equal(ScanStatus.Complete, r.Status);
        Assert.Equal(6L * perFile, r.Findings);
        List<string> paths = [.. OfType(Records(r), "finding").Select(f => Path.GetFileName(f.GetProperty("path").GetString()!))];
        Assert.Equal(Enumerable.Range(0, 6).SelectMany(i => Enumerable.Repeat($"f{i}.txt", perFile)), paths);
        List<long> lines = [.. OfType(Records(r), "finding").Take(perFile).Select(f => f.GetProperty("line").GetInt64())];
        Assert.Equal(Enumerable.Range(1, perFile).Select(i => (long)i), lines);
    }

    [Fact]
    public async Task Many_files_with_many_findings_never_hang_the_scan()
    {
        // Every worker can be waiting for the scan's thread to take its findings while more files wait to be read:
        // handing out the next file must never keep the scan's thread from taking them.
        using var t = new TempFolder();
        int perFile = FileScanWorkers.FindingsHeld + 100;
        string many = string.Concat(Enumerable.Repeat($"{TestCards.GeneratedVisa}\n", perFile));
        for (int i = 0; i < 30; i++)
        {
            t.Write($"f{i:D2}.txt", many);
        }

        Task<ScanResult> scan = Task.Run(() => Run(t, threads: 2));
        Assert.Same(scan, await Task.WhenAny(scan, Task.Delay(TimeSpan.FromSeconds(60))));
        ScanResult r = await scan;
        Assert.Equal(ScanStatus.Complete, r.Status);
        Assert.Equal(30L * perFile, r.Findings);
    }

    [Theory]
    [InlineData(null, false, 4)]
    [InlineData(1, false, 1)]
    [InlineData(3, false, 3)]
    [InlineData(99, false, 16)]
    [InlineData(-5, false, 1)]
    public void Thread_count_is_logged(int? requested, bool background, int expected)
    {
        using var t = new TempFolder();
        t.Write("a.txt", "nothing");
        ScanResult r = Scanner.Run(new ScanOptions
        {
            Targets = [t.Data],
            BackgroundMode = background,
            OutputRoot = t.Output,
            RunMode = RunMode.StandardUser,
            BackupRightsOverride = false,
            ScanThreads = requested,
        }, null, CancellationToken.None);

        Assert.Equal(1, r.FilesScanned);
        Assert.Contains($"Scanning threads {expected}.", File.ReadAllText(r.LogPath), StringComparison.Ordinal);
    }

    [Fact]
    public void Several_threads_stop_when_cancelled()
    {
        using var t = new TempFolder();
        for (int i = 0; i < 50; i++)
        {
            t.Write($"f{i:D2}.txt", "nothing");
        }

        using var cts = new CancellationTokenSource();
        int opened = 0;
        ScanResult r = Run(t, threads: 4, cancellation: cts.Token, open: path =>
        {
            if (Interlocked.Increment(ref opened) == 10)
            {
                cts.Cancel();
            }

            return File.OpenRead(path);
        });

        Assert.Equal(ScanStatus.Interrupted, r.Status);
        Assert.True(r.FilesScanned < 50);
        Assert.Equal("summary", Records(r)[^1].GetProperty("type").GetString());
    }

    [Fact]
    public void No_full_card_number_in_report_or_log()
    {
        using var t = new TempFolder();
        foreach (string pan in TestCards.All)
        {
            t.Write($"{pan}.txt", $"{pan} ;{pan}=2512101? %B{pan}^DOE/J^2512101?");
        }

        ScanResult r = Run(t);
        Assert.Equal(12, r.Findings);
        string everything = File.ReadAllText(r.ReportPath) + File.ReadAllText(r.LogPath);
        foreach (string pan in TestCards.All)
        {
            Assert.DoesNotContain(pan, everything, StringComparison.Ordinal);
        }

        // File names that are card numbers are masked in the report too.
        Assert.Contains("411111******1111.txt", everything, StringComparison.Ordinal);
    }

    [Fact]
    public void Exclusions_are_skipped_and_recorded()
    {
        using var t = new TempFolder();
        t.Write("keep.txt", TestCards.Visa);
        t.Write(@"skip\x.txt", TestCards.Amex);
        string skip = Path.Join(t.Data, "skip");
        ScanResult r = Run(t, exclusions: [skip]);
        Assert.Equal(1, r.Findings);
        List<JsonElement> records = Records(r);
        string[] exclusions = [.. records[0].GetProperty("exclusions").EnumerateArray().Select(e => e.GetString()!)];
        Assert.Contains(skip, exclusions);
        Assert.Contains(t.Output, exclusions); // cardsift's own folder is always excluded
    }

    [Fact]
    public void Own_output_folder_is_never_scanned()
    {
        using var t = new TempFolder();
        Directory.CreateDirectory(t.Output);
        File.WriteAllText(Path.Join(t.Output, "planted.txt"), TestCards.Visa);
        ScanResult r = Run(t, target: t.Root);
        Assert.Equal(0, r.Findings);
    }

    [Fact]
    public void Own_program_file_is_skipped_and_recorded_last()
    {
        using var t = new TempFolder();
        string program = t.Write("cardsift (1).exe", TestCards.Visa); // its test card list, under a browser's download name
        t.Write("other.exe", TestCards.Amex);
        string skip = Path.Join(t.Data, "skip");
        ScanResult r = Scanner.Run(new ScanOptions
        {
            Targets = [t.Data],
            Exclusions = [skip],
            BackgroundMode = false,
            OutputRoot = t.Output,
            ProgramFile = program,
            RunMode = RunMode.StandardUser,
            BackupRightsOverride = false,
        }, null, default);

        List<JsonElement> records = Records(r);
        Assert.Equal(1, r.Findings);
        Assert.EndsWith("other.exe", OfType(records, "finding").Single().GetProperty("path").GetString(), StringComparison.Ordinal);
        Assert.Equal([skip, t.Output, program], records[0].GetProperty("exclusions").EnumerateArray().Select(e => e.GetString()));
    }

    [Fact]
    public void Each_scan_writes_a_new_report()
    {
        using var t = new TempFolder();
        t.Write("a.txt", "x");
        ScanResult first = Run(t);
        ScanResult second = Run(t);
        Assert.NotEqual(first.ReportPath, second.ReportPath);
        Assert.True(File.Exists(first.ReportPath));
        Assert.EndsWith(".jsonl", first.ReportPath, StringComparison.Ordinal);
        Assert.Equal(Path.Join(t.Output, "reports"), Path.GetDirectoryName(first.ReportPath));
        Assert.Equal(Path.Join(t.Output, "logs"), Path.GetDirectoryName(first.LogPath));
    }

    [Fact]
    public void Locked_file_is_listed_and_scan_is_still_complete()
    {
        using var t = new TempFolder();
        string locked = t.Write("locked.txt", "x");
        t.Write("ok.txt", "y");
        ScanResult r;
        using (new FileStream(locked, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            r = Run(t);
        }

        // Windows keeps some files locked all the time (pagefile.sys, registry files), so a locked file
        // is listed but doesn't make the scan incomplete.
        Assert.Equal(ScanStatus.Complete, r.Status);
        Assert.Equal(0, r.ExitCode);
        Assert.Equal(1, r.NotScanned);
        JsonElement ns = Assert.Single(OfType(Records(r), "not_scanned"));
        Assert.Equal("locked", ns.GetProperty("reason").GetString());
        Assert.Equal(locked, ns.GetProperty("path").GetString());
    }

    [Fact]
    public void Pdf_without_pages_is_scanned_raw_and_not_listed()
    {
        // Opened, but there are no pages: the raw pass still finds the number. See PdfTests for the rest.
        using var t = new TempFolder();
        t.WriteBytes("a.pdf", [.. "%PDF-1.4\n"u8, .. Encoding.ASCII.GetBytes($"({TestCards.Visa}) Tj")]);
        ScanResult r = Run(t);
        Assert.Equal(1, r.Findings);
        Assert.Empty(OfType(Records(r), "not_scanned"));
        Assert.Equal(1, r.PdfsOpened);
        Assert.Equal(0, r.Containers);
        Assert.Equal(1, r.ExitCode);
    }

    [Fact]
    public void Containers_are_counted_separately_and_dont_make_the_scan_incomplete()
    {
        using var t = new TempFolder();
        t.WriteBytes("a.7z", [0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C, 1, 2, 3]);
        t.WriteBytes("b.rar", [.. "Rar!\u001A\u0007"u8, 0]);
        ScanResult r = Run(t);
        Assert.Equal(ScanStatus.Complete, r.Status);
        Assert.Equal(0, r.ExitCode);
        Assert.Equal(2, r.Containers);
        Assert.Equal(0, r.NotScanned);
        List<JsonElement> records = Records(r);
        Assert.Equal(2, records[^1].GetProperty("containers").GetInt64());
        Assert.Equal(0, records[^1].GetProperty("not_scanned").GetInt64());
        Assert.Equal(2, OfType(records, "not_scanned").Count);
    }

    [Fact]
    public void Junctions_are_not_followed()
    {
        using var t = new TempFolder();
        t.Write(@"real\a.txt", TestCards.Visa);
        string junction = Path.Join(t.Data, "link");
        string target = Path.Join(t.Data, "real");
        using (Process p = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{junction}\" \"{target}\"")
        { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true })!)
        {
            p.WaitForExit();
            Assert.Equal(0, p.ExitCode);
        }

        ScanResult r = Run(t);
        Assert.Equal(1, r.Findings);
        Assert.Equal(1, r.LinksSkipped);
        Assert.Equal(1, Records(r)[^1].GetProperty("links_skipped").GetInt64());
    }

    [Fact]
    public void Cancelled_scan_writes_interrupted_summary()
    {
        using var t = new TempFolder();
        t.Write("a.txt", TestCards.Visa);
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        ScanResult r = Run(t, cancellation: cts.Token);
        Assert.Equal(ScanStatus.Interrupted, r.Status);
        Assert.Equal(2, r.ExitCode);
        Assert.Equal("interrupted", Records(r)[^1].GetProperty("status").GetString());
    }

    [Fact]
    public void Output_folder_is_readable_only_by_current_user()
    {
        using var t = new TempFolder();
        t.Write("a.txt", "x");
        ScanResult r = Run(t);
        using WindowsIdentity me = WindowsIdentity.GetCurrent();
        foreach (string path in new[] { r.ReportPath, r.LogPath })
        {
            AuthorizationRuleCollection rules = new FileInfo(path).GetAccessControl()
                .GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier));
            Assert.NotEmpty(rules);
            Assert.All(rules.Cast<FileSystemAccessRule>(), rule => Assert.Equal(me.User, rule.IdentityReference));
        }
    }

    [Fact]
    public void Administrator_scan_is_not_limited()
    {
        using var t = new TempFolder();
        t.Write("a.txt", "x");
        ScanResult r = Run(t, mode: RunMode.Administrator);
        List<JsonElement> records = Records(r);
        Assert.Equal("administrator", records[0].GetProperty("run_mode").GetString());
        Assert.False(records[^1].GetProperty("limited_scan").GetBoolean());
    }

    [Fact]
    public void Run_mode_is_detected_when_the_caller_sets_none()
    {
        using var t = new TempFolder();
        t.Write("a.txt", "x");
        ScanResult r = Scanner.Run(new ScanOptions
        {
            Targets = [t.Data],
            BackgroundMode = false,
            OutputRoot = t.Output,
            BackupRightsOverride = false,
        }, null, CancellationToken.None);

        Assert.Equal(Environment.IsPrivilegedProcess ? RunMode.Administrator : RunMode.StandardUser, r.RunMode);
    }

    [Fact]
    public void File_name_with_invalid_utf16_does_not_break_the_report()
    {
        // Windows allows unpaired surrogates in file names; the report replaces them with U+FFFD.
        using var t = new TempFolder();
        t.Write("bad\uD800name.txt", TestCards.Visa);
        t.Write("good.txt", TestCards.Amex);
        ScanResult r = Run(t);
        Assert.Equal(ScanStatus.Complete, r.Status);
        Assert.Equal(2, r.Findings);
        List<JsonElement> findings = OfType(Records(r), "finding");
        Assert.Contains(findings, f => f.GetProperty("path").GetString()!.EndsWith("bad�name.txt", StringComparison.Ordinal));
    }

    private static void DenyRead(string path)
    {
        using WindowsIdentity me = WindowsIdentity.GetCurrent();
        var info = new FileInfo(path);
        FileSecurity security = info.GetAccessControl();
        security.AddAccessRule(new FileSystemAccessRule(me.User!, FileSystemRights.ReadData, AccessControlType.Deny));
        info.SetAccessControl(security);
    }

    private static void AllowRead(string path)
    {
        using WindowsIdentity me = WindowsIdentity.GetCurrent();
        var info = new FileInfo(path);
        FileSecurity security = info.GetAccessControl();
        security.RemoveAccessRule(new FileSystemAccessRule(me.User!, FileSystemRights.ReadData, AccessControlType.Deny));
        info.SetAccessControl(security);
    }

    [Fact]
    public void Access_denied_is_silent_for_standard_user()
    {
        using var t = new TempFolder();
        string denied = t.Write("denied.txt", TestCards.Visa);
        DenyRead(denied);
        try
        {
            ScanResult r = Run(t, mode: RunMode.StandardUser);
            Assert.Equal(ScanStatus.Complete, r.Status);
            Assert.Equal(0, r.ExitCode);
            Assert.Empty(OfType(Records(r), "not_scanned"));
        }
        finally
        {
            AllowRead(denied);
        }
    }

    [Fact]
    public void Access_denied_is_listed_for_administrator()
    {
        using var t = new TempFolder();
        string denied = t.Write("denied.txt", TestCards.Visa);
        DenyRead(denied);
        try
        {
            ScanResult r = Run(t, mode: RunMode.Administrator);
            Assert.Equal(ScanStatus.Complete, r.Status);
            Assert.Equal(0, r.ExitCode);
            Assert.Equal(1, r.NotScanned);
            JsonElement ns = Assert.Single(OfType(Records(r), "not_scanned"));
            Assert.Equal("access_denied", ns.GetProperty("reason").GetString());
        }
        finally
        {
            AllowRead(denied);
        }
    }

    [Fact]
    public void Unexpected_error_is_a_scan_error_and_makes_the_scan_incomplete()
    {
        using var t = new TempFolder();
        string bad = t.Write("bad.txt", "x");
        t.Write("ok.txt", "y");
        ScanResult r = Scanner.Run(new ScanOptions
        {
            Targets = [t.Data],
            BackgroundMode = false,
            OutputRoot = t.Output,
            RunMode = RunMode.StandardUser,
            OpenFileOverride = path => path == bad ? throw new InvalidOperationException("boom") : File.OpenRead(path),
        }, null, CancellationToken.None);

        Assert.Equal(ScanStatus.Incomplete, r.Status);
        Assert.Equal(2, r.ExitCode);
        Assert.Equal(1, r.ScanErrors);
        Assert.Equal(1, r.FilesScanned);
        Assert.Equal(bad, Assert.Single(OfType(Records(r), "scan_error")).GetProperty("path").GetString());
    }

    [Fact]
    public void Skipped_files_and_folders_never_make_the_scan_incomplete()
    {
        // Locked, gone and unreadable files are all expected on a real disk.
        using var t = new TempFolder();
        string locked = t.Write("locked.txt", "x");
        string gone = t.Write("gone.txt", "x");
        string unreadable = t.Write("unreadable.txt", "x");
        ScanResult r = Scanner.Run(new ScanOptions
        {
            Targets = [t.Data],
            BackgroundMode = false,
            OutputRoot = t.Output,
            RunMode = RunMode.Administrator,
            OpenFileOverride = path =>
                path == locked ? throw new IOException("locked", unchecked((int)0x80070020))
                : path == gone ? throw new FileNotFoundException("gone")
                : path == unreadable ? throw new IOException("device error")
                : File.OpenRead(path),
        }, null, CancellationToken.None);

        Assert.Equal(ScanStatus.Complete, r.Status);
        Assert.Equal(0, r.ExitCode);
        Assert.Equal(3, r.NotScanned);
        Assert.Equal(
            ["disappeared", "locked", "read_error"],
            OfType(Records(r), "not_scanned").Select(n => n.GetProperty("reason").GetString()).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void Cloud_only_placeholder_is_not_opened()
    {
        // The Offline attribute is one of the markers cloud providers set on files that aren't downloaded.
        using var t = new TempFolder();
        string placeholder = t.Write("cloud.txt", TestCards.Visa);
        File.SetAttributes(placeholder, FileAttributes.Offline);
        ScanResult r = Run(t);
        Assert.Equal(0, r.Findings);
        JsonElement ns = Assert.Single(OfType(Records(r), "not_scanned"));
        Assert.Equal("cloud_only", ns.GetProperty("reason").GetString());
    }

    [Fact]
    public void A_single_file_can_be_excluded()
    {
        using var t = new TempFolder();
        string skip = t.Write("skip.txt", TestCards.Visa);
        t.Write("keep.txt", TestCards.Amex);
        ScanResult r = Run(t, exclusions: [skip]);
        Assert.Equal(1, r.Findings);
        Assert.Equal(1, r.FilesScanned);
    }

    [Fact]
    public void Single_file_target_is_scanned()
    {
        using var t = new TempFolder();
        string file = t.Write("a.txt", TestCards.Visa);
        t.Write("b.txt", TestCards.Amex);
        ScanResult r = Run(t, target: file);
        Assert.Equal(1, r.FilesScanned);
        Assert.Equal(1, r.Findings);
    }
}
