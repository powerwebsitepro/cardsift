namespace Cardsift.Scanning;

/// <summary>
/// What was read from one ZIP, gzip or PDF file on disk, with everything inside it, and how far its contents may
/// expand. Each file gets a new one, so no count carries over to the next file.
/// </summary>
/// <param name="budget">The expansion limit in bytes (see <see cref="FileScanner.MaxExpansion"/>).</param>
internal sealed class ArchiveTotals(long budget)
{
    /// <summary>The most the contents may expand to.</summary>
    public long Budget { get; } = budget;

    /// <summary>How much they have expanded to so far.</summary>
    public long Expanded { get; set; }

    /// <summary>Entries scanned.</summary>
    public long Entries { get; set; }

    /// <summary>ZIP and gzip files inside that were opened.</summary>
    public long NestedOpened { get; set; }

    /// <summary>Times Windows wouldn't lock memory for something inside.</summary>
    public long NestedNotLocked { get; set; }

    /// <summary>PDFs opened: more than one in an archive.</summary>
    public long PdfsOpened { get; set; }

    /// <summary>Pages read in those PDFs.</summary>
    public long PdfPages { get; set; }

    /// <summary>Decoded font maps: counted in <see cref="Expanded"/>, but not as bytes scanned.</summary>
    public long PdfCopied { get; set; }

    /// <summary>Bytes of PDF streams decoded or copied again (see <see cref="FileScanner.PdfRepeated"/>).</summary>
    public long PdfRepeated { get; set; }

    /// <summary>Whether the limit on repeats was reached.</summary>
    public bool RepeatsSpent { get; set; }

    /// <summary>The result for a ZIP or gzip file that was opened.</summary>
    public FileScanResult ArchiveResult() => new(FileOutcome.Scanned, Expanded - PdfCopied, IsOpenedArchive: true,
        ArchiveEntries: Entries, NestedArchives: NestedOpened, NestedNotLocked: NestedNotLocked,
        PdfsInside: PdfsOpened, PdfPages: PdfPages);

    /// <summary>
    /// The result for a PDF on disk of <paramref name="length"/> bytes. It's the only one opened, if
    /// <paramref name="opened"/>: one inside it is scanned raw.
    /// </summary>
    public FileScanResult PdfResult(long length, bool opened) => new(FileOutcome.Scanned, length + Expanded - PdfCopied,
        IsPdf: opened, PdfPages: PdfPages, ArchiveEntries: Entries, NestedArchives: NestedOpened,
        NestedNotLocked: NestedNotLocked);
}
