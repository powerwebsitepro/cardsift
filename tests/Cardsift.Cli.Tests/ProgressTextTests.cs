using Cardsift.Scanning;

namespace Cardsift.Cli.Tests;

public class ProgressTextTests
{
    private static readonly TimeSpan Minute = TimeSpan.FromMinutes(1);

    [Fact]
    public void Shows_estimating_until_the_total_is_known()
    {
        Assert.Equal("estimating time left", ProgressText.Status(new ScanProgress(500, null, Minute)));
    }

    [Fact]
    public void Shows_only_the_percentage_in_the_first_30_seconds()
    {
        Assert.Equal("3% done", ProgressText.Status(new ScanProgress(3, 100, TimeSpan.FromSeconds(29))));
        Assert.Null(ProgressText.Remaining(new ScanProgress(3, 100, TimeSpan.FromSeconds(29))));
    }

    [Fact]
    public void Time_left_uses_the_average_speed_so_far()
    {
        // A quarter done after 1 minute: 3 more minutes at the same speed.
        var p = new ScanProgress(25, 100, Minute);
        Assert.Equal(TimeSpan.FromMinutes(3), ProgressText.Remaining(p));
        Assert.Equal("25% done, about 3 min left", ProgressText.Status(p));
    }

    [Fact]
    public void Nothing_done_yet_gives_no_estimate()
    {
        Assert.Equal("0% done", ProgressText.Status(new ScanProgress(0, 100, Minute)));
    }

    [Theory]
    [InlineData(100, 100)]
    [InlineData(150, 100)] // files grew after they were counted
    [InlineData(5, 0)] // nothing to scan was counted
    public void Never_claims_100_percent_before_the_end(long done, long total)
    {
        Assert.StartsWith("99% done", ProgressText.Status(new ScanProgress(done, total, Minute)), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(30, "less than a minute left")]
    [InlineData(61, "about 2 min left")]
    [InlineData(3599, "about 60 min left")]
    [InlineData(3600, "about 1 h 0 min left")]
    [InlineData(7500, "about 2 h 5 min left")]
    [InlineData(100_000, "about 27 h 46 min left")]
    public void Time_left_is_rounded_for_people(int seconds, string expected)
    {
        Assert.Equal(expected, ProgressText.FormatRemaining(TimeSpan.FromSeconds(seconds)));
    }

    [Theory]
    [InlineData(0, "0 s")]
    [InlineData(45, "45 s")]
    [InlineData(723, "12 min 3 s")]
    [InlineData(7500, "2 h 5 min")]
    public void Durations_are_short(int seconds, string expected)
    {
        Assert.Equal(expected, ProgressText.FormatDuration(TimeSpan.FromSeconds(seconds)));
    }

    [Fact]
    public void Time_is_local_date_and_time()
    {
        var time = new DateTimeOffset(2026, 12, 6, 21, 40, 12, TimeZoneInfo.Local.GetUtcOffset(new DateTime(2026, 12, 6, 21, 40, 12)));
        Assert.Equal("2026-12-06 21:40:12", ProgressText.FormatTime(time));
    }

    [Fact]
    public void Progress_line_keeps_the_status_and_the_end_of_the_path()
    {
        Assert.Equal("3% done | C:\\a.txt", ConsoleProgress.Line("3% done", @"C:\a.txt", 80));

        string line = ConsoleProgress.Line("3% done", @"C:\Users\someone\Documents\a\very\long\folder\name\file.txt", 40);
        Assert.Equal(40, line.Length);
        Assert.StartsWith("3% done | ...", line, StringComparison.Ordinal);
        Assert.EndsWith(@"\file.txt", line, StringComparison.Ordinal);

        Assert.Equal(10, ConsoleProgress.Line("estimating time left", @"C:\a.txt", 10).Length);
    }
}
