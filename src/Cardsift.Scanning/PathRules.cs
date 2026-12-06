namespace Cardsift.Scanning;

/// <summary>Path checks: supported targets and exclusions.</summary>
public static class PathRules
{
    /// <summary>The only drive supported in the MVP.</summary>
    public const string SupportedRoot = @"C:\";

    /// <summary>Full path without a trailing separator (except for a drive root).</summary>
    public static string Normalize(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        string full = Path.GetFullPath(path);
        string root = Path.GetPathRoot(full) ?? "";
        return full.Length > root.Length ? full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) : full;
    }

    /// <summary>
    /// Checks that a scan target is on <c>C:\</c> and exists. Returns an error message, or
    /// <see langword="null"/> when the target is fine.
    /// </summary>
    public static string? ValidateTarget(string target)
    {
        string full;
        try
        {
            full = Normalize(target);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return $"Not a valid path: {target}";
        }

        if (full.StartsWith(@"\\", StringComparison.Ordinal) ||
            !string.Equals(Path.GetPathRoot(full), SupportedRoot, StringComparison.OrdinalIgnoreCase))
        {
            return $"Only folders and files on C:\\ are supported in this version: {target}";
        }

        return File.Exists(full) || Directory.Exists(full) ? null : $"Not found: {target}";
    }

    /// <summary>True when <paramref name="path"/> is one of the exclusions or inside one.</summary>
    public static bool IsExcluded(string path, IReadOnlyList<string> normalizedExclusions)
    {
        foreach (string ex in normalizedExclusions)
        {
            if (path.StartsWith(ex, StringComparison.OrdinalIgnoreCase) &&
                (path.Length == ex.Length || path[ex.Length] == Path.DirectorySeparatorChar || ex.EndsWith(Path.DirectorySeparatorChar)))
            {
                return true;
            }
        }

        return false;
    }
}
