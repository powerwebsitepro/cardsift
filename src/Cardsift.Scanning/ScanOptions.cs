using Cardsift.Detection;

namespace Cardsift.Scanning;

/// <summary>What to scan and how.</summary>
public sealed class ScanOptions
{
    /// <summary>Folders or files to scan. Defaults to the whole of <c>C:\</c>.</summary>
    public IReadOnlyList<string> Targets { get; init; } = [@"C:\"];

    /// <summary>Folders or files to skip, as given by the user.</summary>
    public IReadOnlyList<string> Exclusions { get; init; } = [];

    /// <summary>Run in Windows background mode (low CPU, I/O and memory priority).</summary>
    public bool BackgroundMode { get; init; } = true;

    /// <summary>
    /// Files read at the same time, each by its own thread with its own read buffer. <see langword="null"/> (the default)
    /// picks <see cref="FastThreads"/>, or <see cref="BackgroundThreads"/> in background mode.
    /// </summary>
    public int? ScanThreads { get; init; }

    /// <summary>Files read at the same time when not in background mode, unless <see cref="ScanThreads"/> says otherwise.</summary>
    public const int FastThreads = 4;

    /// <summary>Files read at the same time in background mode, unless <see cref="ScanThreads"/> says otherwise.</summary>
    public const int BackgroundThreads = 2;

    /// <summary>Most files read at the same time.</summary>
    public const int MaxThreads = 16;

    /// <summary>Folder for reports and logs. Defaults to <c>%USERPROFILE%\cardsift</c>; always excluded from the scan.</summary>
    public string OutputRoot { get; init; } = DefaultOutputRoot;

    /// <summary>
    /// cardsift's own program file, skipped and recorded as an exclusion: it contains the published test card numbers,
    /// so every scan would otherwise report it. <see langword="null"/> skips nothing; the command line passes
    /// <see cref="RunningProgram"/>.
    /// </summary>
    public string? ProgramFile { get; init; }

    /// <summary>
    /// The running program file when it is cardsift's own, such as the published <c>cardsift.exe</c> under any name;
    /// <see langword="null"/> when a shared host such as <c>dotnet.exe</c> runs cardsift.
    /// </summary>
    public static string? RunningProgram => OwnProgramFile(Environment.ProcessPath, AppContext.BaseDirectory);

    /// <summary>
    /// <paramref name="processPath"/> when it is in the app's own folder, <paramref name="appFolder"/>. A shared host
    /// lives elsewhere (<c>dotnet.exe</c> in Program Files), and skipping it would hide a file that isn't cardsift's.
    /// </summary>
    internal static string? OwnProgramFile(string? processPath, string appFolder) =>
        processPath is not null &&
        string.Equals(Path.GetDirectoryName(PathRules.Normalize(processPath)), PathRules.Normalize(appFolder), StringComparison.OrdinalIgnoreCase)
            ? PathRules.Normalize(processPath)
            : null;

    /// <summary>Whether the scan runs with administrator rights. Detected unless set.</summary>
    public RunMode RunMode { get; init; } = CurrentRunMode;

    /// <summary>The rights this process has.</summary>
    public static RunMode CurrentRunMode => NativeMethods.CurrentRunMode();

    /// <summary>Lets the caller pause and resume the scan; <see langword="null"/> when pausing isn't offered.</summary>
    public ScanPause? Pause { get; init; }

    /// <summary>Overrides how files are opened (tests only).</summary>
    internal Func<string, Stream>? OpenFileOverride { get; init; }

    /// <summary>Overrides how the scanner of each scanning thread is created (tests only).</summary>
    internal Func<FileScanner>? CreateScannerOverride { get; init; }

    /// <summary>Overrides whether backup rights are tried (tests only). By default they are tried for administrator scans.</summary>
    internal bool? BackupRightsOverride { get; init; }

    /// <summary><c>%USERPROFILE%\cardsift</c>.</summary>
    public static string DefaultOutputRoot =>
        Path.Join(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "cardsift");
}

/// <summary>Whether the scan runs with administrator rights.</summary>
public enum RunMode
{
    /// <summary>Standard user: files the user can't read are skipped silently.</summary>
    StandardUser,
    /// <summary>Elevated administrator.</summary>
    Administrator,
}

/// <summary>How a scan ended.</summary>
public enum ScanStatus
{
    /// <summary>Every file was scanned, or skipped for an expected reason and listed as <c>not_scanned</c>.</summary>
    Complete,
    /// <summary>Some files had unexpected errors (<c>scan_error</c> records).</summary>
    Incomplete,
    /// <summary>Stopped by the user (Ctrl+C).</summary>
    Interrupted,
    /// <summary>cardsift itself failed.</summary>
    Failed,
}

/// <summary>Counts and outcome of a scan.</summary>
public sealed class ScanResult
{
    /// <summary>Report file path.</summary>
    public required string ReportPath { get; init; }

