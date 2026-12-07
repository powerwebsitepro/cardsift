using System.Security.AccessControl;
using System.Security.Principal;
using Cardsift.Detection;

namespace Cardsift.Scanning;

/// <summary>
/// Details of a file with findings, for whoever cleans up: when it was last changed, its size and who owns it.
/// Each value is <see langword="null"/> when it can't be read.
/// </summary>
internal readonly record struct FileDetails(DateTimeOffset? Modified, long? Size, string? Owner);

/// <summary>
/// Reads <see cref="FileDetails"/>, only for files where card data was found. Owner names are looked up once
/// per account and remembered, because a domain lookup can be slow.
/// </summary>
internal sealed class FileDetailsReader
{
    private readonly Dictionary<SecurityIdentifier, string> _names = [];

    public FileDetails Read(string path)
    {
        var info = new FileInfo(path);
        DateTimeOffset? modified = null;
        long? size = null;
        try
        {
            info.Refresh();
            if (info.Exists)
            {
                modified = new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero).ToLocalTime();
                size = info.Length;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Leave them empty; the finding is still reported.
        }

        return new FileDetails(modified, size, ReadOwner(info));
    }

    private string? ReadOwner(FileInfo info)
    {
        try
        {
            return info.GetAccessControl(AccessControlSections.Owner).GetOwner(typeof(SecurityIdentifier)) is SecurityIdentifier sid
                ? Name(sid)
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>The account name, such as <c>CONTOSO\pat</c>, or the SID when the name can't be found.</summary>
    internal string Name(SecurityIdentifier sid)
    {
        if (_names.TryGetValue(sid, out string? name))
        {
            return name;
        }

        try
        {
            name = Redactor.Redact(((NTAccount)sid.Translate(typeof(NTAccount))).Value);
        }
        catch (Exception ex) when (ex is IdentityNotMappedException or SystemException)
        {
            name = sid.Value; // deleted account, or no connection to the domain
        }

        _names[sid] = name;
        return name;
    }
}
