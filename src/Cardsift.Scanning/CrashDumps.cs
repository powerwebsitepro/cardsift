using System.Runtime.InteropServices;

namespace Cardsift.Scanning;

/// <summary>
/// Keeps file contents out of crash dumps. If cardsift ever crashes, Windows Error Reporting (WER) may save
/// a dump of the process memory, and that memory can hold card numbers from the file being read.
/// </summary>
/// <remarks>
/// Two layers: WER is told not to collect heap memory for this process, and the read buffer (raw file
/// contents) is registered as excluded from dumps. Microsoft's documentation doesn't say whether a full dump
/// configured by an administrator (WER LocalDumps) honours both, so this reduces the risk rather than
/// guaranteeing it. A .NET crash dump turned on with <c>DOTNET_DbgEnableMiniDump</c> is outside WER's
/// control; cardsift logs a warning when it is set.
/// </remarks>
internal static class CrashDumps
{
    /// <summary>Tells WER not to collect heap memory if the process crashes or hangs. Returns false if refused.</summary>
    public static bool LeaveOutHeap() => NativeMethods.WerSetFlags(NativeMethods.WerFaultReportingFlagNoHeap) >= 0;

    /// <summary>Excludes a pinned buffer from crash dumps. Returns false if refused (for example too many blocks).</summary>
    public static bool Exclude(ArraySegment<byte> pinnedBuffer) =>
        NativeMethods.WerRegisterExcludedMemoryBlock(Marshal.UnsafeAddrOfPinnedArrayElement(pinnedBuffer.Array!, pinnedBuffer.Offset), (uint)pinnedBuffer.Count) >= 0;

    /// <summary>Undoes <see cref="Exclude"/>. Returns false if the buffer wasn't registered.</summary>
    public static bool StopExcluding(ArraySegment<byte> pinnedBuffer) =>
        NativeMethods.WerUnregisterExcludedMemoryBlock(Marshal.UnsafeAddrOfPinnedArrayElement(pinnedBuffer.Array!, pinnedBuffer.Offset)) >= 0;

    /// <summary>
    /// The environment variable that turned on .NET's own crash dumps for this process, or
    /// <see langword="null"/> when they are off.
    /// </summary>
    public static string? DotNetDumpSetting(Func<string, string?>? getVariable = null)
    {
        getVariable ??= Environment.GetEnvironmentVariable;
        foreach (string name in new[] { "DOTNET_DbgEnableMiniDump", "COMPlus_DbgEnableMiniDump" })
        {
            if (getVariable(name)?.Trim() == "1")
            {
                return name;
            }
        }

        return null;
    }
}

internal static partial class NativeMethods
{
    public const uint WerFaultReportingFlagNoHeap = 1;

    [LibraryImport("kernel32.dll")]
    internal static partial int WerSetFlags(uint flags);

    [LibraryImport("kernel32.dll")]
    internal static partial int WerRegisterExcludedMemoryBlock(IntPtr address, uint size);

    [LibraryImport("kernel32.dll")]
    internal static partial int WerUnregisterExcludedMemoryBlock(IntPtr address);
}
