using System.IO.Compression;

namespace Cardsift.Scanning;

/// <summary>Reading gzip files (<c>.gz</c>, <c>.tgz</c>).</summary>
/// <remarks>
/// <para>A gzip file holds one compressed file, so its findings have no <c>entry</c>: the path says where they are, and
/// lines and offsets count in the decompressed data. It's decompressed into the same pinned, locked read buffer as a
/// plain file, with the same Deflate decompressor as ZIP files (design.md, section 5). A gzip file made of several
/// parts joined together is read as one.</para>
/// <para>What's inside is checked like a ZIP entry: a <c>.tgz</c> holds tar, which is scanned raw; images, video,
/// audio and fonts are skipped; a ZIP or gzip file inside is opened, one level deep; other archives inside are listed
/// as containers.</para>
/// </remarks>
internal sealed partial class FileScanner
{
    private FileScanResult ReadGzip(Stream stream, ScanContext context, ArchiveTotals totals, ref int used)
    {
        used = _buffer.Count; // as for a ZIP: the decompressor can write more than a read reports
        stream.Position = 0;
        using var data = new GZipStream(stream, CompressionMode.Decompress, leaveOpen: true);
        switch (ReadEntry(data, InflateRead, null, 0, context, totals))
        {
            case EntryOutcome.Read:
                totals.Entries++;
                break;
            case EntryOutcome.TooLarge:
                context.OnEvent(FileEvent.NotScanned(null, NotScannedReason.ArchiveTooLarge));
                break;
            case EntryOutcome.Damaged when totals.Expanded.Used == 0:
                return new FileScanResult(FileOutcome.NotScanned, 0, NotScannedReason.Damaged); // nothing could be read
            case EntryOutcome.Damaged:
                context.OnEvent(FileEvent.NotScanned(null, NotScannedReason.Damaged)); // the start was scanned
                break;
            default:
                break; // media, or an archive inside
        }

        return totals.ArchiveResult();
    }
}