    /// <summary>Log file path.</summary>
    public required string LogPath { get; init; }

    /// <summary>Run mode of this scan.</summary>
    public RunMode RunMode { get; init; }

    /// <summary>How the scan ended.</summary>
    public ScanStatus Status { get; set; }

    /// <summary>When the scan started.</summary>
    public DateTimeOffset Started { get; init; }

    /// <summary>When the scan finished (set just before the summary is written).</summary>
    public DateTimeOffset Finished { get; set; }

    /// <summary>Files read to the end.</summary>
    public long FilesScanned { get; set; }

    /// <summary>Bytes read; for a ZIP or gzip file, the bytes its contents expanded to.</summary>
    public long BytesScanned { get; set; }

    /// <summary>
    /// ZIP files (and DOCX, XLSX, JAR, ...) and gzip files that were opened, including those inside another one. Those on
    /// disk are also counted in <see cref="FilesScanned"/>.
    /// </summary>
    public long ArchivesOpened { get; set; }

    /// <summary>Entries read from ZIP files, and gzip files whose contents were read (one each).</summary>
    public long ArchiveEntriesScanned { get; set; }

    /// <summary>PDF files whose pages were read (also counted in <see cref="FilesScanned"/>).</summary>
    public long PdfsOpened { get; set; }

    /// <summary>Pages of those PDFs whose text was rebuilt and scanned.</summary>
    public long PdfPagesScanned { get; set; }

    /// <summary>Findings written to the report.</summary>
    public long Findings { get; set; }

    /// <summary>Findings with each confidence level; they add up to <see cref="Findings"/>.</summary>
    public long HighConfidenceFindings { get; set; }

    /// <summary>Findings in binary data or with an unusual length.</summary>
    public long LowConfidenceFindings { get; set; }

    /// <summary>Findings of published test numbers.</summary>
    public long TestNumberFindings { get; set; }

    /// <summary>Files with at least one finding.</summary>
    public long FilesWithFindings { get; set; }

    // The first files found at each level; FindingFiles picks from these, best level first.
    private readonly List<FileWithFindings>[] _filesByLevel = [[], [], []];

    /// <summary>
    /// Up to <see cref="FindingFilesShown"/> files with findings: files with high-confidence findings first,
    /// then low, then only test numbers; in the order found within each level.
    /// </summary>
    public IReadOnlyList<FileWithFindings> FindingFiles =>
        [.. _filesByLevel.SelectMany(l => l).Take(FindingFilesShown)];

    /// <summary>Counts a file skipped because of what it is.</summary>
    internal void CountSkipped(MediaKind kind)
    {
        switch (kind)
        {
            case MediaKind.Image:
                ImagesSkipped++;
                break;
            case MediaKind.Video:
                VideosSkipped++;
                break;
            case MediaKind.Audio:
                AudioSkipped++;
                break;
            case MediaKind.Font:
                FontsSkipped++;
                break;
        }
    }

    /// <summary>Remembers a file with findings, if there's still room for its level.</summary>
    internal void AddFindingFile(FileWithFindings file)
    {
        List<FileWithFindings> list = _filesByLevel[(int)file.Level];
        if (list.Count < FindingFilesShown)
        {
            list.Add(file);
        }
    }

    /// <summary>How many files with findings <see cref="FindingFiles"/> keeps.</summary>
    public const int FindingFilesShown = 20;

