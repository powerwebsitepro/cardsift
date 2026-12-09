using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Cardsift.Scanning;

/// <summary>
/// Checks that an open file or folder is the one its path names. cardsift doesn't follow links, but it checks
/// for them when it lists a folder, and opens what it found later by path. If a folder on that path is
/// replaced with a junction or link in between, the path leads somewhere else: the opened file's real path
/// then differs from the path cardsift built, and the file isn't read.
/// </summary>
internal static class PathCheck
{
    private const uint FileNameOpened = 0x8; // the path as opened, without expanding 8.3 names
    private const uint VolumeNameDos = 0x0;  // "\\?\C:\..."

    /// <summary>The real path of an open handle, such as <c>C:\Data\a.txt</c>; <see langword="null"/> when Windows can't tell.</summary>
    public static string? FinalPath(SafeFileHandle handle)
    {
        int chars = 512;
        while (true)
        {
            byte[] buffer = new byte[chars * sizeof(char)];
            uint length = NativeMethods.GetFinalPathNameByHandle(handle, ref buffer[0], (uint)chars, FileNameOpened | VolumeNameDos);
            if (length == 0)
            {
                return null;
            }

            if (length < chars)
            {
                return WithoutPrefix(new string(MemoryMarshal.Cast<byte, char>(buffer.AsSpan(0, (int)length * sizeof(char)))));
            }

            chars = (int)length; // too small: length is the size needed, with the terminating null
        }
    }

    /// <summary>The real path of a file or folder, following links; <see langword="null"/> when it can't be opened.</summary>
    public static string? FinalPathOf(string path)
    {
        using SafeFileHandle handle = NativeMethods.OpenToCheck(path);
        return handle.IsInvalid ? null : FinalPath(handle);
    }

    /// <summary>Whether a real path is the expected one. Windows paths ignore case.</summary>
    public static bool Matches(string? finalPath, string expected) =>
        string.Equals(finalPath, expected, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The real path expected for <paramref name="path"/>, found under the scan target <paramref name="root"/>
    /// whose real path is <paramref name="rootFinal"/>. A target may itself be a link (cardsift follows a link it
    /// was given), but nothing under it may be.
    /// </summary>
    public static string Expected(string path, string root, string rootFinal)
    {
        if (string.Equals(root, rootFinal, StringComparison.Ordinal))
        {
            return path;
        }

        ReadOnlySpan<char> rest = path.AsSpan(root.Length);
        return rootFinal.EndsWith('\\') && rest.StartsWith(@"\", StringComparison.Ordinal)
            ? string.Concat(rootFinal, rest[1..])
            : string.Concat(rootFinal, rest);
    }

    internal static string WithoutPrefix(string path) =>
        path.StartsWith(@"\\?\UNC\", StringComparison.Ordinal) ? @"\\" + path[8..]
        : path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path[4..]
        : path;
}
