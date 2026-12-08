using System.IO.Enumeration;

namespace Cardsift.Scanning;

internal enum WalkItemKind
{
    /// <summary>A file to scan.</summary>
    File,
    /// <summary>A file or folder that can't be scanned; <see cref="WalkItem.Reason"/> says why.</summary>
    NotScanned,
    /// <summary>A junction or symbolic link that is not followed.</summary>
    LinkSkipped,
    /// <summary>An unexpected error while listing a folder.</summary>
    Error,
}

/// <summary>One item from the walk. <see cref="Length"/> is the file size from the folder listing (files only).</summary>
internal readonly record struct WalkItem(WalkItemKind Kind, string Path, NotScannedReason Reason = default, Exception? Error = null, long Length = 0);

/// <summary>
/// Lists files lazily, depth first, without following junctions or symbolic links and without
/// triggering downloads of cloud-only files.
/// </summary>
internal static class FileWalker
{
    // Attributes .NET has no names for.
    private const FileAttributes RecallOnOpen = (FileAttributes)0x00040000;
    private const FileAttributes RecallOnDataAccess = (FileAttributes)0x00400000;
    private const FileAttributes CloudOnlyMask = FileAttributes.Offline | RecallOnOpen | RecallOnDataAccess;

    private readonly record struct Entry(string Path, FileAttributes Attributes, bool IsDirectory, long Length);

    private static readonly EnumerationOptions ListOptions = new()
    {
        RecurseSubdirectories = false,
        IgnoreInaccessible = false,
        AttributesToSkip = 0,
        ReturnSpecialDirectories = false,
    };

    public static IEnumerable<WalkItem> Walk(IEnumerable<string> targets, IReadOnlyList<string> exclusions)
    {
        foreach (string target in targets)
        {
            if (PathRules.IsExcluded(target, exclusions))
            {
                continue;
            }

            if (File.Exists(target))
            {
                var file = new FileInfo(target);
                yield return ClassifyFile(target, file.Attributes, file.Length);
                continue;
            }

            foreach (WalkItem item in WalkDirectory(target, exclusions))
            {
                yield return item;
            }
        }
    }

    private static IEnumerable<WalkItem> WalkDirectory(string root, IReadOnlyList<string> exclusions)
    {
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            string directory = pending.Pop();
            IEnumerator<Entry>? entries = null;
            WalkItem? failure = Open(directory, ref entries);
            if (failure is { } openFailed)
            {
                yield return openFailed;
                continue;
            }

            using (entries)
            {
                while (true)
                {
                    Entry entry;
                    try
                    {
                        if (!entries!.MoveNext())
                        {
                            break;
                        }

                        entry = entries.Current;
                    }
                    catch (Exception ex)
                    {
                        failure = FromException(directory, ex);
                        break;
                    }

                    if (PathRules.IsExcluded(entry.Path, exclusions))
                    {
                        continue;
                    }

                    if (entry.IsDirectory)
                    {
                        if (IsLink(entry))
                        {
                            yield return new WalkItem(WalkItemKind.LinkSkipped, entry.Path);
                        }
                        else
                        {
                            pending.Push(entry.Path);
                        }
                    }
                    else
                    {
                        yield return ClassifyFile(entry.Path, entry.Attributes, entry.Length);
                    }
                }
            }

            if (failure is { } listFailed)
            {
                yield return listFailed;
            }
        }
    }

    private static WalkItem? Open(string directory, ref IEnumerator<Entry>? entries)
    {
        try
        {
            entries = new FileSystemEnumerable<Entry>(
                directory,
                static (ref FileSystemEntry e) => new Entry(e.ToFullPath(), e.Attributes, e.IsDirectory, e.IsDirectory ? 0 : e.Length),
                ListOptions).GetEnumerator();
            return null;
        }
        catch (Exception ex)
        {
            return FromException(directory, ex);
        }
    }

    private static WalkItem FromException(string path, Exception ex) =>
        NotScannedReasonNames.Classify(ex) is { } reason
            ? new WalkItem(WalkItemKind.NotScanned, path, reason)
            : new WalkItem(WalkItemKind.Error, path, Error: ex);

    private static WalkItem ClassifyFile(string path, FileAttributes attributes, long length)
    {
        if ((attributes & CloudOnlyMask) != 0)
        {
            return new WalkItem(WalkItemKind.NotScanned, path, NotScannedReason.CloudOnly);
        }

        switch (ReparseKindOf(new Entry(path, attributes, IsDirectory: false, length)))
        {
            case ReparseKind.Link:
                return new WalkItem(WalkItemKind.LinkSkipped, path);
            case ReparseKind.Socket:
                return new WalkItem(WalkItemKind.NotScanned, path, NotScannedReason.Socket);
        }

        return new WalkItem(WalkItemKind.File, path, Length: length);
    }

    private static bool IsLink(Entry entry) => ReparseKindOf(entry) == ReparseKind.Link;

    private enum ReparseKind
    {
        /// <summary>Not a reparse point, or one whose contents are read normally (OneDrive folders, deduplicated files).</summary>
        Plain,
        /// <summary>Not followed: a junction or symbolic link (they have a link target), or an app execution alias
        /// (the .exe files in %LOCALAPPDATA%\Microsoft\WindowsApps, links to installed apps that can't be opened as files).</summary>
        Link,
        /// <summary>A Unix domain socket: nothing to read, and opening it fails.</summary>
        Socket,
    }

    private static ReparseKind ReparseKindOf(Entry entry)
    {
        if ((entry.Attributes & FileAttributes.ReparsePoint) == 0)
        {
            return ReparseKind.Plain;
        }

        try
        {
            // The tag first: it can be read even from a socket that can't be opened, where LinkTarget would fail.
            switch (NativeMethods.ReparseTag(entry.Path))
            {
                case NativeMethods.ReparseTagAfUnix:
                    return ReparseKind.Socket;
                case NativeMethods.ReparseTagAppExecLink:
                    return ReparseKind.Link;
            }

            FileSystemInfo info = entry.IsDirectory ? new DirectoryInfo(entry.Path) : new FileInfo(entry.Path);
            return info.LinkTarget is not null ? ReparseKind.Link : ReparseKind.Plain;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ReparseKind.Link; // can't tell; don't follow
        }
    }
}
