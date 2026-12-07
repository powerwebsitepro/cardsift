using Cardsift.Scanning;

namespace Cardsift.Cli.Tests;

public class CliTests
{
    private const string Visa = "4111111111111111";

    [Fact]
    public void Parses_targets_exclusions_and_flags()
    {
        (CliOptions o, string? error) = CliOptions.Parse([@"C:\a", "--exclude", @"C:\a\b", "--fast", "--exclude", @"C:\c", @"C:\d"]);
        Assert.Null(error);
        Assert.Equal([@"C:\a", @"C:\d"], o.Targets);
        Assert.Equal([@"C:\a\b", @"C:\c"], o.Exclusions);
        Assert.True(o.Fast);
    }

    [Theory]
    [InlineData("--bogus")]
    [InlineData("--exclude")]
    public void Bad_arguments_are_errors(string arg)
    {
        Assert.NotNull(CliOptions.Parse([arg]).Error);
    }

    [Fact]
    public void Bad_arguments_exit_with_3()
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        Assert.Equal(3, App.Run(["--bogus"], output, error, CancellationToken.None));
        Assert.Contains("Unknown option", error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Other_drive_exits_with_3()
    {
        using var error = new StringWriter();
        Assert.Equal(3, App.Run([@"D:\x"], TextWriter.Null, error, CancellationToken.None));
        Assert.Contains("Only folders and files on C:", error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Help_and_version_exit_with_0()
    {
        using var help = new StringWriter();
        Assert.Equal(0, App.Run(["--help"], help, TextWriter.Null, CancellationToken.None));
        Assert.Contains("Usage: cardsift", help.ToString(), StringComparison.Ordinal);
        using var version = new StringWriter();
        Assert.Equal(0, App.Run(["--version"], version, TextWriter.Null, CancellationToken.None));
        // The release workflow builds with the version from the tag, so don't hard-code it here.
        Assert.Equal($"cardsift {Scanner.Version}", version.ToString().Trim());
        Assert.Matches(@"^\d+\.\d+\.\d+(-[0-9A-Za-z.]+)?$", Scanner.Version);
    }

    [Fact]
    public void Scan_finds_card_data_and_console_has_no_full_number()
    {
        string root = Path.Join(Path.GetTempPath(), "cardsift-cli-tests", Guid.NewGuid().ToString("N"));
        string data = Path.Join(root, "data");
        Directory.CreateDirectory(data);
        File.WriteAllText(Path.Join(data, $"{Visa}.txt"), $"card {Visa}");
        try
        {
            using var output = new StringWriter();
            int code = App.Run([data, "--fast"], output, TextWriter.Null, CancellationToken.None,
                outputRoot: Path.Join(root, "out"), runMode: RunMode.StandardUser, showProgress: true);
            string text = output.ToString();
            Assert.Equal(1, code);
            Assert.Contains("Card data found:  1", text, StringComparison.Ordinal);
            Assert.Contains("Limited scan", text, StringComparison.Ordinal);
            Assert.Contains("Scan started:", text, StringComparison.Ordinal);
            Assert.Matches(@"Finished: +\d{4}-\d\d-\d\d \d\d:\d\d:\d\d \(took \d+ s\)", text);
            Assert.DoesNotContain(Visa, text, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(0, "0 B")]
    [InlineData(1536, "1.5 KB")]
    [InlineData(3L * 1024 * 1024 * 1024, "3.0 GB")]
    public void Formats_bytes(long bytes, string expected)
    {
        Assert.Equal(expected, App.FormatBytes(bytes));
    }
}
