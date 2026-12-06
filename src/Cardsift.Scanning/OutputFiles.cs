using System.Globalization;
using System.Security.AccessControl;
using System.Security.Principal;

namespace Cardsift.Scanning;

/// <summary>Creates the cardsift folders and the per-scan report and log files, readable only by the current user.</summary>
internal static class OutputFiles
{
    public static (FileStream Report, FileStream Log) Create(string root, DateTimeOffset started)
    {
        CreatePrivateDirectory(root);
        string reports = Path.Combine(root, "reports");
        string logs = Path.Combine(root, "logs");
        CreatePrivateDirectory(reports);
        CreatePrivateDirectory(logs);

        string stamp = started.ToLocalTime().ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        for (int attempt = 1; ; attempt++)
        {
            string name = attempt == 1 ? $"cardsift-{stamp}" : $"cardsift-{stamp}-{attempt}";
            string reportPath = Path.Combine(reports, name + ".jsonl");
            string logPath = Path.Combine(logs, name + ".log");
            if (File.Exists(reportPath) || File.Exists(logPath))
            {
                continue; // never overwrite an earlier scan
            }

            FileStream report = CreateNew(reportPath);
            try
            {
                return (report, CreateNew(logPath));
            }
            catch
            {
                report.Dispose();
                throw;
            }
        }
    }

    private static FileStream CreateNew(string path) =>
        new(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 4096, FileOptions.None);

    /// <summary>Creates the folder if needed and sets an ACL that gives only the current user access.</summary>
    internal static void CreatePrivateDirectory(string path)
    {
        using WindowsIdentity identity = WindowsIdentity.GetCurrent();
        SecurityIdentifier user = identity.User ?? throw new InvalidOperationException("No user SID for the current process.");

        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(
            user,
            FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            PropagationFlags.None,
            AccessControlType.Allow));

        var directory = new DirectoryInfo(path);
        if (directory.Exists)
        {
            directory.SetAccessControl(security);
        }
        else
        {
            directory.Create(security);
        }
    }
}
