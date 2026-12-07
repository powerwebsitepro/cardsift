using Cardsift.Scanning;

namespace Cardsift.Cli.Tests;

public class PauseTests
{
    [Fact]
    public void P_pauses_and_resumes_and_other_keys_do_nothing()
    {
        using var output = new StringWriter();
        var progress = new ConsoleProgress(output);
        using var pause = new ScanPause();

        App.HandleKey(ConsoleKey.X, pause, progress);
        Assert.False(pause.IsPaused);
        Assert.Equal("", output.ToString());

        App.HandleKey(ConsoleKey.P, pause, progress);
        Assert.True(pause.IsPaused);
        Assert.Contains(ConsoleProgress.PausedLine, output.ToString(), StringComparison.Ordinal);

        App.HandleKey(ConsoleKey.P, pause, progress);
        Assert.False(pause.IsPaused);
        Assert.Contains("Resuming...", output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Progress_is_not_shown_while_paused_and_shows_at_once_after()
    {
        using var output = new StringWriter();
        var progress = new ConsoleProgress(output);
        progress.SetPaused(true);
        progress.CurrentFile(@"C:\a.txt", new ScanProgress(0, null, TimeSpan.Zero));
        Assert.DoesNotContain(@"C:\a.txt", output.ToString(), StringComparison.Ordinal);

        progress.SetPaused(false);
        progress.CurrentFile(@"C:\b.txt", new ScanProgress(0, null, TimeSpan.Zero));
        Assert.Contains(@"C:\b.txt", output.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0, "")]
    [InlineData(999, "")]
    [InlineData(45_000, ", paused 45 s")]
    [InlineData(720_000, ", paused 12 min 0 s")]
    public void Summary_mentions_time_paused(int milliseconds, string expected)
    {
        Assert.Equal(expected, App.Paused(TimeSpan.FromMilliseconds(milliseconds)));
    }
}
