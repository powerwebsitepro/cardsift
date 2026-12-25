namespace Cardsift.Scanning;

/// <summary>
/// The widths in a CID font's <c>/W</c> array (ISO 32000-1, section 9.7.4.3): <c>c [w1 w2 ...]</c> and
/// <c>cfirst clast w</c>. It doesn't change once read, so the fonts that use it share it (see <see cref="PdfCMaps"/>).
/// </summary>
/// <remarks>
/// The lists aren't copied but looked up where they are: a file can name one long list many times, in one array or in
/// thousands, and copying it each time would take minutes and gigabytes.
/// </remarks>
internal sealed class PdfCidWidths
{
    private readonly PdfDocument _doc;
    private readonly RangeMap<PdfArray> _lists = new();
    private readonly RangeMap<double> _ranges = new();

    public PdfCidWidths(PdfDocument doc, PdfArray w)
    {
        _doc = doc;
        var lists = new List<(uint First, PdfArray Widths)>();
        List<PdfValue> items = w.Items;
        for (int i = 0; i + 1 < items.Count;)
        {
            double first = doc.NumberOf(items[i]) ?? -1;
            if (first < 0)
            {
                i++;
                continue;
            }

            if (doc.Resolve(items[i + 1]) is PdfArray list)
            {
                if (list.Items.Count > 0)
                {
                    lists.Add(((uint)first, list));
                }

                i += 2;
            }
            else if (i + 2 < items.Count && doc.NumberOf(items[i + 1]) is double last && doc.NumberOf(items[i + 2]) is double width && last >= first)
            {
                _ranges.Add((uint)first, (uint)Math.Min(last, uint.MaxValue), width);
                i += 3;
            }
            else
            {
                i++;
            }
        }

        // Where lists overlap the last one wins, and in a RangeMap the first one added does.
        for (int i = lists.Count - 1; i >= 0; i--)
        {
            (uint first, PdfArray widths) = lists[i];
            _lists.Add(first, (uint)Math.Min((long)first + widths.Items.Count - 1, uint.MaxValue), widths);
        }
    }

    /// <summary>The width of <paramref name="code"/>, from a list if one has it and otherwise from a range.</summary>
    public double? Width(uint code)
    {
        if (_lists.TryGet(code, out uint first, out PdfArray? list) && _doc.NumberOf(list.Items[(int)(code - first)]) is double listed)
        {
            return listed;
        }

        return _ranges.TryGet(code, out _, out double width) ? width : null;
    }
}
