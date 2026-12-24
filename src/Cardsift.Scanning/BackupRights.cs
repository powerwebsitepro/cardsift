using Microsoft.Win32.SafeHandles;

namespace Cardsift.Scanning;

/// <summary>
/// Windows backup rights (<c>SeBackupPrivilege</c>) for an administrator scan: files and folders are read
/// whatever their permissions, the way backup programs read them. Only the read side is used; cardsift never
/// asks for write access. The privilege goes back to its previous state when this object is disposed.
/// </summary>
internal sealed class BackupRights : IDisposable
{
    private const uint ErrorFileNotFound = 2;
    private const uint ErrorPathNotFound = 3;
    private const uint ErrorAccessDenied = 5;
    private const uint ErrorFilenameExcedRange = 206;

    private readonly IntPtr _token;
    private readonly NativeMethods.TokenPrivileges _previous;
    private bool _disposed;

    private BackupRights(IntPtr token, NativeMethods.TokenPrivileges previous)
    {
        _token = token;
        _previous = previous;
    }

    /// <summary>
    /// Turns on backup rights for this process. Returns <see langword="null"/> when the account doesn't have
    /// them (standard users, or an administrator that isn't elevated).
    /// </summary>
    public static BackupRights? TryEnable() =>
        NativeMethods.TryEnablePrivilege(NativeMethods.BackupPrivilegeName, out IntPtr token, out NativeMethods.TokenPrivileges previous)
            ? new BackupRights(token, previous)
            : null;

    /// <summary>
    /// Turns off backup rights for this process until disposed, so that Windows checks permissions again. A process
    /// can start with them already on: Git Bash, for one, turns them on for every program it starts. Returns
    /// <see langword="null"/> when the account doesn't have them, so they are off anyway.
    /// </summary>
    internal static BackupRights? TryDisable() =>
        NativeMethods.TryDisablePrivilege(NativeMethods.BackupPrivilegeName, out IntPtr token, out NativeMethods.TokenPrivileges previous)
            ? new BackupRights(token, previous)
            : null;

    /// <summary>
    /// Opens a file for reading with backup semantics, so the permission check is skipped while backup rights
    /// are on. Same sharing and sequential-scan hint as a normal open; errors map to the same exceptions.
    /// </summary>
    public static Stream Open(string path)
    {
        SafeFileHandle handle = NativeMethods.OpenForBackupRead(ToExtendedPath(path));
        try
        {
            if (handle.IsInvalid)
            {
                throw ToException((uint)System.Runtime.InteropServices.Marshal.GetLastPInvokeError(), path);
            }

            return new FileStream(handle, FileAccess.Read, bufferSize: 0);
        }
        catch
        {
            // The FileStream owns the handle once created; on any failure before that, close it here.
            handle.Dispose();
            throw;
        }
    }

    /// <summary>Adds the <c>\\?\</c> prefix to a full local path, so long paths work.</summary>
    internal static string ToExtendedPath(string path) =>
        path.Length >= 3 && path[1] == ':' && path[2] == '\\' ? @"\\?\" + path : path;

    /// <summary>Maps a Win32 error to the exception a normal <see cref="FileStream"/> open would throw.</summary>
    internal static Exception ToException(uint error, string path) => error switch
    {
        ErrorFileNotFound => new FileNotFoundException(null, path),
        ErrorPathNotFound => new DirectoryNotFoundException(),
        ErrorAccessDenied => new UnauthorizedAccessException(),
        ErrorFilenameExcedRange => new PathTooLongException(),
        _ => new IOException($"Windows error {error}", unchecked((int)(0x80070000 | (error & 0xFFFF)))),
    };

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        NativeMethods.RestorePrivileges(_token, _previous);
    }
}
