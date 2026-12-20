using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using Cardsift.Detection;

namespace Cardsift.Scanning.Tests;

/// <summary>
/// ZIP entries and gzip files whose compressed data turns out damaged part way: everything up to the last 4 KB before
/// the damage is scanned. See ReadEntry in FileScanner.Zip.cs.
/// </summary>
public class DamagedEntryTests
{
    private const int ReadSize = 4096;

    private static readonly int Mb = FileScanner.BufferSize;

    /// <summary>Invalid Deflate data in place of what was compressed after <paramref name="good"/>.</summary>
    private static byte[] Damaged(byte[] good, Func<Stream, Stream> compress)
    {
        using var memory = new MemoryStream();
        int damage;
        using (Stream z = compress(memory))
        {
            z.Write(good);
            z.Flush(); // ends the block: what follows starts a new one
            damage = (int)memory.Length;
            z.Write(Encoding.ASCII.GetBytes(new string('x', 100)));
        }

        byte[] data = memory.ToArray();
        data[damage] = 0x07; // a last block of type 3, which doesn't exist
        return data;
    }

    private static byte[] DamagedGzip(byte[] good) =>
        Damaged(good, m => new GZipStream(m, CompressionLevel.Optimal, leaveOpen: true));

    /// <summary>A ZIP whose first entry, bad.txt, is <paramref name="good"/> and then damaged; after.txt is fine.</summary>
    private static byte[] DamagedZip(byte[] good)
    {
        byte[] deflate = Damaged(good, m => new DeflateStream(m, CompressionLevel.Optimal, leaveOpen: true));
        // Stored first, then marked as compressed: .NET has no way to add data that's already compressed.
        byte[] zip = Zip(("bad.txt", deflate, false), ("after.txt", Encoding.ASCII.GetBytes($"card {TestCards.GeneratedMastercard}"), true));
        int central = zip.AsSpan().LastIndexOf("PK\u0001\u0002"u8);
        central = zip.AsSpan(0, central).LastIndexOf("PK\u0001\u0002"u8);
        foreach ((int method, int size) in new[] { (8, 22), (central + 10, central + 24) })
        {
            BinaryPrimitives.WriteUInt16LittleEndian(zip.AsSpan(method), 8);
            BinaryPrimitives.WriteInt32LittleEndian(zip.AsSpan(size), good.Length + 100);
        }

        return zip;
    }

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

    /// <summary>
    /// Lines of x's, <paramref name="length"/> bytes in all, with a card number in <paramref name="encoding"/> at each
    /// of the offsets. So repetitive that a single large read would return up to 1 MB of it.
    /// </summary>
    private static byte[] TextWithNumbers(Encoding encoding, int length, params int[] offsets)
    {
        int width = encoding.GetByteCount("x");
        char[] text = new char[length / width];
        for (int i = 0; i < text.Length; i++)
        {
            text[i] = i % 80 == 79 ? '\n' : 'x';
        }

        foreach (int offset in offsets)
        {
            $" {TestCards.GeneratedVisa} ".CopyTo(0, text, (offset / width) - 1, 18);
        }

        return encoding.GetBytes(text);
    }

    private static Encoding Named(string name) => name switch
    {
        "utf-16le" => Encoding.Unicode,
        "utf-16be" => Encoding.BigEndianUnicode,
        _ => Encoding.ASCII,
    };

    private static List<FileEvent> Scan(FileScanner scanner, out FileScanResult result)
    {
        var events = new List<FileEvent>();
        result = scanner.ScanEvents("a", events.Add, CancellationToken.None);
        Assert.True(scanner.Buffer.IndexOfAnyExcept((byte)0) < 0, "the read buffer wasn't cleared");
        return events;
    }

    private static List<FileEvent> Scan(byte[] file, out FileScanResult result)
    {
        using var scanner = new FileScanner(_ => new MemoryStream(file, writable: false));
        return Scan(scanner, out result);
    }

    private static List<Finding> Findings(IEnumerable<FileEvent> events, string? entry) =>
        [.. events.Where(e => e.Finding is not null && e.Entry == entry).Select(e => e.Finding!)];

