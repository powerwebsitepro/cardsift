using System.Formats.Tar;
using System.IO.Compression;
using System.Text;
using System.Text.Json;

namespace Cardsift.Scanning.Tests;

public class ArchiveFormatsTests
{
    public static TheoryData<string, byte[]> Archives => new()
    {
        { "zip", [.. "PK\u0003\u0004"u8, 20, 0] },
        { "empty zip", [.. "PK\u0005\u0006"u8, 0, 0] },
        { "spanned zip", [.. "PK\u0007\u0008"u8, .. "PK\u0003\u0004"u8] },
        { "gzip", [0x1F, 0x8B, 0x08, 0, 0, 0, 0, 0, 0, 0xFF] },
        { "7z", [0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C, 0, 4] },
        { "rar 4", [.. "Rar!\u001A\u0007\u0000"u8, 0xCF] },
        { "rar 5", [.. "Rar!\u001A\u0007\u0001\u0000"u8] },
        { "bzip2", [.. "BZh91AY&SY"u8, 0x12, 0x34] },
        { "empty bzip2", [.. "BZh9"u8, 0x17, 0x72, 0x45, 0x38, 0x50, 0x90, 0, 0, 0, 0] },
        { "bzip2, shortest start that is checked (10 bytes)", [.. "BZh9"u8, 0x17, 0x72, 0x45, 0x38, 0x50, 0x90] },
        { "bzip2, block size 1", [.. "BZh11AY&SY"u8] },
        { "xz", [0xFD, 0x37, 0x7A, 0x58, 0x5A, 0x00, 0x00, 0x04] },
        { "zstd", [0x28, 0xB5, 0x2F, 0xFD, 0x24, 0x05] },
        { "cab", [.. "MSCF"u8, 0, 0, 0, 0, 0x2C, 0, 0, 0] },
    };

    public static TheoryData<string, byte[]> NotArchives => new()
    {
        { "text", [.. "hello world"u8] },
        { "pdf", [.. "%PDF-1.7\n"u8] },
        { "too short for zip", [.. "PK"u8] },
        { "text starting PK", [.. "PKG list\r\n"u8] },
        { "text starting BZh", [.. "BZh9 is the bzip2 header"u8] },
        { "bzip2 header cut short", [.. "BZh91AY"u8] },
        { "bzip2 header with block size 0", [.. "BZh01AY&SY"u8] },
        { "bzip2 header with a block size above 9", [.. "BZh:1AY&SY"u8] },
        { "text starting MSCF", [.. "MSCF notes\r\n"u8] },
        { "gzip magic with an unknown method", [0x1F, 0x8B, 0x07, 0] },
        { "rar-like text", [.. "Rar! file"u8] },
    };

    [Theory]
    [MemberData(nameof(Archives))]
    public void Archive_signatures_are_recognized(string name, byte[] start)
    {
        Assert.True(ContainerFormats.IsArchive(start), name);
        Assert.True(ContainerFormats.IsContainer(start), name);
    }

    [Theory]
    [MemberData(nameof(NotArchives))]
    public void Other_files_are_not_mistaken_for_archives(string name, byte[] start)
    {
        Assert.False(ContainerFormats.IsArchive(start), name);
    }

    [Fact]
    public void Pdf_is_a_container_but_not_an_archive()
    {
        Assert.True(ContainerFormats.IsPdf("%PDF-1.4"u8));
        Assert.True(ContainerFormats.IsContainer("%PDF-1.4"u8));
        Assert.False(ContainerFormats.IsArchive("%PDF-1.4"u8));
    }

    [Fact]
    public void Archives_made_by_dotnet_are_recognized()
    {
        byte[] text = Encoding.ASCII.GetBytes($"card {TestCards.Visa}\n");

        using var zip = new MemoryStream();
        using (var archive = new ZipArchive(zip, ZipArchiveMode.Create, leaveOpen: true))
        {
            using Stream entry = archive.CreateEntry("a.txt").Open();
            entry.Write(text);
        }

        using var gz = new MemoryStream();
        using (var gzip = new GZipStream(gz, CompressionLevel.Optimal, leaveOpen: true))
        {
            gzip.Write(text);
        }

        Assert.True(ContainerFormats.IsArchive(zip.ToArray()), "zip");
        Assert.True(ContainerFormats.IsArchive(gz.ToArray()), "gzip");
    }

