using System.Security;
using Microsoft.Win32;

namespace Cardsift.Scanning;

/// <summary>
/// Whether Windows updates a file's last-accessed time when it is read (the setting shown by
/// <c>fsutil behavior query disablelastaccess</c>). cardsift never changes file times itself; the report
/// records this so a reviewer knows whether last-accessed times after the scan can be trusted.
/// </summary>
internal static class LastAccessUpdates
{
    private const string KeyPath = @"SYSTEM\CurrentControlSet\Control\FileSystem";
    private const string ValueName = "NtfsDisableLastAccessUpdate";

    /// <summary>Reads the setting: <c>enabled</c>, <c>disabled</c> or <c>unknown</c>. Needs no administrator rights.</summary>
    public static string Read()
    {
        try
        {
            using RegistryKey? key = Registry.LocalMachine.OpenSubKey(KeyPath);
            return Describe(key?.GetValue(ValueName));
        }
        catch (Exception ex) when (ex is SecurityException or IOException or UnauthorizedAccessException)
        {
            return "unknown";
        }
    }

    /// <summary>
    /// 0 and 1 are user managed, 2 and 3 system managed (Windows decides at boot from the volume size); newer
    /// Windows also sets the 0x80000000 bit. In every case the lowest bit means "updates disabled".
    /// </summary>
    internal static string Describe(object? value) => value is int v
        ? ((v & 1) == 1 ? "disabled" : "enabled")
        : "unknown";
}
