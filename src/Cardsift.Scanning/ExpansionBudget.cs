namespace Cardsift.Scanning;

/// <summary>
/// How far the contents of one file on disk may expand, and how far they have. The only place that limit is checked,
/// and bytes can't be counted without checking it.
/// </summary>
/// <param name="fileSize">The size of the file on disk.</param>
/// <param name="factor">How many times that size the contents may expand to.</param>
internal sealed class ExpansionBudget(long fileSize, long factor)
{
    private readonly long _limit = fileSize > long.MaxValue / factor ? long.MaxValue : fileSize * factor;

    /// <summary>Bytes counted so far.</summary>
    public long Used { get; private set; }

    /// <summary>Counts <paramref name="bytes"/>; false, counting nothing, when they would pass the limit.</summary>
    public bool TryTake(long bytes)
    {
        if (bytes > _limit - Used)
        {
            return false;
        }

        Used += bytes;
        return true;
    }
}
