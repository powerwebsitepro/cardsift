using Cardsift.Detection;

namespace Cardsift.Scanning;

/// <summary>
/// Something found while reading one file, passed on in the order found: a finding, or a ZIP entry (or the whole
/// ZIP) that wasn't scanned.
/// </summary>
/// <param name="Finding">The finding; <see langword="null"/> for a part that wasn't scanned.</param>
/// <param name="Entry">
/// The path inside a ZIP file, as the ZIP stores it (<c>docs/orders.csv</c>), with the ZIP or gzip file it's in in front
/// when that is itself inside a ZIP (<c>inner.zip &gt; docs/orders.csv</c>); <see langword="null"/> for the file itself.
/// Not redacted yet.
/// </param>
/// <param name="Reason">Why the entry (or, with no entry, the ZIP or gzip file) wasn't scanned, when <paramref name="Finding"/> is null.</param>
/// <param name="Entries">
/// For <see cref="NotScannedReason.UnsupportedCompression"/>, listed once per ZIP: how many of its entries weren't
/// scanned for that reason, <paramref name="Entry"/> being the first. 0 otherwise.
/// </param>
/// <param name="Error">What the PDF reader threw, for the log; <see langword="null"/> when nothing in cardsift failed.</param>
internal readonly record struct FileEvent(Finding? Finding, string? Entry = null, NotScannedReason Reason = default, int Entries = 0,
    Exception? Error = null)
{
    public static FileEvent NotScanned(string? entry, NotScannedReason reason, int entries = 0) => new(null, entry, reason, entries);
}
