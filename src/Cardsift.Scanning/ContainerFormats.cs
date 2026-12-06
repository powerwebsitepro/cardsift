namespace Cardsift.Scanning;

/// <summary>
/// Recognizes compressed and container formats by their first bytes. Their raw bytes are still scanned,
/// but content inside them is not opened in the MVP, so they are reported as not scanned.
/// </summary>
internal static class ContainerFormats
{
    private static readonly byte[][] Signatures =
    [
        "PK\u0003\u0004"u8.ToArray(),          // ZIP, DOCX, XLSX, PPTX, JAR, ...
        "PK\u0005\u0006"u8.ToArray(),          // empty ZIP
        "PK\u0007\u0008"u8.ToArray(),          // spanned ZIP
        [0x1F, 0x8B],                          // gzip
        [0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C],  // 7z
        "Rar!\u001A\u0007"u8.ToArray(),        // RAR
        "BZh"u8.ToArray(),                     // bzip2
        [0xFD, 0x37, 0x7A, 0x58, 0x5A, 0x00],  // xz
        [0x28, 0xB5, 0x2F, 0xFD],              // zstd
        "MSCF"u8.ToArray(),                    // CAB
        "%PDF-"u8.ToArray(),                   // PDF (streams are usually compressed)
    ];

    public static bool IsContainer(ReadOnlySpan<byte> start)
    {
        foreach (byte[] signature in Signatures)
        {
            if (start.StartsWith(signature))
            {
                return true;
            }
        }

        return false;
    }
}
