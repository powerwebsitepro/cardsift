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
