namespace Cardsift.Scanning.Tests;

public class ReparsePointTests
{
    private static readonly string WindowsApps =
        Path.Join(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WindowsApps");

    // App execution aliases exist on most Windows 10/11 PCs (winget.exe, python.exe, ...), but not on every
    // machine, so the tests that need one pass without checking anything when there is none.
    private static string? FindAlias() =>
        Directory.Exists(WindowsApps)
            ? Directory.EnumerateFiles(WindowsApps, "*.exe")
                .FirstOrDefault(p => NativeMethods.ReparseTag(p) == NativeMethods.ReparseTagAppExecLink)
            : null;

    [Fact]
    public void Plain_file_has_no_reparse_tag()
    {
        using var t = new TempFolder();
        Assert.Equal(0u, NativeMethods.ReparseTag(t.Write("a.txt", "x")));
    }

    [Fact]
    public void Missing_file_has_no_readable_tag()
    {
        Assert.Null(NativeMethods.ReparseTag(Path.Join(Path.GetTempPath(), Guid.NewGuid().ToString("N"))));
    }

    [Fact]
    public void App_execution_aliases_are_skipped_as_links_not_read_errors()
    {
        if (FindAlias() is null)
        {
            return; // no alias on this machine
        }

        List<WalkItem> items = [.. FileWalker.Walk([WindowsApps], [])];
        IEnumerable<WalkItem> aliases = items.Where(i => NativeMethods.ReparseTag(i.Path) == NativeMethods.ReparseTagAppExecLink);
        Assert.NotEmpty(aliases);
        Assert.All(aliases, i => Assert.Equal(WalkItemKind.LinkSkipped, i.Kind));
    }

    [Fact]
    public void Scanning_the_aliases_folder_reports_no_read_errors()
    {
        if (FindAlias() is null)
        {
            return;
        }

        using var t = new TempFolder();
        ScanResult r = Scanner.Run(new ScanOptions
        {
            Targets = [WindowsApps],
            BackgroundMode = false,
            OutputRoot = t.Output,
            RunModeOverride = RunMode.StandardUser,
            BackupRightsOverride = false,
        }, null, CancellationToken.None);

        Assert.Equal(ScanStatus.Complete, r.Status);
        Assert.True(r.LinksSkipped > 0);
        Assert.DoesNotContain("read_error", File.ReadAllText(r.ReportPath), StringComparison.Ordinal);
    }
}
