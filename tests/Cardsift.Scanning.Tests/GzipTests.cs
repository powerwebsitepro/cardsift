using System.Buffers.Binary;
using System.Formats.Tar;
using System.IO.Compression;
using System.Text;
using System.Text.Json;

namespace Cardsift.Scanning.Tests;

/// <summary>Reading gzip files (<c>.gz</c>, <c>.tgz</c>), see FileScanner.Gzip.cs.</summary>
public class GzipTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);

    private static byte[] Text(string s) => Encoding.UTF8.GetBytes(s);

    private static byte[] Gzip(byte[] data)
    {
        using var memory = new MemoryStream();
        using (var gzip = new GZipStream(memory, CompressionLevel.Optimal, leaveOpen: true))
        {
            gzip.Write(data);
        }

        return memory.ToArray();
    }

    /// <summary>Text lines that don't compress to almost nothing, so a cut or a change lands in the middle of real data.</summary>
    private static byte[] Lines(int count, string first) =>
        Text(first + "\n" + string.Concat(Enumerable.Range(0, count).Select(i => $"row {i * 7919 % 100003} note {i}\n")));

    private static ScanResult Run(TempFolder t) => Scanner.Run(new ScanOptions
    {
        Targets = [t.Data],
        BackgroundMode = false,
        OutputRoot = t.Output,
        RunModeOverride = RunMode.StandardUser,
        BackupRightsOverride = false,
    }, null, CancellationToken.None);

    private static List<JsonElement> Records(ScanResult r, string type) =>
        [.. File.ReadAllLines(r.ReportPath).Select(l => JsonElement.Parse(l)).Where(e => e.GetProperty("type").GetString() == type)];

    private static bool Clear(FileScanner scanner) => scanner.Buffer.IndexOfAnyExcept((byte)0) < 0;

    [Fact]
    public void Gzip_file_is_decompressed_and_scanned_without_an_entry()
    {
        byte[] data = Text($"id,card\n1,{TestCards.GeneratedVisa}\n");
        using var t = new TempFolder();
        string path = t.WriteBytes("orders.csv.gz", Gzip(data));
        ScanResult r = Run(t);

        Assert.Equal(ScanStatus.Complete, r.Status);
        Assert.Equal(1, r.Findings);
        Assert.Equal(1, r.FilesScanned);
        Assert.Equal(1, r.ArchivesOpened);
        Assert.Equal(1, r.ArchiveEntriesScanned);
        Assert.Equal(data.Length, r.BytesScanned);
        Assert.Equal(0, r.Containers);
        Assert.Equal(0, r.NotScanned);

        JsonElement finding = Assert.Single(Records(r, "finding"));
        Assert.Equal(path, finding.GetProperty("path").GetString());
        Assert.False(finding.TryGetProperty("entry", out _));
        Assert.Equal(2, finding.GetProperty("line").GetInt64()); // counted in the decompressed data
        Assert.Null(Assert.Single(r.FindingFiles).FirstEntry);
    }

    [Fact]
    public void Tar_inside_a_tgz_is_scanned_raw()
    {
        using var tar = new MemoryStream();
        using (var writer = new TarWriter(tar, leaveOpen: true))
        {
            writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "exports/a.txt")
            {
                DataStream = new MemoryStream(Text($"card {TestCards.GeneratedVisa}\n")),
            });
            writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "exports/b.txt")
            {
                DataStream = new MemoryStream(Text($"card {TestCards.GeneratedMastercard}\n")),
            });
        }

        using var t = new TempFolder();
        t.WriteBytes("backup.tgz", Gzip(tar.ToArray()));
        ScanResult r = Run(t);
        Assert.Equal(2, r.Findings);
        Assert.Equal(1, r.ArchivesOpened);
        Assert.Equal(0, r.Containers);
    }

    [Fact]
    public void Gzip_made_of_several_parts_is_read_as_one()
    {
        using var t = new TempFolder();
        t.WriteBytes("log.gz", [.. Gzip(Text($"first {TestCards.GeneratedVisa}\n")), .. Gzip(Text($"second {TestCards.GeneratedMastercard}\n"))]);
        ScanResult r = Run(t);
        Assert.Equal(2, r.Findings);
        Assert.Equal([1L, 2L], Records(r, "finding").Select(f => f.GetProperty("line").GetInt64()));
        Assert.Equal(1, r.ArchiveEntriesScanned);
    }

    [Fact]
    public void Wrong_checksum_is_listed_as_damaged_after_the_start_is_scanned()
    {
        byte[] gz = Gzip(Lines(200_000, $"card {TestCards.GeneratedVisa}"));
        BinaryPrimitives.WriteUInt32LittleEndian(gz.AsSpan(gz.Length - 8), ~BinaryPrimitives.ReadUInt32LittleEndian(gz.AsSpan(gz.Length - 8)));
        using var t = new TempFolder();
        string path = t.WriteBytes("a.gz", gz);
        ScanResult r = Run(t);

        Assert.Equal(ScanStatus.Complete, r.Status);
        Assert.Equal(1, r.Findings); // in the first 1 MB, reported before the checksum at the end is checked
        Assert.Equal(1, r.NotScanned);
        Assert.Equal(1, r.ArchivesOpened);
        Assert.Equal(0, r.ArchiveEntriesScanned);
        JsonElement damaged = Assert.Single(Records(r, "not_scanned"));
        Assert.Equal("damaged", damaged.GetProperty("reason").GetString());
        Assert.Equal(path, damaged.GetProperty("path").GetString());
        Assert.False(damaged.TryGetProperty("entry", out _));
    }

    [Fact]
    public void Gzip_that_cant_be_decompressed_at_all_is_listed_as_damaged()
    {
        using var t = new TempFolder();
        // The gzip signature, then plain text: not Deflate data. Its raw bytes aren't scanned, like other archives.
        string path = t.WriteBytes("fake.tgz", [0x1F, 0x8B, 0x08, 0, 0, 0, 0, 0, 0, 0xFF, .. Text($" {TestCards.GeneratedVisa} ")]);
        ScanResult r = Run(t);

        Assert.Equal(ScanStatus.Complete, r.Status);
        Assert.Equal(0, r.Findings);
        Assert.Equal(0, r.FilesScanned);
        Assert.Equal(0, r.ArchivesOpened);
        Assert.Equal(1, r.NotScanned);
        JsonElement damaged = Assert.Single(Records(r, "not_scanned"));
        Assert.Equal("damaged", damaged.GetProperty("reason").GetString());
        Assert.Equal(path, damaged.GetProperty("path").GetString());
    }

    [Fact]
    public void Gzip_cut_short_is_scanned_up_to_the_cut()
    {
        // A partial download: what arrived is scanned. .NET reports the missing end as the end of the data.
        byte[] gz = Gzip(Lines(200_000, $"card {TestCards.GeneratedVisa}"));
        using var t = new TempFolder();
        t.WriteBytes("partial.gz", gz[..(gz.Length / 2)]);
        ScanResult r = Run(t);

        Assert.Equal(ScanStatus.Complete, r.Status);
        Assert.Equal(1, r.Findings);
        Assert.Equal(1, r.ArchivesOpened);
    }

    [Fact]
    public void Zeros_after_the_gzip_data_are_fine()
    {
        // Some tools pad a .tgz to a whole block with zeros.
        using var t = new TempFolder();
        t.WriteBytes("padded.tgz", [.. Gzip(Text($"card {TestCards.GeneratedVisa}\n")), .. new byte[10240]]);
        ScanResult r = Run(t);
        Assert.Equal(ScanStatus.Complete, r.Status);
        Assert.Equal(1, r.Findings);
        Assert.Equal(0, r.ScanErrors);
    }

    [Fact]
    public void Archive_inside_a_gzip_is_listed_as_a_container_and_not_opened()
    {
        using var zip = new MemoryStream();
        using (var archive = new ZipArchive(zip, ZipArchiveMode.Create, leaveOpen: true))
        {
            using Stream s = archive.CreateEntry("card.txt", CompressionLevel.NoCompression).Open();
            s.Write(Text($"card {TestCards.GeneratedVisa}")); // stored: the number is readable in the ZIP's bytes
        }

        using var t = new TempFolder();
        string zipGz = t.WriteBytes("a.zip.gz", Gzip(zip.ToArray()));
        string gzGz = t.WriteBytes("b.gz.gz", Gzip(Gzip(Text($"card {TestCards.GeneratedMastercard}"))));
        ScanResult r = Run(t);

        Assert.Equal(ScanStatus.Complete, r.Status);
        Assert.Equal(0, r.Findings);
        Assert.Equal(2, r.Containers);
        Assert.Equal(2, r.ArchivesOpened);
        Assert.Equal(0, r.ArchiveEntriesScanned);
        List<JsonElement> listed = Records(r, "not_scanned");
        Assert.All(listed, e => Assert.Equal("container", e.GetProperty("reason").GetString()));
        Assert.All(listed, e => Assert.False(e.TryGetProperty("entry", out _)));
        Assert.Equal(new[] { zipGz, gzGz }.Order(StringComparer.Ordinal), listed.Select(e => e.GetProperty("path").GetString()).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void Image_inside_a_gzip_is_skipped()
    {
        byte[] png = [0x89, .. "PNG\r\n\u001A\n"u8, .. Text($" {TestCards.GeneratedVisa} ")];
        using var t = new TempFolder();
        t.WriteBytes("photo.png.gz", Gzip(png));
        ScanResult r = Run(t);
        Assert.Equal(0, r.Findings);
        Assert.Equal(0, r.ArchiveEntriesScanned);
        Assert.Empty(Records(r, "not_scanned"));
    }

    [Fact]
    public void Read_buffer_is_cleared_after_a_gzip_and_after_a_damaged_one()
    {
        using var t = new TempFolder();
        string good = t.WriteBytes("a.gz", Gzip(Text($"card {TestCards.GeneratedVisa}")));
        byte[] bad = Gzip(Lines(200_000, $"card {TestCards.GeneratedVisa}"));
        bad[bad.Length - 8] ^= 0xFF;
        string damaged = t.WriteBytes("b.gz", bad);
        using var scanner = new FileScanner();

        var events = new List<FileEvent>();
        FileScanResult result = scanner.ScanEvents(good, events.Add, CancellationToken.None);
        Assert.True(result.IsOpenedArchive);
        Assert.Equal(1, result.ArchiveEntries);
        Assert.NotNull(Assert.Single(events).Finding);
        Assert.True(Clear(scanner));

        events.Clear();
        scanner.ScanEvents(damaged, events.Add, CancellationToken.None);
        Assert.Equal(NotScannedReason.Damaged, events[^1].Reason);
        Assert.True(Clear(scanner));
    }

    [Fact]
    public void Reading_stops_at_the_expansion_limit()
    {
        using var t = new TempFolder();
        string path = t.WriteBytes("bomb.gz", Gzip([.. new byte[4 * FileScanner.BufferSize], .. Text($" {TestCards.GeneratedVisa}")]));
        using var scanner = new FileScanner { ExpansionLimit = 10 };
        var events = new List<FileEvent>();
        FileScanResult result = scanner.ScanEvents(path, events.Add, CancellationToken.None);

        Assert.Equal(FileOutcome.Scanned, result.Outcome);
        Assert.Equal(0, result.ArchiveEntries);
        FileEvent stop = Assert.Single(events);
        Assert.Equal(NotScannedReason.ArchiveTooLarge, stop.Reason);
        Assert.Null(stop.Entry);
        Assert.True(result.Bytes <= new FileInfo(path).Length * 10);
        Assert.True(Clear(scanner));
    }

    [Fact]
    public void Real_gzip_of_zeros_stays_under_the_default_limit()
    {
        byte[] zeros = new byte[32 * FileScanner.BufferSize];
        using var t = new TempFolder();
        string path = t.WriteBytes("zeros.gz", Gzip([.. zeros, .. Text($" {TestCards.GeneratedVisa}")]));
        using var scanner = new FileScanner();
        var events = new List<FileEvent>();
        FileScanResult result = scanner.ScanEvents(path, events.Add, CancellationToken.None);
        Assert.NotNull(Assert.Single(events).Finding);
        Assert.Equal(zeros.Length + 17, result.Bytes);
    }

    [Fact]
    public void Cancelling_inside_a_gzip_stops_the_scan()
    {
        using var t = new TempFolder();
        string path = t.WriteBytes("a.gz", Gzip(new byte[3 * FileScanner.BufferSize]));
        using var scanner = new FileScanner();
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        Assert.Throws<OperationCanceledException>(() => scanner.ScanEvents(path, _ => { }, cancel.Token));
        Assert.True(Clear(scanner));
    }

    [Fact]
    public async Task Paused_scan_waits_inside_a_gzip()
    {
        using var t = new TempFolder();
        string path = t.WriteBytes("a.gz", Gzip(new byte[3 * FileScanner.BufferSize]));
        using var pause = new ScanPause();
        pause.Pause();
        using var scanner = new FileScanner();
        Task<FileScanResult> scan = Task.Run(() => scanner.ScanEvents(path, _ => { }, CancellationToken.None, pause));
        await Task.Delay(300);
        Assert.False(scan.IsCompleted);
        pause.Resume();
        FileScanResult r = await scan.WaitAsync(Wait);
        Assert.Equal(3 * FileScanner.BufferSize, r.Bytes);
    }

    [Fact]
    public void Damaged_gzips_never_crash_the_scanner()
    {
        // 10,000 gzip files with random bytes changed or cut short. Each must end as scanned or not scanned, never as
        // an unexpected error (a scan_error), and the read buffer must be clear afterwards.
        byte[] good = Gzip(Text($"card {TestCards.GeneratedVisa}\n" + string.Concat(Enumerable.Range(0, 400).Select(i => $"row {i * 31 % 997}\n"))));
        byte[] current = good;
        using var scanner = new FileScanner(_ => new MemoryStream(current, writable: false)); // from memory: no antivirus check per file
        var random = new Random(2026);
        var errors = new List<string>();
        for (int i = 0; i < 10000; i++)
        {
            byte[] gz = (byte[])good.Clone();
            if (random.Next(4) == 0)
            {
                gz = gz[..random.Next(4, gz.Length)];
            }

            for (int k = random.Next(1, 6); k > 0; k--)
            {
                gz[random.Next(3, gz.Length)] = (byte)random.Next(256); // keep the signature, so it's read as gzip
            }

            current = gz;
            FileScanResult r = scanner.ScanEvents("m.gz", _ => { }, CancellationToken.None);
            if (r.Outcome == FileOutcome.Error)
            {
                errors.Add($"{i}: {r.Error!.GetType().Name}: {r.Error.Message}");
            }

            Assert.True(Clear(scanner),
                $"buffer not cleared after case {i}: {r.Outcome} {r.Reason} bytes={r.Bytes} first dirty={scanner.Buffer.IndexOfAnyExcept((byte)0)} length={gz.Length}");
        }

        Assert.True(errors.Count == 0, string.Join("\n", errors.Distinct().Take(20)));
    }
}
