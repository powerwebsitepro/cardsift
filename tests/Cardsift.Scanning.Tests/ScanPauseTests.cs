using System.Text.Json;

namespace Cardsift.Scanning.Tests;

public class ScanPauseTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);

    [Fact]
    public void Toggle_pauses_and_resumes_and_counts_paused_time()
    {
        using var pause = new ScanPause();
        Assert.False(pause.IsPaused);
        Assert.True(pause.Toggle());
        Assert.True(pause.IsPaused);
        pause.Pause(); // already paused: no change
        Thread.Sleep(50);
        Assert.False(pause.Toggle());
        Assert.False(pause.IsPaused);
        pause.Resume(); // not paused: no change
        TimeSpan paused = pause.PausedTime;
        Assert.True(paused >= TimeSpan.FromMilliseconds(40), paused.ToString());
        Thread.Sleep(50);
        Assert.Equal(paused, pause.PausedTime); // not counting while running
    }

    [Fact]
    public void Running_scan_does_not_wait()
    {
        using var pause = new ScanPause();
        pause.WaitWhilePaused(CancellationToken.None); // returns at once
    }

    [Fact]
    public void Stopping_a_paused_scan_cancels_the_wait()
    {
        using var pause = new ScanPause();
        pause.Pause();
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        Assert.ThrowsAny<OperationCanceledException>(() => pause.WaitWhilePaused(cancel.Token));
    }

    private static Task<ScanResult> Start(TempFolder t, ScanPause pause, CancellationToken cancellation = default) =>
        Task.Run(() => Scanner.Run(new ScanOptions
        {
            Targets = [t.Data],
            BackgroundMode = false,
            OutputRoot = t.Output,
            RunModeOverride = RunMode.StandardUser,
            BackupRightsOverride = false,
            Pause = pause,
        }, null, cancellation));

    [Fact]
    public async Task Paused_scan_waits_then_finishes_and_records_the_paused_time()
    {
        using var t = new TempFolder();
        t.Write("a.txt", TestCards.Visa);
        using var pause = new ScanPause();
        pause.Pause();
        Task<ScanResult> scan = Start(t, pause);
        await Task.Delay(1200);
        Assert.False(scan.IsCompleted);

        pause.Resume();
        ScanResult r = await scan.WaitAsync(Wait);
        Assert.Equal(ScanStatus.Complete, r.Status);
        Assert.Equal(1, r.Findings);
        Assert.True(r.PausedTime >= TimeSpan.FromSeconds(1), r.PausedTime.ToString());
        JsonElement summary = JsonElement.Parse(File.ReadAllLines(r.ReportPath)[^1]);
        Assert.True(summary.GetProperty("paused_seconds").GetInt64() >= 1);
        Assert.True(summary.GetProperty("active_seconds").GetInt64() >= 0);
        Assert.Matches(@"; paused [1-9]\d* s", File.ReadAllText(r.LogPath));
    }

    [Fact]
    public async Task Stopping_a_paused_scan_interrupts_it()
    {
        using var t = new TempFolder();
        t.Write("a.txt", TestCards.Visa);
        using var pause = new ScanPause();
        pause.Pause();
        using var cancel = new CancellationTokenSource();
        Task<ScanResult> scan = Start(t, pause, cancel.Token);
        await Task.Delay(200);
        cancel.Cancel();
        ScanResult r = await scan.WaitAsync(Wait);
        Assert.Equal(ScanStatus.Interrupted, r.Status);
        Assert.Equal(0, r.FilesScanned);
    }

    [Fact]
    public async Task Large_file_pauses_between_reads()
    {
        using var t = new TempFolder();
        string path = t.WriteBytes("big.bin", new byte[FileScanner.BufferSize * 3]);
        using var pause = new ScanPause();
        pause.Pause();
        using var scanner = new FileScanner();
        Task<FileScanResult> scan = Task.Run(() => scanner.Scan(path, _ => { }, CancellationToken.None, pause));
        await Task.Delay(300);
        Assert.False(scan.IsCompleted);
        pause.Resume();
        FileScanResult r = await scan.WaitAsync(Wait);
        Assert.Equal(FileScanner.BufferSize * 3, r.Bytes);
    }
}
