namespace Cardsift.Scanning.Tests;

[Collection(WorkingSetTestGroup.Name)] // locks memory, which changes the process-wide working set
public class LockedBufferTests
{
    private const int Size = 100_000; // not a whole number of pages

    [Fact]
    public void Both_ways_to_create_one_give_a_locked_page_aligned_buffer()
    {
        using LockedBuffer created = LockedBuffer.Create(Size);
        using LockedBuffer? tried = LockedBuffer.TryCreate(Size);
        Assert.NotNull(tried);
        Assert.All(new[] { created, tried }, b =>
        {
            Assert.True(b.IsLocked);
            Assert.True(b.IsExcludedFromDumps);
            Assert.True(b.Segment.Count >= Size);
            Assert.Equal(0, b.Segment.Count % Environment.SystemPageSize);
            long address = System.Runtime.InteropServices.Marshal.UnsafeAddrOfPinnedArrayElement(b.Segment.Array!, b.Segment.Offset);
            Assert.Equal(0, address % Environment.SystemPageSize);
        });
    }

    [Fact]
    public void Create_gives_a_usable_buffer_that_says_it_isnt_locked_when_windows_refuses()
    {
        // The read buffer: the scan goes on without the lock, and the log says so.
        using LockedBuffer buffer = LockedBuffer.Create(Size, _ => false);
        Assert.False(buffer.IsLocked);
        Assert.True(buffer.IsExcludedFromDumps); // still kept out of crash dumps
        Assert.False(buffer.IsDisposed);

        buffer.Segment.AsSpan().Fill(0xAA);
        buffer.Dispose();
        Assert.True(buffer.Storage.IndexOfAnyExcept((byte)0) < 0, "not cleared");
    }

    [Fact]
    public void TryCreate_gives_nothing_and_cleans_up_when_windows_refuses()
    {
        // Buffers for archives inside archives and PDFs: never handed out unlocked.
        ArraySegment<byte> seen = default;
        Assert.Null(LockedBuffer.TryCreate(Size, segment =>
        {
            seen = segment;
            segment.AsSpan().Fill(0xAA);
            return false;
        }));
        AssertCleanedUp(seen);
    }

    [Fact]
    public void A_buffer_is_cleaned_up_when_locking_throws()
    {
        ArraySegment<byte> seen = default;
        Assert.Throws<InvalidOperationException>(() => LockedBuffer.Create(Size, segment =>
        {
            seen = segment;
            segment.AsSpan().Fill(0xAA);
            throw new InvalidOperationException("simulated");
        }));
        AssertCleanedUp(seen);
    }

    private static void AssertCleanedUp(ArraySegment<byte> segment)
    {
        Assert.True(segment.Count >= Size);
        Assert.True(segment.AsSpan().IndexOfAnyExcept((byte)0) < 0, "not cleared");
        Assert.False(CrashDumps.StopExcluding(segment), "still registered as excluded from crash dumps");
    }
}
