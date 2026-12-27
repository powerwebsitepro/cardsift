namespace Cardsift.Scanning;

/// <summary>
/// What was read from one ZIP, gzip or PDF file on disk, with everything inside it, and how far its contents may
/// expand. Each file gets a new one, so no count carries over to the next file.
/// </summary>
/// <param name="fileSize">The size of the file on disk.</param>
/// <param name="factor">How many times that size the contents may expand to (see <see cref="FileScanner.MaxExpansion"/>).</param>
internal sealed class ArchiveTotals(long fileSize, long factor)
{
    /// <summary>What the contents have expanded to, and the limit on it.</summary>
    public ExpansionBudget Expanded { get; } = new(fileSize, factor);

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

    /// <summary>PDF streams decoded or copied again, with a limit of their own (see <see cref="FileScanner.PdfRepeated"/>).</summary>
    public ExpansionBudget PdfRepeated { get; } = new(fileSize, factor);

    /// <summary>Whether the limit on repeats was reached.</summary>
    public bool RepeatsSpent { get; set; }

    /// <summary>The result for a ZIP or gzip file that was opened.</summary>
    public FileScanResult ArchiveResult() => new(FileOutcome.Scanned, Expanded.Used - PdfCopied, IsOpenedArchive: true,
        ArchiveEntries: Entries, NestedArchives: NestedOpened, NestedNotLocked: NestedNotLocked,
        PdfsInside: PdfsOpened, PdfPages: PdfPages);

    /// <summary>
    /// The result for a PDF on disk of <paramref name="length"/> bytes. It's the only one opened, if
    /// <paramref name="opened"/>: one inside it is scanned raw.
    /// </summary>
    public FileScanResult PdfResult(long length, bool opened) => new(FileOutcome.Scanned, length + Expanded.Used - PdfCopied,
        IsPdf: opened, PdfPages: PdfPages, ArchiveEntries: Entries, NestedArchives: NestedOpened,
        NestedNotLocked: NestedNotLocked);
}
