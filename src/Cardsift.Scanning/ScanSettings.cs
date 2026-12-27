namespace Cardsift.Scanning;

/// <summary>A scan's options with every default and path worked out, before any file is opened or created.</summary>
internal sealed record ScanSettings(RunMode RunMode, string OutputRoot, string[] Targets, string[] Exclusions, int Threads)
{
    public static ScanSettings From(ScanOptions options)
    {
        string outputRoot = PathRules.Normalize(options.OutputRoot);
        string[] own = options.ProgramFile is { } program ? [outputRoot, PathRules.Normalize(program)] : [outputRoot];
        int threads = options.ScanThreads ?? (options.BackgroundMode ? ScanOptions.BackgroundThreads : ScanOptions.FastThreads);
        return new ScanSettings(
            options.RunModeOverride ?? NativeMethods.CurrentRunMode(),
            outputRoot,
            [.. options.Targets.Select(PathRules.Normalize)],
            [.. options.Exclusions.Select(PathRules.Normalize).Concat(own).Distinct(StringComparer.OrdinalIgnoreCase)],
            Math.Clamp(threads, 1, ScanOptions.MaxThreads));
    }
}
