using Cardsift.Scanning;

namespace Cardsift.Cli.Tests;

public class SpeedTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 7, 19, 0, 0, TimeSpan.FromHours(-5));

    private static ScanResult Result(TimeSpan took, long bytes, TimeSpan paused) => new()
    {
        ReportPath = "r",
        LogPath = "l",
        Started = Start,
        Finished = Start + took,
        BytesScanned = bytes,
        PausedTime = paused,
    };

    [Fact]
    public void Speed_leaves_out_time_paused()
    {
        // 10 minutes in all, 5 of them paused: 600 MB in 300 s is 2 MB/s.
        ScanResult r = Result(TimeSpan.FromMinutes(10), 600L * 1024 * 1024, TimeSpan.FromMinutes(5));
        Assert.Equal(TimeSpan.FromMinutes(5), r.ActiveTime);
        Assert.Equal(" at 2.0 MB/s", App.Speed(r));
    }

    [Fact]
    public void Speed_is_left_out_when_the_scan_took_under_a_second()
    {
        Assert.Equal("", App.Speed(Result(TimeSpan.FromMilliseconds(900), 1000, TimeSpan.Zero)));
        Assert.Equal(0, Result(TimeSpan.FromSeconds(5), 1000, TimeSpan.FromSeconds(4.5)).BytesPerSecond);
    }

    [Fact]
    public void Active_time_is_never_negative()
    {
        Assert.Equal(TimeSpan.Zero, Result(TimeSpan.FromSeconds(1), 0, TimeSpan.FromSeconds(2)).ActiveTime);
    }
}