    private static IEnumerable<(long, long?, TextEncodingKind)> Places(IEnumerable<Finding> findings) =>
        findings.Select(f => (f.ByteOffset, (long?)f.Line, f.Encoding));

    public static TheoryData<string, string> KindsAndEncodings()
    {
        var data = new TheoryData<string, string>();
        foreach (string kind in new[] { "gzip", "zip", "gzip in a zip", "zip in a zip" })
        {
            foreach (string encoding in new[] { "utf-8", "utf-16le", "utf-16be" })
            {
                data.Add(kind, encoding);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(KindsAndEncodings))]
    public void Text_before_the_damage_is_scanned(string kind, string encoding)
    {
        // Numbers across reads and across the blocks passed to the detector, and one just before the last 4 KB.
        int good = (2 * Mb) + (Mb / 2);
        byte[] text = TextWithNumbers(Named(encoding), good,
            40, ReadSize - 8, (2 * ReadSize) - 8, ReadSize + (64 << 10) - 8, Mb - 8, 2 * Mb, good - ReadSize - 60);
        (byte[] file, string? entry) = kind switch
        {
            "gzip" => (DamagedGzip(text), (string?)null),
            "zip" => (DamagedZip(text), "bad.txt"),
            "gzip in a zip" => (Zip(("bad.gz", DamagedGzip(text), false)), "bad.gz"),
            _ => (Zip(("inner.zip", DamagedZip(text), false)), "inner.zip > bad.txt"),
        };
        List<FileEvent> events = Scan(file, out FileScanResult result);

        IReadOnlyList<Finding> expected = DetectionSession.Scan(text);
        Assert.Equal(7, expected.Count);
        Assert.Equal(Places(expected), Places(Findings(events, entry)));
        FileEvent damaged = Assert.Single(events, e => e.Finding is null);
        Assert.Equal(NotScannedReason.Damaged, damaged.Reason);
        Assert.Equal(entry, damaged.Entry);
        Assert.True(events.FindLastIndex(e => e.Finding is not null && e.Entry == entry) < events.IndexOf(damaged), "findings come first");
        Assert.Equal(FileOutcome.Scanned, result.Outcome);
        Assert.Equal(kind.StartsWith("zip", StringComparison.Ordinal) ? 1 : 0, result.ArchiveEntries); // after.txt
    }

    [Theory]
    [InlineData("utf-8")]
    [InlineData("utf-16le")]
    [InlineData("utf-16be")]
    public void Everything_read_before_the_damage_reaches_the_report(string encoding)
    {
        // A number every 200 bytes, so some are in the text the detector holds back until more arrives, wherever the
        // last read that worked ends.
        for (int good = Mb; good < Mb + ReadSize; good += 1000)
        {
            byte[] text = TextWithNumbers(Named(encoding), good, [.. Enumerable.Range(1, (good / 200) - 1).Select(i => i * 200)]);
            List<FileEvent> events = Scan(DamagedGzip(text), out FileScanResult result);
            Assert.InRange(result.Bytes, good - ReadSize, good);
            Assert.Equal(Places(DetectionSession.Scan(text.AsSpan(0, (int)result.Bytes))), Places(Findings(events, null)));
        }
    }

    [Fact]
    public void Wrong_checksum_of_a_gzip_leaves_out_at_most_its_last_4_KB()
    {
        // All of it comes out of one large read, which fails at the checksum right after the data.
        byte[] gzip = Gzip(TextWithNumbers(Encoding.ASCII, 20_000, 40, 16_000));
        gzip[^8] ^= 0xFF;
        List<FileEvent> events = Scan(gzip, out FileScanResult result);
        Assert.Equal([40L, 16_000L], Findings(events, null).Select(f => f.ByteOffset));
        Assert.Equal(NotScannedReason.Damaged, events[^1].Reason);
        Assert.Equal(4 * ReadSize, result.Bytes);
    }

    [Theory]
    [InlineData("utf-8", true)]
    [InlineData("utf-16le", true)]
    [InlineData("utf-16be", true)]
    [InlineData("utf-8", false)]
    [InlineData("utf-16le", false)]
    [InlineData("utf-16be", false)]
    public void Numbers_across_reads_are_found_once_in_a_good_entry(string encoding, bool compress)
    {
        // Across the ends of 4 KB reads and 64 KB blocks, counted from the start and from the first 4 KB read.
        int block = 64 << 10;
        int[] ends = [ReadSize, 2 * ReadSize, block, block + ReadSize, 2 * block, (2 * block) + ReadSize, Mb, Mb + ReadSize];
        for (int before = 2; before <= 34; before += 8)
        {
            byte[] text = TextWithNumbers(Named(encoding), Mb + block, [.. ends.Select(e => e - before)]);
            List<FileEvent> events = Scan(Zip(("a.txt", text, compress)), out FileScanResult result);
            Assert.Equal(ends.Length, events.Count);
            Assert.Equal(Places(DetectionSession.Scan(text)), Places(Findings(events, "a.txt")));
            Assert.Equal(text.Length, result.Bytes);
        }
    }

    [Fact]
    public void Text_before_a_disk_read_error_is_scanned_and_the_error_reported()
    {
        // Random hex doesn't compress to almost nothing, so the error comes well after the number.
        string hex = Convert.ToHexString(Enumerable.Range(0, 100_000).Select(i => (byte)((i * 7919) >> 3)).ToArray()).Replace('0', 'x');
        byte[] gzip = Gzip(Encoding.ASCII.GetBytes($"card {TestCards.GeneratedVisa} \n{hex}"));
        using var scanner = new FileScanner(_ => new FailingStream(gzip, gzip.Length / 2));
        List<FileEvent> events = Scan(scanner, out FileScanResult result);
        Assert.Contains(events, e => e.Finding is { ByteOffset: 5 });
        Assert.NotEqual(FileOutcome.Scanned, result.Outcome);
    }

    [Fact]
    public void Text_before_the_expansion_limit_is_scanned()
    {
        byte[] gzip = Gzip(TextWithNumbers(Encoding.ASCII, Mb, 30_000));
        using var scanner = new FileScanner(_ => new MemoryStream(gzip, writable: false)) { ExpansionLimit = (40_000 / gzip.Length) + 1 };
        List<FileEvent> events = Scan(scanner, out FileScanResult result);
        Assert.Equal(30_000, Assert.Single(Findings(events, null)).ByteOffset);
        Assert.Equal(NotScannedReason.ArchiveTooLarge, events[^1].Reason);
        Assert.InRange(result.Bytes, 30_000, gzip.Length * scanner.ExpansionLimit);
    }

    [Fact]
    public void Only_the_first_read_of_an_image_is_decompressed()
    {
        byte[] png = new byte[Mb];
        new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }.CopyTo(png, 0);
        Assert.Empty(Scan(Zip(("a.png", png, true)), out FileScanResult result));
        Assert.Equal(ReadSize, result.Bytes);
    }

