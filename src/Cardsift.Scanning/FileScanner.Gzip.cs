using System.IO.Compression;

namespace Cardsift.Scanning;

/// <summary>Reading gzip files (<c>.gz</c>, <c>.tgz</c>).</summary>
/// <remarks>
/// <para>A gzip file holds one compressed file, so its findings have no <c>entry</c>: the path says where they are, and
/// lines and offsets count in the decompressed data. It's decompressed into the same pinned, locked read buffer as a
/// plain file, with the same Deflate decompressor as ZIP files (design.md, section 5). A gzip file made of several
/// parts joined together is read as one.</para>
/// <para>What's inside is checked like a ZIP entry: a <c>.tgz</c> holds tar, which is scanned raw; images, video,
/// audio and fonts are skipped; an archive inside (a ZIP or another gzip) is listed as a container and not opened.</para>
/// </remarks>
internal sealed partial class FileScanner
{
    private FileScanResult ReadGzip(Stream stream, Action<FileEvent> onEvent, ScanPause? pause,
        CancellationToken cancellation, ref int used)
    {
        used = _buffer.Count; // as for a ZIP: the decompressor can write more than a read reports
        long budget = Budget(stream.Length);
        stream.Position = 0;
        long total = 0;
        using var data = new GZipStream(stream, CompressionMode.Decompress, leaveOpen: true);
        switch (ReadEntry(data, null, budget, ref total, onEvent, pause, cancellation))
        {
            case EntryOutcome.Read:
                return new FileScanResult(FileOutcome.Scanned, total, IsOpenedArchive: true, ArchiveEntries: 1);
            case EntryOutcome.TooLarge:
                onEvent(FileEvent.NotScanned(null, NotScannedReason.ArchiveTooLarge));
                return new FileScanResult(FileOutcome.Scanned, total, IsOpenedArchive: true);
            case EntryOutcome.Damaged when total == 0:
                return new FileScanResult(FileOutcome.NotScanned, 0, NotScannedReason.Damaged); // nothing could be read
            case EntryOutcome.Damaged:
                onEvent(FileEvent.NotScanned(null, NotScannedReason.Damaged)); // the start was scanned
                return new FileScanResult(FileOutcome.Scanned, total, IsOpenedArchive: true);
            default:
                return new FileScanResult(FileOutcome.Scanned, total, IsOpenedArchive: true); // media or an archive inside
        }
    }
}
