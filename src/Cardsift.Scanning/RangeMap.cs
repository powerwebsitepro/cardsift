using System.Diagnostics.CodeAnalysis;

namespace Cardsift.Scanning;

/// <summary>
/// Maps ranges of character codes to values. Where ranges overlap, the one added first wins.
/// </summary>
/// <remarks>
/// A PDF decides both how many ranges a font has and how many glyphs look one up, so a lookup mustn't go through them all:
/// a file of a few KB could then keep the scan busy for minutes.
/// </remarks>
internal sealed class RangeMap<T>
{
    private readonly List<(uint Low, uint High, T Value)> _ranges = [];

    // What each code maps to: in order, without overlaps, with the index of the range. Made at the first lookup.
    private List<(uint Low, uint High, int Range)>? _segments;

    /// <summary>Adds the codes <paramref name="low"/> to <paramref name="high"/>; none when they're the wrong way round.</summary>
    public void Add(uint low, uint high, T value)
    {
        if (low <= high)
        {
            _ranges.Add((low, high, value));
            _segments = null;
        }
    }

    /// <summary>
    /// Finds the range <paramref name="code"/> is in: its <paramref name="value"/>, and its first code as it was added
    /// (<paramref name="low"/>), also when an earlier range covers that code.
    /// </summary>
    public bool TryGet(uint code, out uint low, [MaybeNullWhen(false)] out T value)
    {
        List<(uint Low, uint High, int Range)> segments = _segments ??= Build();
        int from = 0;
        int to = segments.Count - 1;
        while (from <= to)
        {
            int middle = (from + to) >>> 1;
            (uint first, uint last, int range) = segments[middle];
            if (code < first)
            {
                to = middle - 1;
            }
            else if (code > last)
            {
                from = middle + 1;
            }
            else
            {
                (low, _, value) = _ranges[range];
                return true;
            }
        }

        low = 0;
        value = default;
        return false;
    }

    // Goes up through the codes once, keeping the ranges that have started in a heap with the first added on top. A
    // new segment starts wherever a range does, or where the one on top ends, so there are at most twice as many
    // segments as ranges.
    private List<(uint Low, uint High, int Range)> Build()
    {
        int[] byLow = [.. Enumerable.Range(0, _ranges.Count).OrderBy(i => _ranges[i].Low)];
        var started = new PriorityQueue<int, int>();
        var segments = new List<(uint, uint, int)>();
        int next = 0;
        long code = 0; // can go one past the largest code
        while (true)
        {
            for (; next < byLow.Length && _ranges[byLow[next]].Low <= code; next++)
            {
                started.Enqueue(byLow[next], byLow[next]);
            }

            while (started.TryPeek(out int ended, out _) && _ranges[ended].High < code)
            {
                started.Dequeue();
            }

            long nextLow = next < byLow.Length ? _ranges[byLow[next]].Low : long.MaxValue;
            if (started.TryPeek(out int range, out _))
            {
                long last = Math.Min(_ranges[range].High, nextLow - 1);
                segments.Add(((uint)code, (uint)last, range));
                code = last + 1;
            }
            else if (next < byLow.Length)
            {
                code = nextLow;
            }
            else
            {
                return segments;
            }
        }
    }
}
