namespace Cardsift.Scanning.Tests;

public class MemoryLockTests
{
    [Fact]
    public void Read_buffer_is_locked_in_ram_while_the_scanner_lives()
    {
        using var scanner = new FileScanner();
        Assert.True(scanner.LockedInMemory);
    }

    [Fact]
    public void A_buffer_can_be_locked_and_unlocked()
    {
        byte[] buffer = GC.AllocateArray<byte>(256 * 1024, pinned: true);
        Assert.True(MemoryLock.TryLock(buffer));
        Assert.True(MemoryLock.Unlock(buffer));
        Assert.False(MemoryLock.Unlock(buffer)); // already unlocked
    }

    [Fact]
    public void Several_scanners_can_lock_their_buffers_at_once()
    {
        var scanners = Enumerable.Range(0, 4).Select(_ => new FileScanner()).ToList();
        try
        {
            Assert.All(scanners, s => Assert.True(s.LockedInMemory));
        }
        finally
        {
            scanners.ForEach(s => s.Dispose());
        }
    }
}
