using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;

namespace Cardsift.Scanning.Tests;

[Collection(BackupRightsTestGroup.Name)] // turns on backup rights for the process
public class BackupRightsTests
{
    [Theory]
    [InlineData(2u, "disappeared")]
    [InlineData(3u, "disappeared")]
    [InlineData(5u, "access_denied")]
    [InlineData(206u, "path_error")]
    [InlineData(32u, "locked")] // sharing violation
    [InlineData(33u, "locked")] // lock violation
    [InlineData(1117u, "read_error")] // device I/O error
    public void Windows_errors_map_like_a_normal_open(uint error, string expected)
    {
        Assert.Equal(expected, NotScannedReasonNames.Classify(BackupRights.ToException(error, @"C:\x.txt"))?.ToReportName());
    }

    [Theory]
    [InlineData(@"C:\a\b.txt", @"\\?\C:\a\b.txt")]
    [InlineData(@"\\?\C:\a.txt", @"\\?\C:\a.txt")]
    [InlineData(@"relative.txt", @"relative.txt")]
    [InlineData(@"C:\", @"\\?\C:\")]
    [InlineData(@"C:x.txt", @"C:x.txt")] // relative to the current folder on C:
    [InlineData(@"ab\c", @"ab\c")]
    public void Full_paths_get_the_long_path_prefix(string path, string expected)
    {
        Assert.Equal(expected, BackupRights.ToExtendedPath(path));
    }

    [Fact]
    public void Backup_open_reads_files_and_reports_missing_and_locked_ones()
    {
        using var t = new TempFolder();
        string path = t.Write("a.txt", "hello");
        using (Stream s = BackupRights.Open(path))
        using (var reader = new StreamReader(s))
        {
            Assert.Equal("hello", reader.ReadToEnd());
        }

        Assert.Equal(NotScannedReason.Disappeared,
            NotScannedReasonNames.Classify(Assert.ThrowsAny<IOException>(() => BackupRights.Open(Path.Join(t.Data, "missing.txt")))));

        using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Equal(NotScannedReason.Locked,
                NotScannedReasonNames.Classify(Assert.ThrowsAny<IOException>(() => BackupRights.Open(path))));
        }
    }

    [Fact]
    public void Turning_backup_rights_on_or_off_lasts_only_until_disposed()
    {
        // Folder listing honors backup rights, so a folder that denies listing shows whether they are on.
        using var t = new TempFolder();
        string locked = Path.Join(t.Data, "locked");
        Directory.CreateDirectory(locked);
        using WindowsIdentity me = WindowsIdentity.GetCurrent();
        var info = new DirectoryInfo(locked);
        DirectorySecurity security = info.GetAccessControl();
        var deny = new FileSystemAccessRule(me.User!, FileSystemRights.ListDirectory, AccessControlType.Deny);
        security.AddAccessRule(deny);
        info.SetAccessControl(security);
        bool CanList()
        {
            try
            {
                _ = Directory.GetFileSystemEntries(locked);
                return true;
            }
            catch (UnauthorizedAccessException)
            {
                return false;
            }
        }

        try
        {
            using (BackupRights.TryDisable())
            {
                Assert.False(CanList());
                using (BackupRights? on = BackupRights.TryEnable())
                {
                    // Granted only to an elevated process (as on the CI runner).
                    Assert.Equal(on is not null, CanList());
                    if (on is not null)
                    {
                        using (BackupRights.TryDisable())
                        {
                            Assert.False(CanList());
                        }

                        Assert.True(CanList()); // back on
                    }
                }

                Assert.False(CanList()); // back off
            }
        }
        finally
        {
            security.RemoveAccessRule(deny);
            info.SetAccessControl(security);
        }
    }

    [Fact]
    public void Administrator_scan_reads_denied_files_when_backup_rights_are_available()
    {
        // Backup rights exist only in an elevated process (as on the CI runner). Elsewhere the scan falls
        // back to a normal open and the denied file is listed instead; both outcomes are checked.
        using var t = new TempFolder();
        string denied = t.Write("denied.txt", TestCards.Visa);
        using WindowsIdentity me = WindowsIdentity.GetCurrent();
        var info = new FileInfo(denied);
        FileSecurity security = info.GetAccessControl();
        var deny = new FileSystemAccessRule(me.User!, FileSystemRights.ReadData, AccessControlType.Deny);
        security.AddAccessRule(deny);
        info.SetAccessControl(security);
        try
        {
            ScanResult r = Scanner.Run(new ScanOptions
            {
                Targets = [t.Data],
                BackgroundMode = false,
                OutputRoot = t.Output,
                RunModeOverride = RunMode.Administrator,
                BackupRightsOverride = true,
            }, null, CancellationToken.None);

            List<JsonElement> records = [.. File.ReadAllLines(r.ReportPath).Select(l => JsonElement.Parse(l))];
            if (records[0].GetProperty("backup_rights").GetBoolean())
            {
                Assert.Equal(1, r.Findings);
                Assert.Equal(0, r.NotScanned);
            }
            else
            {
                Assert.Equal(0, r.Findings);
                Assert.Equal(1, r.NotScanned);
            }
        }
        finally
        {
            security.RemoveAccessRule(deny);
            info.SetAccessControl(security);
        }
    }

    [Fact]
    public void Scan_record_says_whether_backup_rights_were_used()
    {
        using var t = new TempFolder();
        t.Write("a.txt", "x");
        ScanResult r = Scanner.Run(new ScanOptions
        {
            Targets = [t.Data],
            BackgroundMode = false,
            OutputRoot = t.Output,
            RunModeOverride = RunMode.StandardUser,
        }, null, CancellationToken.None);

        JsonElement scan = JsonElement.Parse(File.ReadLines(r.ReportPath).First());
        Assert.False(scan.GetProperty("backup_rights").GetBoolean()); // never tried for a standard-user scan
    }
}
