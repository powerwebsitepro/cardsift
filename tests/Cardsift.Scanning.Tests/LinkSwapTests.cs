using System.Diagnostics;
using Cardsift.Detection;

namespace Cardsift.Scanning.Tests;

/// <summary>
/// Folders replaced with junctions while cardsift runs: by another user during a scan, or set up in advance in
/// the output folder. Junctions need no special rights, so any user can make one in a folder they can write to.
/// </summary>
public class LinkSwapTests
{
    private static void Junction(string link, string target)
    {
        using Process p = Process.Start(new ProcessStartInfo("cmd.exe", ["/c", "mklink", "/J", link, target])
        {
            RedirectStandardOutput = true,
            UseShellExecute = false,
        })!;
        p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        Assert.True(p.ExitCode == 0 && Directory.Exists(link), $"Couldn't create the junction {link}.");
    }

    private static ScanResult Scan(TempFolder t, params string[] targets) => Scanner.Run(new ScanOptions
    {
        Targets = targets,
        BackgroundMode = false,
        OutputRoot = t.Output,
        RunModeOverride = RunMode.StandardUser,
        BackupRightsOverride = false,
    }, null, CancellationToken.None);

    [Fact]
    public void A_folder_replaced_with_a_junction_after_listing_is_not_listed()
    {
        using var t = new TempFolder();
        // Both folders are listed with their parent; "b" is opened first (depth first, last listed first).
        string sub = Path.GetDirectoryName(t.Write(@"a\inner.txt", "nothing"))!;
        t.Write(@"b\trigger.txt", "nothing");
        string elsewhere = Path.Join(t.Root, "elsewhere");
        Directory.CreateDirectory(elsewhere);
        File.WriteAllText(Path.Join(elsewhere, "secret.txt"), TestCards.Visa);

        var items = new List<WalkItem>();
        foreach (WalkItem item in FileWalker.Walk([t.Data], []))
        {
            items.Add(item);
            if (item.Path.EndsWith("trigger.txt", StringComparison.Ordinal))
            {
                // "a" is listed by now but not yet opened: swap it for a junction.
                Directory.Delete(sub, recursive: true);
                Junction(sub, elsewhere);
            }
        }

        WalkItem swapped = Assert.Single(items, i => i.Path == sub);
        Assert.Equal(WalkItemKind.NotScanned, swapped.Kind);
        Assert.Equal(NotScannedReason.Redirected, swapped.Reason);
        Assert.DoesNotContain(items, i => i.Path.Contains("secret", StringComparison.Ordinal));
    }

    public static TheoryData<string> Openers => ["normal", "backup"];

    [Theory]
    [MemberData(nameof(Openers))]
    public void A_file_reached_through_a_junction_is_not_read(string opener)
    {
        using var t = new TempFolder();
        string real = t.Write(@"real\card.txt", TestCards.GeneratedVisa);
        string link = Path.Join(t.Data, "link");
        Junction(link, Path.GetDirectoryName(real)!);
        string throughLink = Path.Join(link, "card.txt");
        using FileScanner scanner = opener == "backup" ? new FileScanner(BackupRights.Open) : new FileScanner();

        var findings = new List<Finding>();
        FileScanResult redirected = scanner.Scan(throughLink, findings.Add, CancellationToken.None, finalPath: throughLink);
        Assert.Equal(FileOutcome.NotScanned, redirected.Outcome);
        Assert.Equal(NotScannedReason.Redirected, redirected.Reason);
        Assert.Empty(findings);

        FileScanResult direct = scanner.Scan(real, findings.Add, CancellationToken.None, finalPath: real);
        Assert.Equal(FileOutcome.Scanned, direct.Outcome);
        Assert.Single(findings);
    }

    [Fact]
    public void Real_paths_differing_only_in_case_match()
    {
        using var t = new TempFolder();
        string path = t.Write("Card.txt", TestCards.GeneratedVisa);
        using var scanner = new FileScanner();
        var findings = new List<Finding>();
        FileScanResult r = scanner.Scan(path, findings.Add, CancellationToken.None, finalPath: path.ToUpperInvariant());
        Assert.Equal(FileOutcome.Scanned, r.Outcome);
        Assert.Single(findings);
    }

