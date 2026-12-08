using System.Net.Sockets;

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

    // Binding a Unix domain socket creates its file (reparse tag AF_UNIX). .NET deletes the file when the
    // socket closes, so keep the socket until the test ends.
    private static Socket Listen(string path)
    {
        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        socket.Bind(new UnixDomainSocketEndPoint(path));
        return socket;
    }

    [Fact]
    public void Unix_domain_sockets_are_not_scanned_with_reason_socket()
    {
        using var t = new TempFolder();
        string socket = Path.Join(t.Data, "service.sock");
        using Socket listener = Listen(socket);
        t.Write("a.txt", TestCards.Visa);
        Assert.Equal(NativeMethods.ReparseTagAfUnix, NativeMethods.ReparseTag(socket));

        WalkItem item = Assert.Single(FileWalker.Walk([t.Data], []), i => i.Path == socket);
        Assert.Equal(WalkItemKind.NotScanned, item.Kind);
        Assert.Equal(NotScannedReason.Socket, item.Reason);
        Assert.Equal("socket", NotScannedReason.Socket.ToReportName());

        ScanResult r = Scanner.Run(new ScanOptions
        {
            Targets = [t.Data],
            BackgroundMode = false,
            OutputRoot = t.Output,
            RunModeOverride = RunMode.StandardUser,
            BackupRightsOverride = false,
        }, null, CancellationToken.None);
        Assert.Equal(ScanStatus.Complete, r.Status);
        Assert.Equal(1, r.Findings);
        string report = File.ReadAllText(r.ReportPath);
        Assert.Contains("\"reason\":\"socket\"", report, StringComparison.Ordinal);
        Assert.DoesNotContain("read_error", report, StringComparison.Ordinal);
    }

    [Fact]
    public void A_socket_given_as_a_target_is_not_scanned_with_reason_socket()
    {
        using var t = new TempFolder();
        string socket = Path.Join(t.Data, "s.sock");
        using Socket listener = Listen(socket);
        WalkItem item = Assert.Single(FileWalker.Walk([socket], []));
        Assert.Equal(NotScannedReason.Socket, item.Reason);
    }

    [Fact]
    public void Folder_listing_gives_the_tag_without_opening_the_file()
    {
        using var t = new TempFolder();
        string socket = Path.Join(t.Data, "s.sock");
        using Socket listener = Listen(socket);
        Assert.Equal(NativeMethods.ReparseTagAfUnix, NativeMethods.ReparseTagFromListing(socket));
        Assert.Equal(0u, NativeMethods.ReparseTagFromListing(t.Write("a.txt", "x")));
        Assert.Equal(0u, NativeMethods.ReparseTagFromListing(t.Data));
        Assert.Null(NativeMethods.ReparseTagFromListing(Path.Join(t.Data, "missing.txt")));
    }
}