    [Fact]
    public void Tar_is_not_an_archive_so_files_inside_it_are_still_scanned()
    {
        // tar stores files byte for byte, so a raw scan finds card numbers in them.
        using var t = new TempFolder();
        using (FileStream file = File.Create(Path.Join(t.Data, "a.tar")))
        using (var tar = new TarWriter(file))
        {
            var entry = new PaxTarEntry(TarEntryType.RegularFile, "a.txt")
            {
                DataStream = new MemoryStream(Encoding.ASCII.GetBytes($"card {TestCards.Visa}\n")),
            };
            tar.WriteEntry(entry);
        }

        ScanResult r = Run(t);
        Assert.Equal(1, r.Findings);
        Assert.Equal(0, r.Containers);
        Assert.Equal(1, r.FilesScanned);
    }

    [Fact]
    public void Archive_bytes_are_never_fed_and_the_buffer_is_cleared()
    {
        using var t = new TempFolder();
        // A spanned ZIP is one part of a set: it can't be opened alone, so it's skipped like other archives.
        string path = t.WriteBytes("a.zip", [.. "PK\u0007\u0008"u8, .. Encoding.ASCII.GetBytes($" {TestCards.Visa} ")]);
        using var scanner = new FileScanner();
        int findings = 0;
        FileScanResult result = scanner.Scan(path, _ => findings++, CancellationToken.None);
        Assert.True(result.IsArchive);
        Assert.True(result.IsContainer);
        Assert.Equal(0, findings);
        Assert.True(scanner.Buffer.IndexOfAnyExcept((byte)0) < 0);
    }

    [Fact]
    public void Archives_are_skipped_listed_and_not_counted_as_scanned()
    {
        using var t = new TempFolder();
        string zip = t.WriteBytes("a.zip", [.. "PK\u0007\u0008"u8, .. Encoding.ASCII.GetBytes($" {TestCards.Visa} ")]); // spanned
        string sevenZip = t.WriteBytes("b.7z", [0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C, .. Encoding.ASCII.GetBytes($" {TestCards.Amex} ")]); // gzip is opened now
        string text = t.Write("c.txt", $"plain {TestCards.Mastercard}");
        ScanResult r = Run(t);

        Assert.Equal(ScanStatus.Complete, r.Status);
        Assert.Equal(1, r.Findings);
        Assert.Equal(1, r.FilesScanned);
        Assert.Equal(new FileInfo(text).Length, r.BytesScanned);
        Assert.Equal(2, r.Containers);
        Assert.Equal(0, r.NotScanned);
        List<JsonElement> records = Records(r);
        List<JsonElement> listed = [.. records.Where(e => e.GetProperty("type").GetString() == "not_scanned")];
        Assert.All(listed, e => Assert.Equal("container", e.GetProperty("reason").GetString()));
        Assert.Equal(
            new[] { zip, sevenZip }.Order(StringComparer.Ordinal),
            listed.Select(e => e.GetProperty("path").GetString()).Order(StringComparer.Ordinal));
        Assert.Equal(2, records[^1].GetProperty("containers").GetInt64());
    }

    private static ScanResult Run(TempFolder t) => Scanner.Run(new ScanOptions
    {
        Targets = [t.Data],
        BackgroundMode = false,
        OutputRoot = t.Output,
        RunModeOverride = RunMode.StandardUser,
        BackupRightsOverride = false,
    }, null, CancellationToken.None);

    private static List<JsonElement> Records(ScanResult r) =>
        [.. File.ReadAllLines(r.ReportPath).Select(l => JsonElement.Parse(l))];
}
