namespace Cardsift.Cli;

/// <summary>Parsed command-line arguments.</summary>
internal sealed class CliOptions
{
    public List<string> Targets { get; } = [];

    public List<string> Exclusions { get; } = [];

    public bool Fast { get; private set; }

    public bool Help { get; private set; }

    public bool Version { get; private set; }

    public const string Usage = """
        Usage: cardsift [options] [folder or file ...]

        Scans for payment card numbers and magnetic stripe track data.
        With no folder or file, scans all of C:\.

        Options:
          --exclude <path>   Skip a folder or file. Can be repeated.
          --fast             Don't run in low-priority background mode.
          --version          Show the version.
          -h, --help         Show this help.

        While scanning: P pauses and resumes; Ctrl+C stops and writes the summary.

        Exit codes: 0 nothing found, 1 card data found,
                    2 nothing found but some files had errors or the scan was
                    stopped early, 3 error.
        """;

    /// <summary>Parses <paramref name="args"/>; returns an error message, or <see langword="null"/> on success.</summary>
    public static (CliOptions Options, string? Error) Parse(IReadOnlyList<string> args)
    {
        var options = new CliOptions();
        bool onlyPaths = false;
        for (int i = 0; i < args.Count; i++)
        {
            string arg = args[i];
            if (onlyPaths || !arg.StartsWith('-'))
            {
                options.Targets.Add(arg);
                continue;
            }

            switch (arg)
            {
                case "--":
                    onlyPaths = true;
                    break;
                case "--exclude":
                    if (i + 1 >= args.Count || string.IsNullOrWhiteSpace(args[i + 1]))
                    {
                        return (options, "--exclude needs a path.");
                    }

                    options.Exclusions.Add(args[++i]);
                    break;
                case "--fast":
                    options.Fast = true;
                    break;
                case "--version":
                    options.Version = true;
                    break;
                case "-h" or "--help" or "/?":
                    options.Help = true;
                    break;
                default:
                    return (options, $"Unknown option: {arg}");
            }
        }

        return (options, null);
    }
}
