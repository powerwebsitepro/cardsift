using System.Reflection;
using System.Runtime.CompilerServices;
using Cardsift.Detection;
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
    public void Threads_default_to_null_and_can_be_set()
    {
        Assert.Null(CliOptions.Parse([@"C:\a"]).Options.Threads);
        (CliOptions o, string? error) = CliOptions.Parse(["--threads", "8", @"C:\a"]);
        Assert.Null(error);
        Assert.Equal(8, o.Threads);
        Assert.Equal([@"C:\a"], o.Targets);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("17")]
    [InlineData("-1")]
    [InlineData("four")]
    [InlineData("")]
    public void Bad_thread_counts_are_errors(string value)
    {
        Assert.Contains("--threads needs a number from 1 to 16", CliOptions.Parse(["--threads", value]).Error, StringComparison.Ordinal);
    }

    [Fact]
    public void Threads_without_a_number_is_an_error()
    {
        Assert.NotNull(CliOptions.Parse(["--threads"]).Error);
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
        Assert.Contains("P pauses and resumes", help.ToString(), StringComparison.Ordinal);
        using var version = new StringWriter();
        Assert.Equal(0, App.Run(["--version"], version, TextWriter.Null, CancellationToken.None));
        // The release workflow builds with the version from the tag, so don't hard-code it here.
        Assert.Equal($"cardsift {Scanner.Version}", version.ToString().Trim());
        Assert.Matches(@"^\d+\.\d+\.\d+(-[0-9A-Za-z.]+)?$", Scanner.Version);
    }

    [Fact]
    public void Program_uses_only_the_public_api_of_the_scanning_library()
    {
        // A GUI must be able to replace the command line without access to the library's internals.
        string program = typeof(App).Assembly.GetName().Name!;
        Assert.DoesNotContain(typeof(Scanner).Assembly.GetCustomAttributes<InternalsVisibleToAttribute>(),
            a => string.Equals(new AssemblyName(a.AssemblyName).Name, program, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Console_shows_pdfs_opened_and_the_page_of_a_finding()
    {
        string root = Path.Join(Path.GetTempPath(), "cardsift-cli-tests", Guid.NewGuid().ToString("N"));
        string data = Path.Join(root, "data");
        Directory.CreateDirectory(data);
        string content = $"BT /F1 12 Tf 72 720 Td ({Visa}) Tj ET";
        File.WriteAllText(Path.Join(data, "doc.pdf"), "%PDF-1.4\n1 0 obj <</Type /Catalog /Pages 2 0 R>> endobj\n"
            + "2 0 obj <</Type /Pages /Count 1 /Kids [3 0 R]>> endobj\n3 0 obj <</Type /Page /Parent 2 0 R /Contents 4 0 R>> endobj\n"
            + $"4 0 obj <</Length {content.Length}>>\nstream\n{content}\nendstream\nendobj\n");
        try
        {
            using var output = new StringWriter();
            App.Run([data, "--fast"], output, TextWriter.Null, CancellationToken.None,
                outputRoot: Path.Join(root, "out"), runMode: RunMode.StandardUser, showProgress: false);
            string text = output.ToString();
            Assert.Contains("PDFs:             1 opened (1 page scanned)", text, StringComparison.Ordinal);
            Assert.Contains("doc.pdf > page 1: 1 (test numbers, first: 411111******1111, line 1)", text, StringComparison.Ordinal);
            Assert.Contains("Containers:       0 (7z, RAR, ...: files inside not opened)", text, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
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
            Assert.Contains("Card data found:  1 in 1 file (1 test number)", text, StringComparison.Ordinal);
            Assert.Contains("411111******1111.txt: 1 (test numbers, first: 411111******1111, line 1)", text, StringComparison.Ordinal);
            Assert.Contains("Limited scan", text, StringComparison.Ordinal);
            Assert.Contains("Scan started:", text, StringComparison.Ordinal);
            Assert.Contains("Run as:           standard user (limited scan", text, StringComparison.Ordinal);
            Assert.Contains("Images:           0 (", text, StringComparison.Ordinal);
            Assert.Contains("Videos:           0 (", text, StringComparison.Ordinal);
            Assert.Contains("Audio:            0 (", text, StringComparison.Ordinal);
            Assert.Contains("Fonts:            0 (", text, StringComparison.Ordinal);
            Assert.Matches(@"Finished: +\d{4}-\d\d-\d\d \d\d:\d\d:\d\d \(took \d+ s\)", text);
            Assert.DoesNotContain(Visa, text, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Summary_lists_at_most_20_files_with_findings()
    {
        string root = Path.Join(Path.GetTempPath(), "cardsift-cli-tests", Guid.NewGuid().ToString("N"));
        string data = Path.Join(root, "data");
        Directory.CreateDirectory(data);
        for (int i = 0; i < 23; i++)
        {
            File.WriteAllText(Path.Join(data, $"f{i:00}.txt"), $"{Visa}\n{Visa}\n");
        }

        File.WriteAllText(Path.Join(data, "clean.txt"), "nothing here");
        try
        {
            using var output = new StringWriter();
            App.Run([data, "--fast"], output, TextWriter.Null, CancellationToken.None,
                outputRoot: Path.Join(root, "out"), runMode: RunMode.StandardUser, showProgress: false);
            string text = output.ToString();
            Assert.Contains("Card data found:  46 in 23 files (46 test numbers)", text, StringComparison.Ordinal);
            Assert.Equal(20, text.Split('\n').Count(l => l.Contains(": 2 (test numbers, first: 411111******1111, line 1)", StringComparison.Ordinal)));
            Assert.Contains("...and 3 more files: see the report", text, StringComparison.Ordinal);
            Assert.DoesNotContain("clean.txt", text, StringComparison.Ordinal);
            Assert.DoesNotContain(Visa, text, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Finding_line_shows_line_or_offset()
    {
        Assert.Equal(@"C:\a.csv: 1,234 (first: 411111******1111, line 14)",
            App.FindingLine(new FileWithFindings(@"C:\a.csv", 1234, "411111******1111", 14, 300)));
        Assert.Equal(@"C:\b.bin: 1 (first: 378282*****0005, offset 5,120)",
            App.FindingLine(new FileWithFindings(@"C:\b.bin", 1, "378282*****0005", null, 5120)));
    }

    [Fact]
    public void Finding_line_names_the_zip_entry()
    {
        Assert.Equal(@"C:\backup.zip > docs/orders.csv: 2 (first: 411111******1111, line 14)",
            App.FindingLine(new FileWithFindings(@"C:\backup.zip", 2, "411111******1111", 14, 300) { FirstEntry = "docs/orders.csv" }));
    }

    [Fact]
    public void Finding_line_names_low_confidence_and_test_numbers()
    {
        Assert.Equal(@"C:\x.iso: 172 (low confidence, first: 649779********8943, offset 5,120)",
            App.FindingLine(new FileWithFindings(@"C:\x.iso", 172, "649779********8943", null, 5120, Confidence.Low)));
        Assert.Equal(@"C:\t.cs: 3 (test numbers, first: 411111******1111, line 9)",
            App.FindingLine(new FileWithFindings(@"C:\t.cs", 3, "411111******1111", 9, 80, Confidence.Test)));
    }

    [Fact]
    public void Levels_leave_out_levels_with_no_findings()
    {
        var r = new ScanResult { ReportPath = "r", LogPath = "l", HighConfidenceFindings = 12, LowConfidenceFindings = 4100, TestNumberFindings = 1448 };
        Assert.Equal("12 high confidence, 4,100 low, 1,448 test numbers", App.Levels(r));
        Assert.Equal("1 test number", App.Levels(new ScanResult { ReportPath = "r", LogPath = "l", TestNumberFindings = 1 }));
        Assert.Equal("2 low", App.Levels(new ScanResult { ReportPath = "r", LogPath = "l", LowConfidenceFindings = 2 }));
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
