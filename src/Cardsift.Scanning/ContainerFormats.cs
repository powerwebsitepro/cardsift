namespace Cardsift.Scanning;

/// <summary>
/// Recognizes compressed archives and other containers by their first bytes. ZIP files (and the formats built on
/// it: DOCX, XLSX, JAR, ...) are opened and their entries scanned, and gzip files are decompressed and scanned
/// (see <see cref="FileScanner"/>), and so are PDFs. Files inside other archives are not opened, so those are listed
/// in the report as not scanned (<c>container</c>).
/// </summary>
/// <remarks>
/// Other archives (7z, RAR, bzip2, xz, zstd, CAB, spanned ZIP) are skipped after the first read: their
/// compressed bytes hold no readable card numbers, only false positives. tar is not an archive here: it stores files byte for byte,
/// so scanning it raw finds card numbers in the files inside.
/// </remarks>
internal static class ContainerFormats
{
    // gzip with the Deflate method, the only one defined.
    private static readonly byte[] GzipSignature = [0x1F, 0x8B, 0x08];

    private static readonly byte[][] ArchiveSignatures =
    [
        "PK\u0003\u0004"u8.ToArray(),                               // ZIP, DOCX, XLSX, PPTX, JAR, APK, ...
        "PK\u0005\u0006"u8.ToArray(),                               // empty ZIP
        "PK\u0007\u0008"u8.ToArray(),                               // spanned ZIP
        GzipSignature,                                              // gzip (.gz, .tgz)
        [0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C],                       // 7z
        "Rar!\u001A\u0007"u8.ToArray(),                             // RAR 4 and 5
        [0xFD, 0x37, 0x7A, 0x58, 0x5A, 0x00],                       // xz (.xz, .txz)
        [0x28, 0xB5, 0x2F, 0xFD],                                   // zstd
        [.. "MSCF"u8, 0x00, 0x00, 0x00, 0x00],                      // CAB: signature, then a reserved 0
    ];

    // bzip2: "BZh", a block size digit, then the block magic (pi) or, for an empty stream, the end magic (sqrt pi).
    private static readonly byte[] BzipBlock = [0x31, 0x41, 0x59, 0x26, 0x53, 0x59];
    private static readonly byte[] BzipEnd = [0x17, 0x72, 0x45, 0x38, 0x50, 0x90];

    /// <summary>True for compressed archives, which are skipped after the first read.</summary>
    public static bool IsArchive(ReadOnlySpan<byte> start)
    {
        foreach (byte[] signature in ArchiveSignatures)
        {
            if (start.StartsWith(signature))
            {
                return true;
            }
        }

        return IsBzip2(start);
    }

    /// <summary>
    /// True for a ZIP file whose entries cardsift reads: one starting with a local file header, or an empty ZIP.
    /// A spanned ZIP (<c>PK 07 08</c>) is one part of a set and can't be read on its own.
    /// </summary>
    public static bool IsZip(ReadOnlySpan<byte> start) => start.StartsWith("PK\u0003\u0004"u8) || start.StartsWith("PK\u0005\u0006"u8);

    /// <summary>True for a gzip file (<c>.gz</c>, <c>.tgz</c>), which cardsift decompresses and scans.</summary>
    public static bool IsGzip(ReadOnlySpan<byte> start) => start.StartsWith(GzipSignature);

    /// <summary>
    /// True for PDF, whose pages cardsift reads (see FileScanner.Pdf.cs). A PDF inside an archive, or too large, is
    /// scanned raw and listed as a container.
    /// </summary>
    public static bool IsPdf(ReadOnlySpan<byte> start) => start.StartsWith("%PDF-"u8);

    /// <summary>True for any format whose contents aren't opened: an archive or a PDF.</summary>
    public static bool IsContainer(ReadOnlySpan<byte> start) => IsArchive(start) || IsPdf(start);

    private static bool IsBzip2(ReadOnlySpan<byte> s) =>
        s.Length >= 10 && s.StartsWith("BZh"u8) && s[3] is >= (byte)'1' and <= (byte)'9'
        && (s.Slice(4, 6).SequenceEqual(BzipBlock) || s.Slice(4, 6).SequenceEqual(BzipEnd));
}
