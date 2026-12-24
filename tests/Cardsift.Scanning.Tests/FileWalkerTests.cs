using System.Security.AccessControl;
using System.Security.Principal;

namespace Cardsift.Scanning.Tests;

public class FileWalkerTests
{
    [Fact]
    public void Cancellation_and_out_of_memory_are_not_folder_errors()
    {
        // Listing a folder can't be made to throw these on demand, so the filter its catch clauses use is checked
        // directly: these two reach the scan's own handler instead of becoming a not_scanned or scan_error record.
        Assert.False(FileWalker.BelongsToFolder(new OperationCanceledException()));
#pragma warning disable CA2201 // stands in for the runtime running out of memory
        Assert.False(FileWalker.BelongsToFolder(new OutOfMemoryException()));
#pragma warning restore CA2201
    }

    [Theory]
    [InlineData(typeof(UnauthorizedAccessException))]
    [InlineData(typeof(DirectoryNotFoundException))]
    [InlineData(typeof(PathTooLongException))]
    [InlineData(typeof(IOException))]
    [InlineData(typeof(ArgumentException))]
    [InlineData(typeof(InvalidOperationException))]
    public void Other_listing_failures_are_recorded_for_the_folder(Type type)
    {
        Assert.True(FileWalker.BelongsToFolder((Exception)Activator.CreateInstance(type)!));
    }

    [Fact]
    public void A_folder_that_cannot_be_listed_is_reported_as_access_denied_not_skipped_silently()
    {
        using var t = new TempFolder();
        using WindowsIdentity me = WindowsIdentity.GetCurrent();
        var denyListing = new FileSystemAccessRule(me.User!, FileSystemRights.ListDirectory, AccessControlType.Deny);
        string locked = Path.Join(t.Data, "locked");
        Directory.CreateDirectory(locked);
        t.Write("a.txt", "x");
        var info = new DirectoryInfo(locked);
        DirectorySecurity security = info.GetAccessControl();
        security.AddAccessRule(denyListing);
        info.SetAccessControl(security);
        try
        {
            string before = DiagPrivilege();
            List<WalkItem> items = [.. FileWalker.Walk([t.Data], [])];
            string after = DiagPrivilege();
            string diag = $"DIAG pid {Environment.ProcessId} thread {Environment.CurrentManagedThreadId} before [{before}] after [{after}] items [{string.Join("; ", items.Select(i => $"{i.Kind}/{i.Reason}/{Path.GetFileName(i.Path)}"))}]";
            Console.WriteLine(diag);
            Assert.True(items.Any(i => i.Path == locked && i.Kind == WalkItemKind.NotScanned), diag);
            WalkItem denied = Assert.Single(items, i => i.Path == locked);
            Assert.Equal(WalkItemKind.NotScanned, denied.Kind);
            Assert.Equal(NotScannedReason.AccessDenied, denied.Reason);
            Assert.Contains(items, i => i.Kind == WalkItemKind.File && i.Path.EndsWith("a.txt", StringComparison.Ordinal));
        }
        finally
        {
            security.RemoveAccessRule(denyListing);
            info.SetAccessControl(security); // so the temporary folder can be deleted
        }
    }

    private static string DiagPrivilege()
    {
        // TEMPORARY DIAGNOSTIC: a child process starts with a copy of this process's token, privilege states included.
        using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("whoami", "/priv")
        {
            RedirectStandardOutput = true,
            UseShellExecute = false,
        })!;
        string output = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        return string.Join(" | ", output.Split('\n').Where(l => l.Contains("SeBackupPrivilege", StringComparison.Ordinal)).Select(l => string.Join(' ', l.Split(' ', StringSplitOptions.RemoveEmptyEntries))));
    }
}