    [Fact]
    public void Uncompressed_entry_is_read_in_large_reads()
    {
        // Each read of one goes to the disk; 4 KB at a time, as for compressed data, made large ones 45% slower to scan.
        using var file = new CountingStream(Zip(("a.txt", TextWithNumbers(Encoding.ASCII, 4 * Mb, 40), false)));
        using var scanner = new FileScanner(_ => file);
        Assert.Single(Findings(Scan(scanner, out FileScanResult result), "a.txt"));
        Assert.Equal(4 * Mb, result.Bytes);
        Assert.InRange(file.Reads, 4, 30);
    }

    private sealed class CountingStream(byte[] data) : MemoryStream(data, writable: false)
    {
        public int Reads { get; private set; }

        public override int Read(byte[] buffer, int offset, int count)
        {
            Reads++;
            return base.Read(buffer, offset, count);
        }
    }

    /// <summary>Fails like a bad disk when read past <paramref name="good"/> bytes.</summary>
    private sealed class FailingStream(byte[] data, int good) : MemoryStream(data, writable: false)
    {
        public override int Read(byte[] buffer, int offset, int count) => Position < good
            ? base.Read(buffer, offset, (int)Math.Min(count, good - Position))
            : throw new IOException("bad sector");

        public override int Read(Span<byte> buffer)
        {
            byte[] part = new byte[buffer.Length];
            int n = Read(part, 0, part.Length);
            part.AsSpan(0, n).CopyTo(buffer);
            return n;
        }
    }
}
