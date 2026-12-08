using System.Text;
using Cardsift.Detection;

namespace Cardsift.Scanning.Tests;

public class FileScannerTests
{
    [Fact]
    public void Buffer_is_cleared_after_each_file()
    {
        using var t = new TempFolder();
        string path = t.Write("a.txt", $"data {TestCards.Visa} more");
        using var scanner = new FileScanner();
        var findings = new List<Finding>();
        FileScanResult r = scanner.Scan(path, findings.Add, CancellationToken.None);
        Assert.Equal(FileOutcome.Scanned, r.Outcome);
        Assert.Single(findings);
        Assert.True(scanner.Buffer.IndexOfAnyExcept((byte)0) < 0);
    }

    [Fact]
    public void Buffer_is_cleared_when_reading_fails_part_way()
    {
        using var scanner = new FileScanner(_ => new FailingStream(Encoding.ASCII.GetBytes($"x {TestCards.Visa} y")));
        FileScanResult r = scanner.Scan("C:\\fake.txt", _ => { }, CancellationToken.None);
        Assert.Equal(FileOutcome.NotScanned, r.Outcome);
        Assert.Equal(NotScannedReason.ReadError, r.Reason);
        Assert.True(scanner.Buffer.IndexOfAnyExcept((byte)0) < 0);
    }

    [Fact]
    public void Unexpected_exception_is_an_error_not_a_crash()
    {
        using var scanner = new FileScanner(_ => throw new InvalidOperationException("boom"));
        FileScanResult r = scanner.Scan("C:\\fake.txt", _ => { }, CancellationToken.None);
        Assert.Equal(FileOutcome.Error, r.Outcome);
        Assert.IsType<InvalidOperationException>(r.Error);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Cancellation_and_out_of_memory_are_not_file_errors(bool whileOpening)
    {
#pragma warning disable CA2201 // stands in for the runtime running out of memory
        foreach (Exception ex in new Exception[] { new OperationCanceledException(), new OutOfMemoryException() })
#pragma warning restore CA2201
        {
            using var scanner = whileOpening
                ? new FileScanner(_ => throw ex)
                : new FileScanner(_ => new ThrowingStream(ex));
            Assert.Throws(ex.GetType(), () => scanner.Scan(@"C:\fake.txt", _ => { }, CancellationToken.None));
        }
    }

    private sealed class ThrowingStream(Exception ex) : MemoryStream
    {
        public override int Read(byte[] buffer, int offset, int count) => throw ex;

        public override int Read(Span<byte> buffer) => throw ex;
    }

    [Fact]
    public void Data_from_a_previous_file_never_appears_in_the_next()
    {
        using var t = new TempFolder();
        // A large file with a card number near the end of the first buffer, then a short clean file.
        var big = new byte[FileScanner.BufferSize + 500];
        big.AsSpan().Fill((byte)'.');
        Encoding.ASCII.GetBytes(TestCards.Visa).CopyTo(big, FileScanner.BufferSize - 100);
        string first = t.WriteBytes("big.txt", big);
        string second = t.Write("small.txt", "short clean file");

        using var scanner = new FileScanner();
        var findings = new List<Finding>();
        scanner.Scan(first, findings.Add, CancellationToken.None);
        Assert.Single(findings);
        findings.Clear();
        scanner.Scan(second, findings.Add, CancellationToken.None);
        Assert.Empty(findings);
    }

    [Fact]
    public void Missing_file_is_disappeared()
    {
        using var scanner = new FileScanner();
        FileScanResult r = scanner.Scan(Path.Join(Path.GetTempPath(), Guid.NewGuid().ToString("N")), _ => { }, CancellationToken.None);
        Assert.Equal(NotScannedReason.Disappeared, r.Reason);
    }

    [Fact]
    public void Bytes_are_counted_across_buffers()
    {
        using var t = new TempFolder();
        string path = t.WriteBytes("big.bin", new byte[FileScanner.BufferSize + 123]);
        using var scanner = new FileScanner();
        FileScanResult r = scanner.Scan(path, _ => { }, CancellationToken.None);
        Assert.Equal(FileScanner.BufferSize + 123, r.Bytes);
    }

    [Fact]
    public void Empty_file_is_scanned_and_is_not_a_container()
    {
        using var t = new TempFolder();
        string path = t.WriteBytes("empty.zip", []);
        using var scanner = new FileScanner();
        FileScanResult r = scanner.Scan(path, _ => { }, CancellationToken.None);
        Assert.Equal(FileOutcome.Scanned, r.Outcome);
        Assert.False(r.IsContainer);
        Assert.Equal(0, r.Bytes);
    }

    [Fact]
    public void Cancelling_reports_what_was_found_so_far_then_stops()
    {
        using var t = new TempFolder();
        var big = new byte[FileScanner.BufferSize * 2];
        big.AsSpan().Fill((byte)'.');
        Encoding.ASCII.GetBytes(TestCards.Visa).CopyTo(big, 100);
        string path = t.WriteBytes("big.txt", big);
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        using var scanner = new FileScanner();
        var findings = new List<Finding>();
        Assert.Throws<OperationCanceledException>(() => scanner.Scan(path, findings.Add, cancel.Token));
        Assert.Single(findings);
        Assert.True(scanner.Buffer.IndexOfAnyExcept((byte)0) < 0);
    }

    [Fact]
    public void File_open_for_delete_by_another_program_is_still_read()
    {
        // Some programs open files with delete access (for example to remove them when closed).
        using var t = new TempFolder();
        string path = t.Write("open.txt", TestCards.Visa);
        using var other = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
            4096, FileOptions.DeleteOnClose);
        using var scanner = new FileScanner();
        var findings = new List<Finding>();
        FileScanResult r = scanner.Scan(path, findings.Add, CancellationToken.None);
        Assert.Equal(FileOutcome.Scanned, r.Outcome);
        Assert.Single(findings);
    }

    private sealed class FailingStream(byte[] first) : Stream
    {
        private bool _served;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_served)
            {
                throw new IOException("The device is not ready.");
            }

            _served = true;
            first.CopyTo(buffer, offset);
            return first.Length;
        }
    }
}
