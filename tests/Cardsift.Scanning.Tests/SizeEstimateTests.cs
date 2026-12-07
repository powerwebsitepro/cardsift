namespace Cardsift.Scanning.Tests;

public class SizeEstimateTests
{
    [Fact]
    public void Total_is_the_size_of_the_files_the_scan_will_read()
    {
        using var t = new TempFolder();
        t.WriteBytes("a.bin", new byte[1000]);
        t.WriteBytes(@"sub\b.bin", new byte[234]);
        t.WriteBytes(@"skip\c.bin", new byte[5000]); // excluded
        string cloud = t.WriteBytes("cloud.bin", new byte[7000]); // cloud-only: never read
        File.SetAttributes(cloud, FileAttributes.Offline);

        using var estimate = SizeEstimate.Start([t.Data], [Path.Join(t.Data, "skip")], CancellationToken.None);
        Assert.True(estimate.WaitForTotal(TimeSpan.FromSeconds(30)));
        Assert.Equal(1234, estimate.Total);
    }

    [Fact]
    public void Single_file_target_counts_that_file()
    {
        using var t = new TempFolder();
        string file = t.WriteBytes("a.bin", new byte[42]);
        using var estimate = SizeEstimate.Start([file], [], CancellationToken.None);
        Assert.True(estimate.WaitForTotal(TimeSpan.FromSeconds(30)));
        Assert.Equal(42, estimate.Total);
    }

    [Fact]
    public void Cancelled_count_has_no_total_and_disposes_cleanly()
    {
        using var t = new TempFolder();
        t.WriteBytes("a.bin", new byte[10]);
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        using var estimate = SizeEstimate.Start([t.Data], [], cancel.Token);
        estimate.WaitForTotal(TimeSpan.FromSeconds(30));
        Assert.Null(estimate.Total);
        estimate.Dispose(); // disposing early is harmless (and `using` disposes again)
    }

    private sealed class Recorder : IScanProgress
    {
        public List<ScanProgress> Seen { get; } = [];

        public void CurrentFile(string redactedPath, ScanProgress progress) => Seen.Add(progress);
    }

    [Fact]
    public void Scan_reports_bytes_done_in_file_order_and_its_start_and_end_times()
    {
        using var t = new TempFolder();
        t.WriteBytes("a.bin", new byte[100]);
        t.WriteBytes("b.bin", new byte[100]);
        t.WriteBytes("c.bin", new byte[100]);
        var recorder = new Recorder();
        DateTimeOffset before = DateTimeOffset.Now;
        ScanResult r = Scanner.Run(new ScanOptions
        {
            Targets = [t.Data],
            BackgroundMode = false,
            OutputRoot = t.Output,
            RunModeOverride = RunMode.StandardUser,
        }, recorder, CancellationToken.None);

        // Before each file: the sizes of the files before it.
        Assert.Equal([0L, 100L, 200L], recorder.Seen.Select(p => p.BytesDone));
        Assert.All(recorder.Seen, p => Assert.True(p.BytesTotal is null or 300));
        Assert.True(r.Started >= before.AddSeconds(-1));
        Assert.True(r.Finished >= r.Started);
    }
}
