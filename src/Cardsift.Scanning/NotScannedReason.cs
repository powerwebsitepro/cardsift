namespace Cardsift.Scanning;

/// <summary>Why a file or folder was not (fully) scanned.</summary>
internal enum NotScannedReason
{
    Locked,
    AccessDenied,
    Container,
    CloudOnly,
    Disappeared,
    PathError,
    ReadError,
    Socket,
    /// <summary>The path led somewhere else when opened: a folder on it was replaced with a link during the scan.</summary>
    Redirected,
    /// <summary>A ZIP entry protected by a password.</summary>
    Encrypted,
    /// <summary>
    /// A ZIP file or entry that can't be read as ZIP (cut short, corrupted or not really a ZIP), or a gzip file with
    /// corrupt data or a wrong checksum.
    /// </summary>
    Damaged,
    /// <summary>A ZIP entry compressed with a method .NET can't decompress (LZMA, bzip2, zstd, PPMd, ...).</summary>
    UnsupportedCompression,
    /// <summary>A ZIP or gzip file that expands far more than any real archive can (a ZIP bomb); reading stopped there.</summary>
    ArchiveTooLarge,
}

internal static class NotScannedReasonNames
{
    public static string ToReportName(this NotScannedReason reason) => reason switch
    {
        NotScannedReason.Locked => "locked",
        NotScannedReason.AccessDenied => "access_denied",
        NotScannedReason.Container => "container",
        NotScannedReason.CloudOnly => "cloud_only",
        NotScannedReason.Disappeared => "disappeared",
        NotScannedReason.PathError => "path_error",
        NotScannedReason.Socket => "socket",
        NotScannedReason.Redirected => "redirected",
        NotScannedReason.Encrypted => "encrypted",
        NotScannedReason.Damaged => "damaged",
        NotScannedReason.UnsupportedCompression => "unsupported_compression",
        NotScannedReason.ArchiveTooLarge => "archive_too_large",
        _ => "read_error",
    };

    private const int SharingViolation = unchecked((int)0x80070020);
    private const int LockViolation = unchecked((int)0x80070021);

    /// <summary>Maps an expected exception to a reason; <see langword="null"/> for unexpected exceptions.</summary>
    public static NotScannedReason? Classify(Exception exception) => exception switch
    {
        UnauthorizedAccessException => NotScannedReason.AccessDenied,
        FileNotFoundException or DirectoryNotFoundException => NotScannedReason.Disappeared,
        PathTooLongException => NotScannedReason.PathError,
        IOException io when io.HResult is SharingViolation or LockViolation => NotScannedReason.Locked,
        IOException => NotScannedReason.ReadError,
        _ => null,
    };
}