    [Fact]
    public void A_target_given_as_a_junction_is_scanned_with_everything_under_it()
    {
        using var t = new TempFolder();
        string real = Path.GetDirectoryName(t.Write(@"real\a.txt", TestCards.GeneratedVisa))!;
        t.Write(@"real\sub\b.txt", TestCards.GeneratedMastercard);
        string link = Path.Join(t.Root, "link");
        Junction(link, real);

        ScanResult r = Scan(t, link);
        Assert.Equal(ScanStatus.Complete, r.Status);
        Assert.Equal(2, r.Findings);
        Assert.DoesNotContain("redirected", File.ReadAllText(r.ReportPath), StringComparison.Ordinal);
    }

    [Fact]
    public void A_scan_lists_redirected_files_in_the_report()
    {
        using var t = new TempFolder();
        string inner = t.Write(@"sub\inner.txt", "nothing");
        string elsewhere = Path.Join(t.Root, "elsewhere");
        Directory.CreateDirectory(elsewhere);
        File.WriteAllText(Path.Join(elsewhere, "inner.txt"), TestCards.GeneratedVisa);

        // Swap "sub" while its file waits to be opened: as if another user did it during the scan.
        string sub = Path.GetDirectoryName(inner)!;
        ScanResult r = Scanner.Run(new ScanOptions
        {
            Targets = [t.Data],
            BackgroundMode = false,
            OutputRoot = t.Output,
            RunModeOverride = RunMode.StandardUser,
            BackupRightsOverride = false,
            OpenFileOverride = path =>
            {
                Directory.Delete(sub, recursive: true);
                Junction(sub, elsewhere);
                return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            },
        }, null, CancellationToken.None);

        Assert.Equal(ScanStatus.Complete, r.Status);
        Assert.Equal(0, r.Findings);
        Assert.Equal(1, r.NotScanned);
        Assert.Contains("\"reason\":\"redirected\"", File.ReadAllText(r.ReportPath), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("")]
    [InlineData("reports")]
    [InlineData("logs")]
    public void An_output_folder_that_is_a_junction_is_refused(string sub)
    {
        using var t = new TempFolder();
        string elsewhere = Path.Join(t.Root, "elsewhere");
        Directory.CreateDirectory(elsewhere);
        string folder = Path.Join(t.Output, sub);
        Directory.CreateDirectory(Path.GetDirectoryName(folder.TrimEnd('\\'))!);
        Junction(folder.TrimEnd('\\'), elsewhere);
        t.Write("a.txt", TestCards.GeneratedVisa);

        ScanSetupException ex = Assert.Throws<ScanSetupException>(() => Scan(t, t.Data));
        Assert.Contains("is a link to another folder", ex.Message, StringComparison.Ordinal);
        Assert.Empty(Directory.EnumerateFileSystemEntries(elsewhere, "*", SearchOption.AllDirectories));
    }

    [Theory]
    [InlineData(@"C:\Data\a.txt", @"C:\Data", @"C:\Data", @"C:\Data\a.txt")]
    [InlineData(@"C:\Data\a.txt", @"C:\Data", @"C:\Real", @"C:\Real\a.txt")]
    [InlineData(@"C:\Data", @"C:\Data", @"C:\Real", @"C:\Real")]
    [InlineData(@"C:\Alias\a.txt", @"C:\Alias", @"C:\", @"C:\a.txt")]
    [InlineData(@"C:\a.txt", @"C:\", @"C:\", @"C:\a.txt")]
    public void Expected_real_paths_start_from_the_targets_real_path(string path, string root, string rootFinal, string expected)
    {
        Assert.Equal(expected, PathCheck.Expected(path, root, rootFinal));
    }

    [Theory]
    [InlineData(@"\\?\C:\Data\a.txt", @"C:\Data\a.txt")]
    [InlineData(@"\\?\UNC\server\share\a.txt", @"\\server\share\a.txt")]
    [InlineData(@"C:\a.txt", @"C:\a.txt")]
    public void Real_paths_lose_the_long_path_prefix(string path, string expected)
    {
        Assert.Equal(expected, PathCheck.WithoutPrefix(path));
    }

    [Fact]
    public void The_real_path_of_a_drive_root_is_the_drive_root()
    {
        Assert.Equal(@"C:\", PathCheck.FinalPathOf(@"C:\"));
    }
}