    /// <summary>
    /// <c>not_scanned</c> records written, other than containers: files and folders skipped because they were
    /// locked, access denied, gone, cloud-only, or couldn't be read, and ZIP entries that were encrypted or damaged, and
    /// ZIPs with entries compressed in a way .NET can't read (one record per ZIP, however many entries). They don't make the scan incomplete.
    /// </summary>
    public long NotScanned { get; set; }

    /// <summary>
    /// Archives whose files inside are not opened (7z, RAR, ..., and archives two levels down or too large), and PDFs
    /// whose pages weren't read (too large, inside another PDF, or Windows wouldn't lock memory for them), whose raw
    /// bytes are scanned. A known gap, counted separately. ZIP and gzip files on disk are opened, so they aren't counted
    /// here.
    /// </summary>
    public long Containers { get; set; }

    /// <summary><c>scan_error</c> records written.</summary>
    public long ScanErrors { get; set; }

    /// <summary>Junctions and symbolic links not followed.</summary>
    public long LinksSkipped { get; set; }

    /// <summary>Image files (JPEG, PNG, ...) recognized by their first bytes and not scanned. Counted, not listed.</summary>
    public long ImagesSkipped { get; set; }

    /// <summary>Video files (MP4, MKV, AVI, ...) recognized by their first bytes and not scanned. Counted, not listed.</summary>
    public long VideosSkipped { get; set; }

    /// <summary>Audio files (MP3, M4A, WAV, FLAC, ...) recognized by their first bytes and not scanned. Counted, not listed.</summary>
    public long AudioSkipped { get; set; }

    /// <summary>Font files (TTF, OTF, WOFF, ...) recognized by their first bytes and not scanned. Counted, not listed.</summary>
    public long FontsSkipped { get; set; }

    /// <summary>Time the scan spent paused; included in the time from start to finish.</summary>
    public TimeSpan PausedTime { get; set; }

    /// <summary>Time spent scanning: from start to finish, less the time paused.</summary>
    public TimeSpan ActiveTime => Finished - Started - PausedTime is { Ticks: > 0 } active ? active : TimeSpan.Zero;

    /// <summary>Average bytes read per second of <see cref="ActiveTime"/>; 0 when the scan took under a second.</summary>
    public double BytesPerSecond => ActiveTime.TotalSeconds >= 1 ? BytesScanned / ActiveTime.TotalSeconds : 0;

    /// <summary>Process exit code: 0 clean, 1 found, 2 clean but incomplete, 3 error.</summary>
    public int ExitCode => Status == ScanStatus.Failed ? ExitCodes.Error
        : Findings > 0 ? ExitCodes.Found
        : Status == ScanStatus.Complete ? ExitCodes.Clean
        : ExitCodes.Incomplete;
}

/// <summary>Process exit codes.</summary>
public static class ExitCodes
{
    /// <summary>Scan complete, nothing found.</summary>
    public const int Clean = 0;
    /// <summary>Card data found.</summary>
    public const int Found = 1;
    /// <summary>Nothing found, but the scan was incomplete.</summary>
    public const int Incomplete = 2;
    /// <summary>Error.</summary>
    public const int Error = 3;
}

/// <summary>A file with findings, for the console summary. The path is already redacted.</summary>
/// <param name="RedactedPath">File path, with any card number in it masked.</param>
/// <param name="Count">Number of findings in the file.</param>
/// <param name="FirstMasked">Masked card number of the first finding.</param>
/// <param name="FirstLine">Line of the first finding in a text file; <see langword="null"/> for binary files.</param>
/// <param name="FirstOffset">Byte offset of the first finding.</param>
/// <param name="Level">The best confidence level among the file's findings; "first" means the first finding at this level.</param>
public sealed record FileWithFindings(string RedactedPath, long Count, string FirstMasked, long? FirstLine, long FirstOffset,
    Confidence Level = Confidence.High)
{
    /// <summary>
    /// The ZIP entry the first finding is in, redacted; <see langword="null"/> when it isn't in a ZIP. Its line or
    /// offset counts from the start of the entry.
    /// </summary>
    public string? FirstEntry { get; init; }
}
