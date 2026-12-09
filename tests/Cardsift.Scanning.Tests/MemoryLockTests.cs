namespace Cardsift.Scanning.Tests;

[Collection(WorkingSetTestGroup.Name)] // measures the process-wide working set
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
        using var first = new FileScanner();
        using var second = new FileScanner();
        using var third = new FileScanner();
        using var fourth = new FileScanner();
        Assert.All(new[] { first, second, third, fourth }, s => Assert.True(s.LockedInMemory));
    }

    [Fact]
    public void Scanners_created_on_many_threads_at_once_all_lock_their_buffers()
    {
        // Each thread reads and raises the working set minimum; without one lock around that, two threads could
        // raise it by one buffer between them and one VirtualLock would fail (seen as a flaky test).
        const int Threads = 12;
        for (int round = 0; round < 5; round++)
        {
            var scanners = new FileScanner[Threads];
            using var start = new Barrier(Threads);
            Parallel.For(0, Threads, new ParallelOptions { MaxDegreeOfParallelism = Threads }, i =>
            {
                start.SignalAndWait();
                scanners[i] = new FileScanner();
            });
            bool[] locked = [.. scanners.Select(s => s.LockedInMemory)];
            Array.ForEach(scanners, s => s.Dispose()); // before asserting, so a failure doesn't leave buffers locked
            Assert.All(locked, Assert.True);
        }
    }

    [Fact]
    public void Unlocking_gives_the_working_set_room_back()
    {
        IntPtr process = NativeMethods.GetCurrentProcessHandle();
        for (int i = 0; i < 3; i++)
        {
            new FileScanner().Dispose(); // warm up
        }

        Assert.True(NativeMethods.GetProcessWorkingSetSize(process, out nuint before, out _));
        for (int i = 0; i < 50; i++)
        {
            new FileScanner().Dispose();
        }

        Assert.True(NativeMethods.GetProcessWorkingSetSize(process, out nuint after, out _));
        // Other tests lock buffers in parallel, so allow for a few of theirs; 50 leaked buffers would be 50+ MB.
        Assert.True(after < before + (16u * 1024 * 1024), $"{before} -> {after}");
    }

    [Fact]
    public void Scanners_that_live_side_by_side_all_unlock()
    {
        // Pinned arrays allocated one after another can share a page. Each read buffer must have its pages to itself,
        // or unlocking one would unlock its neighbour's first page and the neighbour's own unlock would fail.
        IntPtr process = NativeMethods.GetCurrentProcessHandle();
        new FileScanner().Dispose(); // warm up
        Assert.True(NativeMethods.GetProcessWorkingSetSize(process, out nuint before, out _));
        for (int round = 0; round < 5; round++)
        {
            FileScanner[] scanners = [.. Enumerable.Range(0, 16).Select(_ => new FileScanner())];
            bool[] locked = [.. scanners.Select(s => s.LockedInMemory)];
            Array.ForEach(scanners, s => s.Dispose());
            Assert.All(locked, Assert.True);
        }

        Assert.True(NativeMethods.GetProcessWorkingSetSize(process, out nuint after, out _));
        Assert.True(after < before + (2u * 1024 * 1024), $"{before} -> {after}"); // 40 leaked buffers would be 40+ MB
    }

    [Fact]
    public void A_scan_on_many_threads_gives_the_working_set_room_back()
    {
        IntPtr process = NativeMethods.GetCurrentProcessHandle();
        using var t = new TempFolder();
        t.Write("a.txt", "nothing");
        ScanResult Scan() => Scanner.Run(new ScanOptions
        {
            Targets = [t.Data],
            BackgroundMode = false,
            OutputRoot = t.Output,
            RunModeOverride = RunMode.StandardUser,
            BackupRightsOverride = false,
            ScanThreads = 8,
        }, null, CancellationToken.None);

        Scan(); // warm up
        Assert.True(NativeMethods.GetProcessWorkingSetSize(process, out nuint before, out _));
        for (int i = 0; i < 10; i++)
        {
            Assert.Equal(1, Scan().FilesScanned);
        }

        Assert.True(NativeMethods.GetProcessWorkingSetSize(process, out nuint after, out _));
        Assert.True(after < before + (16u * 1024 * 1024), $"{before} -> {after}"); // 80 leaked buffers would be 80+ MB
    }
}
