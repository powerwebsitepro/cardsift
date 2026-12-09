using System.Security.AccessControl;
using System.Security.Principal;

namespace Cardsift.Scanning.Tests;

public class FileWalkerTests
{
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
            List<WalkItem> items = [.. FileWalker.Walk([t.Data], [])];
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
}
