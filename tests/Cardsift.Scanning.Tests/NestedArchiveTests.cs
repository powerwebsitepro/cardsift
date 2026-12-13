using System.Formats.Tar;
using System.IO.Compression;
using System.Text;
using System.Text.Json;

namespace Cardsift.Scanning.Tests;

/// <summary>ZIP and gzip files inside ZIP and gzip files, see FileScanner.Nested.cs.</summary>
public class NestedArchiveTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);

    private static byte[] Text(string s) => Encoding.UTF8.GetBytes(s);

    private static byte[] Zip(params (string Name, byte[] Data, bool Compress)[] entries)
    {
        using var memory = new MemoryStream();
        using (var archive = new ZipArchive(memory, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach ((string name, byte[] data, bool compress) in entries)
            {
                using Stream s = archive.CreateEntry(name, compress ? CompressionLevel.Optimal : CompressionLevel.NoCompression).Open();
                s.Write(data);
            }
        }

        return memory.ToArray();
    }

    private static byte[] Gzip(byte[] data)
    {
        using var memory = new MemoryStream();
        using (var gzip = new GZipStream(memory, CompressionLevel.Optimal, leaveOpen: true))
        {
            gzip.Write(data);
        }

        return memory.ToArray();
    }

    /// <summary>Bytes that don't compress, so a ZIP of them is as large as they are.</summary>
    private static byte[] Noise(int length)
    {
        byte[] bytes = new byte[length];
        new Random(7).NextBytes(bytes);
        for (int i = 0; i < bytes.Length; i++)
        {
            bytes[i] = (byte)('a' + (bytes[i] % 26)); // letters: no digits to find, nothing that looks like another format
        }

        return bytes;
    }

    private static byte[] Card(string number) => Text($"card {number}\n");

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

    private static string? Entry(JsonElement e) => e.TryGetProperty("entry", out JsonElement v) ? v.GetString() : null;

    /// <summary>A scanner that remembers every locked buffer it creates, to check they're all cleared and freed.</summary>
    private static (FileScanner Scanner, List<LockedBuffer> Buffers) Tracked(int nestedLimit = FileScanner.MaxNestedArchive, long expansion = FileScanner.MaxExpansion)
    {
        var buffers = new List<LockedBuffer>();
        var scanner = new FileScanner
        {
            NestedArchiveLimit = nestedLimit,
            ExpansionLimit = expansion,
            CreateLockedBuffer = size =>
            {
                LockedBuffer? b = LockedBuffer.TryCreate(size);
                if (b is not null)
                {
                    buffers.Add(b);
                }

                return b;
            },
        };
        return (scanner, buffers);
    }

    private static void AssertAllCleared(FileScanner scanner, List<LockedBuffer> buffers)
    {
        Assert.True(scanner.Buffer.IndexOfAnyExcept((byte)0) < 0, "read buffer not cleared");
        Assert.All(buffers, b =>
        {
            Assert.True(b.IsDisposed, "locked buffer not freed");
            Assert.True(b.Storage.IndexOfAnyExcept((byte)0) < 0, "locked buffer not cleared");
        });
    }

    [Fact]
    public void Zips_inside_a_zip_are_opened_stored_or_compressed()
    {
        using var t = new TempFolder();
        string path = t.WriteBytes("backup.zip", Zip(
            ("stored.zip", Zip(("a.csv", Text($"id,card\n1,{TestCards.GeneratedVisa}\n"), false)), false),
            ("compressed.zip", Zip(("docs/b.txt", Card(TestCards.GeneratedMastercard), true)), true),
            ("top.txt", Text("nothing here"), true)));
        ScanResult r = Run(t);

        Assert.Equal(ScanStatus.Complete, r.Status);
        Assert.Equal(2, r.Findings);
        Assert.Equal(1, r.FilesScanned);
        Assert.Equal(3, r.ArchivesOpened); // the ZIP on disk and the two inside
        Assert.Equal(3, r.ArchiveEntriesScanned); // a.csv, docs/b.txt, top.txt: not the ZIPs themselves
        Assert.Equal(0, r.Containers);
        Assert.Equal(0, r.NotScanned);

        List<JsonElement> findings = Records(r, "finding");
        Assert.All(findings, f => Assert.Equal(path, f.GetProperty("path").GetString()));
        Assert.Equal(["stored.zip > a.csv", "compressed.zip > docs/b.txt"], findings.Select(Entry));
        Assert.Equal([2L, 1L], findings.Select(f => f.GetProperty("line").GetInt64()));
        Assert.Equal("stored.zip > a.csv", Assert.Single(r.FindingFiles).FirstEntry);
    }

    [Fact]
    public void Word_document_inside_a_zip_is_opened()
    {
        byte[] docx = Zip(
            ("[Content_Types].xml", Text("<?xml version=\"1.0\"?><Types/>"), true),
            ("word/document.xml", Text($"<w:document><w:body><w:p><w:r><w:t>Card {TestCards.GeneratedVisa}</w:t></w:r></w:p></w:body></w:document>"), true));
        using var t = new TempFolder();
        t.WriteBytes("letters.zip", Zip(("2026/letter.docx", docx, true)));
        ScanResult r = Run(t);
        Assert.Equal("2026/letter.docx > word/document.xml", Entry(Assert.Single(Records(r, "finding"))));
    }

    [Fact]
    public void Gzip_inside_a_zip_is_decompressed_and_a_tgz_scanned_raw()
    {
        using var tar = new MemoryStream();
        using (var writer = new TarWriter(tar, leaveOpen: true))
        {
            writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "a.txt") { DataStream = new MemoryStream(Card(TestCards.GeneratedVisa)) });
        }

        using var t = new TempFolder();
        t.WriteBytes("a.zip", Zip(("backup.tgz", Gzip(tar.ToArray()), false), ("logs/app.log.gz", Gzip(Text($"x\ny {TestCards.GeneratedMastercard}\n")), true)));
        ScanResult r = Run(t);

        Assert.Equal(2, r.Findings);
        Assert.Equal(3, r.ArchivesOpened);
        Assert.Equal(2, r.ArchiveEntriesScanned); // each gzip holds one file
        List<JsonElement> findings = Records(r, "finding");
        Assert.Equal(["backup.tgz", "logs/app.log.gz"], findings.Select(Entry)); // a gzip adds no name of its own
        Assert.Equal(2, findings[1].GetProperty("line").GetInt64());
    }

    [Fact]
    public void Zip_inside_a_gzip_is_opened()
    {
        using var t = new TempFolder();
        t.WriteBytes("export.zip.gz", Gzip(Zip(("cards/a.csv", Card(TestCards.GeneratedVisa), true))));
        t.WriteBytes("double.gz", Gzip(Gzip(Card(TestCards.GeneratedMastercard))));
        ScanResult r = Run(t);

        Assert.Equal(2, r.Findings);
        Assert.Equal(4, r.ArchivesOpened);
        Assert.Equal(2, r.ArchiveEntriesScanned);
        Assert.Equal(["cards/a.csv", null], Records(r, "finding").Select(Entry).Order(StringComparer.Ordinal).Reverse());
    }

    [Fact]
    public void Archives_two_levels_down_are_listed_as_containers()
    {
        byte[] innermost = Zip(("c.txt", Card(TestCards.GeneratedVisa), false)); // stored: the number is in its bytes
        using var t = new TempFolder();
        t.WriteBytes("outer.zip", Zip(
            ("middle.zip", Zip(("inner.zip", innermost, false), ("deep.gz", Gzip(Card(TestCards.GeneratedMastercard)), false)), false)));
        t.WriteBytes("outer.gz", Gzip(Gzip(Gzip(Card(TestCards.Amex)))));
        ScanResult r = Run(t);

        Assert.Equal(ScanStatus.Complete, r.Status);
        Assert.Equal(0, r.Findings);
        Assert.Equal(3, r.Containers);
        Assert.Equal(4, r.ArchivesOpened);
        List<JsonElement> listed = Records(r, "not_scanned");
        Assert.All(listed, e => Assert.Equal("container", e.GetProperty("reason").GetString()));
        Assert.Equal(["(none)", "middle.zip > inner.zip", "middle.zip > deep.gz"], listed.Select(e => Entry(e) ?? "(none)")); // outer.gz (no entry) comes first
    }

    [Fact]
    public void Zip_inside_larger_than_the_limit_is_listed_as_a_container()
    {
        byte[] big = Zip(("big.txt", [.. Noise(300_000), .. Card(TestCards.GeneratedVisa)], false));
        using var t = new TempFolder();
        string path = t.WriteBytes("a.zip", Zip(("big.zip", big, false), ("small.zip", Zip(("s.txt", Card(TestCards.GeneratedMastercard), false)), false)));
        (FileScanner scanner, List<LockedBuffer> buffers) = Tracked(nestedLimit: 200_000);
        using (scanner)
        {
            var events = new List<FileEvent>();
            FileScanResult result = scanner.ScanEvents(path, events.Add, CancellationToken.None);

            FileEvent listed = Assert.Single(events, e => e.Finding is null);
            Assert.Equal(NotScannedReason.Container, listed.Reason);
            Assert.Equal("big.zip", listed.Entry);
            Assert.Equal("small.zip > s.txt", Assert.Single(events, e => e.Finding is not null).Entry);
            Assert.Equal(1, result.NestedArchives);
            AssertAllCleared(scanner, buffers);
        }
    }

    [Fact]
    public void Zip_inside_a_gzip_grows_its_buffer_as_it_reads()
    {
        // A gzip doesn't state the size of what's inside, so the buffer starts small and grows.
        byte[] inner = Zip(("big.txt", [.. Noise(3 * FileScanner.BufferSize), .. Card(TestCards.GeneratedVisa)], false));
        using var t = new TempFolder();
        string path = t.WriteBytes("big.zip.gz", Gzip(inner));
        (FileScanner scanner, List<LockedBuffer> buffers) = Tracked();
        using (scanner)
        {
            var events = new List<FileEvent>();
            FileScanResult result = scanner.ScanEvents(path, events.Add, CancellationToken.None);
            Assert.Equal("big.txt", Assert.Single(events).Entry);
            Assert.Equal(1, result.NestedArchives);
            Assert.True(buffers.Count >= 2, $"expected the buffer to grow, {buffers.Count} created");
            AssertAllCleared(scanner, buffers);
        }
    }

    [Fact]
    public void Damaged_zip_inside_is_listed_and_the_next_entry_is_still_read()
    {
        byte[] inner = Zip(("a.txt", Card(TestCards.GeneratedVisa), false));
        using var t = new TempFolder();
        t.WriteBytes("a.zip", Zip(("cut.zip", inner[..(inner.Length / 2)], false), ("fake.gz", [0x1F, 0x8B, 0x08, 0, 0, 0, 0, 0, 0, 0xFF, .. Text("not deflate")], false), ("ok.txt", Card(TestCards.GeneratedMastercard), false)));
        ScanResult r = Run(t);

        Assert.Equal(ScanStatus.Complete, r.Status);
        Assert.Equal("ok.txt", Entry(Assert.Single(Records(r, "finding"))));
        List<JsonElement> damaged = Records(r, "not_scanned");
        Assert.All(damaged, e => Assert.Equal("damaged", e.GetProperty("reason").GetString()));
        Assert.Equal(["cut.zip", "fake.gz"], damaged.Select(Entry));
        Assert.Equal(1, r.ArchivesOpened);
    }

    [Fact]
    public void Expansion_limit_counts_both_levels()
    {
        byte[] inner = Zip(("zeros.bin", new byte[4 * FileScanner.BufferSize], true));
        using var t = new TempFolder();
        string path = t.WriteBytes("bomb.zip", Zip(("inner.zip", inner, true), ("after.txt", Card(TestCards.GeneratedVisa), false)));
        (FileScanner scanner, List<LockedBuffer> buffers) = Tracked(expansion: 10);
        using (scanner)
        {
            var events = new List<FileEvent>();
            FileScanResult result = scanner.ScanEvents(path, events.Add, CancellationToken.None);
            FileEvent stop = Assert.Single(events);
            Assert.Equal(NotScannedReason.ArchiveTooLarge, stop.Reason);
            Assert.Null(stop.Entry);
            Assert.True(result.Bytes <= new FileInfo(path).Length * 10);
            AssertAllCleared(scanner, buffers);
        }
    }

    [Fact]
    public void Zip_of_zips_of_zips_bomb_stops_at_the_second_level()
    {
        // Like 42.zip: each level holds the level below 16 times. The third level isn't opened.
        byte[] level3 = Zip(("zeros.bin", new byte[FileScanner.BufferSize], true));
        byte[] level2 = Zip([.. Enumerable.Range(0, 16).Select(i => ($"l3-{i}.zip", level3, true))]);
        byte[] level1 = Zip([.. Enumerable.Range(0, 16).Select(i => ($"l2-{i}.zip", level2, true))]);
        using var t = new TempFolder();
        t.WriteBytes("42.zip", level1);
        ScanResult r = Run(t);

        Assert.Equal(ScanStatus.Complete, r.Status);
        Assert.Equal(17, r.ArchivesOpened);
        Assert.Equal(256, r.Containers);
        Assert.Equal(0, r.ArchiveEntriesScanned);
    }

    [Fact]
    public void Zip_inside_is_listed_when_memory_cant_be_locked()
    {
        using var t = new TempFolder();
        string path = t.WriteBytes("a.zip", Zip(("inner.zip", Zip(("a.txt", Card(TestCards.GeneratedVisa), false)), false), ("in.gz", Gzip(Card(TestCards.GeneratedVisa)), false)));
        using var scanner = new FileScanner { CreateLockedBuffer = _ => null };
        var events = new List<FileEvent>();
        FileScanResult result = scanner.ScanEvents(path, events.Add, CancellationToken.None);

        Assert.All(events, e => Assert.Equal(NotScannedReason.Container, e.Reason));
        Assert.Equal(["inner.zip", "in.gz"], events.Select(e => e.Entry));
        Assert.Equal(2, result.NestedNotLocked);
        Assert.Equal(0, result.NestedArchives);
        Assert.True(scanner.Buffer.IndexOfAnyExcept((byte)0) < 0);
    }

    [Fact]
    public void Locked_buffers_are_cleared_after_a_cancel_inside()
    {
        using var t = new TempFolder();
        // Data that compresses about as much as real files do: zeros compressed twice would pass the ZIP bomb limit.
        string path = t.WriteBytes("a.zip", Zip(("inner.zip", Zip(("a.txt", [.. Card(TestCards.GeneratedVisa), .. Noise(3 * FileScanner.BufferSize)], true)), true)));
        (FileScanner scanner, List<LockedBuffer> buffers) = Tracked();
        using (scanner)
        using (var cancel = new CancellationTokenSource())
        {
            Assert.Throws<OperationCanceledException>(() => scanner.ScanEvents(path, e => cancel.Cancel(), cancel.Token));
            Assert.NotEmpty(buffers);
            AssertAllCleared(scanner, buffers);
        }
    }

    [Fact]
    public async Task Paused_scan_waits_inside_a_zip_inside()
    {
        using var t = new TempFolder();
        string path = t.WriteBytes("a.zip", Zip(("inner.zip", Zip(("big.txt", Noise(3 * FileScanner.BufferSize), true)), true)));
        using var pause = new ScanPause();
        pause.Pause();
        using var scanner = new FileScanner();
        Task<FileScanResult> scan = Task.Run(() => scanner.ScanEvents(path, _ => { }, CancellationToken.None, pause));
        await Task.Delay(300);
        Assert.False(scan.IsCompleted);
        pause.Resume();
        FileScanResult r = await scan.WaitAsync(Wait);
        Assert.Equal(1, r.ArchiveEntries);
        Assert.Equal(1, r.NestedArchives);
    }

    [Fact]
    public void Damaged_nested_archives_never_crash_the_scanner()
    {
        // 10,000 ZIPs holding a stored ZIP, a compressed ZIP and a gzip, with random bytes changed or cut short. Each
        // must end as scanned or not scanned, never as an unexpected error, with every buffer cleared afterwards.
        byte[] good = Zip(
            ("stored.zip", Zip(("a.txt", Text($"card {TestCards.GeneratedVisa}\n" + new string('x', 2000)), true), ("b.csv", Card(TestCards.GeneratedMastercard), false)), false),
            ("packed.zip", Zip(("c.txt", Card(TestCards.GeneratedVisa), true)), true),
            ("d.gz", Gzip(Text(string.Concat(Enumerable.Range(0, 300).Select(i => $"row {i * 31 % 997}\n")))), false));
        byte[] current = good;
        var buffers = new List<LockedBuffer>();
        using var scanner = new FileScanner(_ => new MemoryStream(current, writable: false))
        {
            CreateLockedBuffer = size =>
            {
                LockedBuffer? b = LockedBuffer.TryCreate(size);
                if (b is not null)
                {
                    buffers.Add(b);
                }

                return b;
            },
        };
        var random = new Random(2026);
        var errors = new List<string>();
        for (int i = 0; i < 10000; i++)
        {
            byte[] zip = (byte[])good.Clone();
            if (random.Next(4) == 0)
            {
                zip = zip[..random.Next(4, zip.Length)];
            }

            for (int k = random.Next(1, 6); k > 0; k--)
            {
                zip[random.Next(zip.Length)] = (byte)random.Next(256);
            }

            current = zip;
            buffers.Clear();
            FileScanResult r = scanner.ScanEvents("m.zip", _ => { }, CancellationToken.None);
            if (r.Outcome == FileOutcome.Error)
            {
                errors.Add($"{i}: {r.Error!.GetType().Name}: {r.Error.Message}");
            }

            Assert.True(scanner.Buffer.IndexOfAnyExcept((byte)0) < 0, $"read buffer not cleared after case {i}");
            Assert.True(buffers.TrueForAll(b => b.IsDisposed && b.Storage.IndexOfAnyExcept((byte)0) < 0), $"locked buffer not cleared after case {i}");
        }

        Assert.True(errors.Count == 0, string.Join("\n", errors.Distinct().Take(20)));
    }
}
