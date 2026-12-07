using System.Runtime.InteropServices;

namespace Cardsift.Scanning;

/// <summary>
/// Keeps a buffer in RAM so Windows never writes it to the page file (<c>pagefile.sys</c>), where card data
/// could stay on disk after cardsift exits. Used for the read buffer, which holds raw file contents.
/// </summary>
/// <remarks>
/// Windows only lets a process lock as much memory as its minimum working set allows, so the minimum is raised
/// by the buffer size first. Standard users can do this. If Windows refuses, the buffer works as before and
/// the log says so. This doesn't cover hibernation (<c>hiberfil.sys</c> saves all of RAM) or the Windows file
/// cache, which holds the files cardsift reads like it does for any program.
/// </remarks>
internal static class MemoryLock
{
    // Room for the pages the buffer may straddle and for the locking bookkeeping itself.
    private const int Slack = 64 * 1024;

    /// <summary>Locks a pinned buffer in RAM. Returns false if Windows refuses.</summary>
    public static bool TryLock(byte[] pinnedBuffer)
    {
        IntPtr process = NativeMethods.GetCurrentProcessHandle();
        nuint size = (nuint)pinnedBuffer.Length;
        if (!NativeMethods.GetProcessWorkingSetSize(process, out nuint min, out nuint max)
            || !NativeMethods.SetProcessWorkingSetSize(process, min + size + Slack, Math.Max(max, min + size + Slack) + size + Slack))
        {
            return false;
        }

        return NativeMethods.VirtualLock(Marshal.UnsafeAddrOfPinnedArrayElement(pinnedBuffer, 0), size);
    }

    /// <summary>Undoes <see cref="TryLock"/>. Returns false if the buffer wasn't locked.</summary>
    public static bool Unlock(byte[] pinnedBuffer) =>
        NativeMethods.VirtualUnlock(Marshal.UnsafeAddrOfPinnedArrayElement(pinnedBuffer, 0), (nuint)pinnedBuffer.Length);
}

internal static partial class NativeMethods
{
    [LibraryImport("kernel32.dll", EntryPoint = "GetCurrentProcess")]
    internal static partial IntPtr GetCurrentProcessHandle();

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool GetProcessWorkingSetSize(IntPtr process, out nuint minimum, out nuint maximum);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool SetProcessWorkingSetSize(IntPtr process, nuint minimum, nuint maximum);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool VirtualLock(IntPtr address, nuint size);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool VirtualUnlock(IntPtr address, nuint size);
}
