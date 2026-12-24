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

    // ---- Sleep (see KeepAwake) ----

    public const uint EsContinuous = 0x80000000;
    public const uint EsSystemRequired = 0x00000001;

    /// <summary>Sets the calling thread's execution state; returns the previous state, or 0 on failure.</summary>
    [LibraryImport("kernel32.dll")]
    public static partial uint SetThreadExecutionState(uint flags);

    /// <summary>True when the process runs with an elevated administrator token.</summary>
    public static RunMode CurrentRunMode()
    {
        using WindowsIdentity identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator)
            ? RunMode.Administrator
            : RunMode.StandardUser;
    }

    // ---- Backup rights (see BackupRights) ----

    public const string BackupPrivilegeName = "SeBackupPrivilege";

    private const uint TokenAdjustPrivileges = 0x0020;
    private const uint TokenQuery = 0x0008;
    private const uint SePrivilegeEnabled = 0x00000002;
    private const int ErrorNotAllAssigned = 1300;
    private const uint GenericRead = 0x80000000;
    private const uint FileFlagBackupSemantics = 0x02000000;
    private const uint FileFlagSequentialScan = 0x08000000;

    /// <summary>
    /// <c>SECURITY_SQOS_PRESENT</c> with <c>SECURITY_ANONYMOUS</c> (0): if a path leads to a named pipe, the program
    /// serving it can't act as cardsift. .NET's own file opens add the same flag.
    /// </summary>
    internal const uint SecurityAnonymous = 0x00100000;

    [StructLayout(LayoutKind.Sequential)]
    internal struct TokenPrivileges
    {
        public uint PrivilegeCount;
        public uint LuidLow;
        public int LuidHigh;
        public uint Attributes;
    }

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool OpenProcessToken(IntPtr process, uint desiredAccess, out IntPtr token);

    [LibraryImport("advapi32.dll", EntryPoint = "LookupPrivilegeValueW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool LookupPrivilegeValue(string? systemName, string name, out ulong luid);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AdjustTokenPrivileges(
        IntPtr token,
        [MarshalAs(UnmanagedType.Bool)] bool disableAll,
        in TokenPrivileges newState,
        uint bufferLength,
        out TokenPrivileges previousState,
        out uint returnLength);

    // The same function without the previous state. Windows changes nothing when it is asked for the previous state
    // with no room to return it, so RestorePrivileges must pass null pointers, not a zero length.
    [LibraryImport("advapi32.dll", EntryPoint = "AdjustTokenPrivileges", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AdjustTokenPrivilegesNoPrevious(
        IntPtr token,
        [MarshalAs(UnmanagedType.Bool)] bool disableAll,
        in TokenPrivileges newState,
        uint bufferLength,
        IntPtr previousState,
        IntPtr returnLength);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(IntPtr handle);

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial Microsoft.Win32.SafeHandles.SafeFileHandle CreateFile(
        string fileName, uint desiredAccess, uint shareMode, IntPtr securityAttributes,
        uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

    /// <summary>
    /// Enables a privilege the process token already has. On success the token handle and the previous state
    /// are returned for <see cref="RestorePrivileges"/>; fails when the token doesn't have the privilege.
    /// </summary>
    public static bool TryEnablePrivilege(string name, out IntPtr token, out TokenPrivileges previous) =>
        TrySetPrivilege(name, SePrivilegeEnabled, out token, out previous);

    /// <summary>
    /// Disables a privilege the process token has, like <see cref="TryEnablePrivilege"/>; fails when the token
    /// doesn't have the privilege (so it can't be on).
    /// </summary>
    public static bool TryDisablePrivilege(string name, out IntPtr token, out TokenPrivileges previous) =>
        TrySetPrivilege(name, 0, out token, out previous);

    private static bool TrySetPrivilege(string name, uint attributes, out IntPtr token, out TokenPrivileges previous)
    {
        previous = default;
        if (!OpenProcessToken(GetCurrentProcess(), TokenAdjustPrivileges | TokenQuery, out token))
        {
            return false;
        }

        if (LookupPrivilegeValue(null, name, out ulong luid))
        {
            var state = new TokenPrivileges
            {
                PrivilegeCount = 1,
                LuidLow = (uint)luid,
                LuidHigh = (int)(luid >> 32),
                Attributes = attributes,
            };
            bool adjusted = AdjustTokenPrivileges(token, false, in state, (uint)Marshal.SizeOf<TokenPrivileges>(), out previous, out _);

            // AdjustTokenPrivileges "succeeds" when the token doesn't hold the privilege; that case is error 1300.
            if (adjusted && Marshal.GetLastPInvokeError() != ErrorNotAllAssigned)
            {
                return true;
            }
        }

        CloseHandle(token);
        token = IntPtr.Zero;
        return false;
    }

    /// <summary>Puts back the state saved by <see cref="TryEnablePrivilege"/> or <see cref="TryDisablePrivilege"/> and closes the token.</summary>
    public static void RestorePrivileges(IntPtr token, TokenPrivileges previous)
    {
        if (previous.PrivilegeCount > 0)
        {
            AdjustTokenPrivilegesNoPrevious(token, false, in previous, 0, IntPtr.Zero, IntPtr.Zero);
        }

        CloseHandle(token);
    }

    // ---- Reparse points (see FileWalker) ----

    /// <summary>App execution alias, such as the <c>.exe</c> files in <c>%LOCALAPPDATA%\Microsoft\WindowsApps</c>.</summary>
    public const uint ReparseTagAppExecLink = 0x8000001B;

    /// <summary>A Unix domain socket (<c>IO_REPARSE_TAG_AF_UNIX</c>): a name programs connect to, with no contents.</summary>
    public const uint ReparseTagAfUnix = 0x80000023;

    private const uint FileReadAttributes = 0x0080;
    private const uint FileFlagOpenReparsePoint = 0x00200000;
    private const int FileAttributeTagInfoClass = 9;

    [StructLayout(LayoutKind.Sequential)]
    private struct FileAttributeTagInfo
    {
        public uint FileAttributes;
        public uint ReparseTag;
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetFileInformationByHandleEx(
        Microsoft.Win32.SafeHandles.SafeFileHandle file, int infoClass, out FileAttributeTagInfo info, uint size);

    /// <summary>
    /// The reparse tag of a file or folder (0 when it isn't a reparse point), or <see langword="null"/> when it
    /// can't be read. Opens the reparse point itself, not its target, and reads attributes only. Some files can't
    /// be opened even that way (Docker's Unix sockets fail with "The file cannot be accessed by the system"), so
    /// then the tag is read from the folder listing instead.
    /// </summary>
    public static uint? ReparseTag(string path)
    {
        using Microsoft.Win32.SafeHandles.SafeFileHandle handle = CreateFile(
            BackupRights.ToExtendedPath(path),
            FileReadAttributes,
            (uint)(FileShare.ReadWrite | FileShare.Delete),
            IntPtr.Zero,
            3, // OPEN_EXISTING
            FileFlagOpenReparsePoint | FileFlagBackupSemantics | SecurityAnonymous,
            IntPtr.Zero);
        if (!handle.IsInvalid
            && GetFileInformationByHandleEx(handle, FileAttributeTagInfoClass, out FileAttributeTagInfo info, (uint)Marshal.SizeOf<FileAttributeTagInfo>()))
        {
            return info.ReparseTag;
        }

        return ReparseTagFromListing(path);
    }

    private const int FindDataSize = 592;           // WIN32_FIND_DATAW
    private const int FindDataReserved0 = 36;       // dwReserved0: the reparse tag, when the entry is a reparse point
    private const uint FileAttributeReparsePoint = 0x400;

    [LibraryImport("kernel32.dll", EntryPoint = "FindFirstFileW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial IntPtr FindFirstFile(string path, ref byte findData);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool FindClose(IntPtr find);

    /// <summary>
    /// The reparse tag as the folder listing reports it, without opening the file; <see langword="null"/> when the
    /// file isn't listed.
    /// </summary>
    internal static uint? ReparseTagFromListing(string path)
    {
        Span<byte> data = stackalloc byte[FindDataSize];
        IntPtr find = FindFirstFile(BackupRights.ToExtendedPath(path), ref MemoryMarshal.GetReference(data));
        if (find == new IntPtr(-1))
        {
            return null;
        }

        _ = FindClose(find);
        uint attributes = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(data);
        return (attributes & FileAttributeReparsePoint) != 0
            ? System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(data[FindDataReserved0..])
            : 0;
    }

    /// <summary>Opens an existing file for reading with backup semantics; check <c>IsInvalid</c> and the last error.</summary>
    public static Microsoft.Win32.SafeHandles.SafeFileHandle OpenForBackupRead(string path) =>
        CreateFile(
            path,
            GenericRead,
            (uint)(FileShare.ReadWrite | FileShare.Delete),
            IntPtr.Zero,
            3, // OPEN_EXISTING
            FileFlagBackupSemantics | FileFlagSequentialScan | SecurityAnonymous,
            IntPtr.Zero);

    /// <summary>
    /// Opens a file or folder to read its attributes only, following links, with backup semantics (needed for
    /// folders); check <c>IsInvalid</c>.
    /// </summary>
    public static Microsoft.Win32.SafeHandles.SafeFileHandle OpenToCheck(string path) =>
        CreateFile(
            BackupRights.ToExtendedPath(path),
            FileReadAttributes,
            (uint)(FileShare.ReadWrite | FileShare.Delete),
            IntPtr.Zero,
            3, // OPEN_EXISTING
            FileFlagBackupSemantics | SecurityAnonymous,
            IntPtr.Zero);

    /// <summary><paramref name="path"/> receives UTF-16 characters; <paramref name="length"/> counts characters, not bytes.</summary>
    [LibraryImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", SetLastError = true)]
    internal static partial uint GetFinalPathNameByHandle(
        Microsoft.Win32.SafeHandles.SafeFileHandle file, ref byte path, uint length, uint flags);
}
