using System.Runtime.InteropServices;
using System.Security.Principal;

namespace Cardsift.Scanning;

internal static partial class NativeMethods
{
    private const uint ProcessModeBackgroundBegin = 0x00100000;

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetPriorityClass(IntPtr process, uint priorityClass);

    [LibraryImport("kernel32.dll")]
    private static partial IntPtr GetCurrentProcess();

    /// <summary>
    /// Puts the process in background mode: low CPU, I/O and memory priority, so the computer stays usable.
    /// </summary>
    public static bool EnterBackgroundMode() => SetPriorityClass(GetCurrentProcess(), ProcessModeBackgroundBegin);

    /// <summary>True when the process runs with an elevated administrator token.</summary>
    public static RunMode CurrentRunMode()
    {
        using WindowsIdentity identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator)
            ? RunMode.Administrator
            : RunMode.StandardUser;
    }
}
