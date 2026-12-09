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

    // Reading the working set limits and raising them must happen as one step: two threads doing it at once
    // would both start from the same minimum, raise it by one buffer instead of two, and one lock would fail.
    private static readonly Lock Gate = new();

    /// <summary>
    /// Locks a pinned buffer in RAM. Returns false if Windows refuses. Windows locks whole pages, so the buffer should
    /// have its pages to itself: unlocking a buffer also unlocks any page it shares with another locked buffer.
    /// </summary>
    public static bool TryLock(ArraySegment<byte> pinnedBuffer)
    {
        IntPtr process = NativeMethods.GetCurrentProcessHandle();
        nuint size = (nuint)pinnedBuffer.Count;
        lock (Gate)
        {
            if (!NativeMethods.GetProcessWorkingSetSize(process, out nuint min, out nuint max)
                || !NativeMethods.SetProcessWorkingSetSize(process, min + size + Slack, Math.Max(max, min + size + Slack) + size + Slack))
            {
                return false;
            }

            if (NativeMethods.VirtualLock(Address(pinnedBuffer), size))
            {
                return true;
            }

            _ = ShrinkMinimum(process, size); // give the room back
            return false;
        }
    }

    /// <summary>Undoes <see cref="TryLock"/>. Returns false if the buffer wasn't locked.</summary>
    public static bool Unlock(ArraySegment<byte> pinnedBuffer)
    {
        nuint size = (nuint)pinnedBuffer.Count;
        lock (Gate)
        {
            if (!NativeMethods.VirtualUnlock(Address(pinnedBuffer), size))
            {
                return false;
            }

            _ = ShrinkMinimum(NativeMethods.GetCurrentProcessHandle(), size);
            return true;
        }
    }

    private static IntPtr Address(ArraySegment<byte> pinnedBuffer) =>
        Marshal.UnsafeAddrOfPinnedArrayElement(pinnedBuffer.Array!, pinnedBuffer.Offset);

    // Lowers the minimum working set by what TryLock added, so creating many scanners doesn't keep raising it.
    private static bool ShrinkMinimum(IntPtr process, nuint size) =>
        NativeMethods.GetProcessWorkingSetSize(process, out nuint min, out nuint max)
        && min > size + Slack
        && NativeMethods.SetProcessWorkingSetSize(process, min - size - Slack, max);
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
