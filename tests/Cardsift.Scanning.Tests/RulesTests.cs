namespace Cardsift.Scanning.Tests;

public class RulesTests
{
    [Theory]
    [InlineData(@"D:\data")]
    [InlineData(@"\\server\share")]
    [InlineData(@"C:\this\does\not\exist\9f3a")]
    public void Unsupported_or_missing_targets_are_rejected(string target)
    {
        Assert.NotNull(PathRules.ValidateTarget(target));
    }

    [Theory]
    [InlineData(@"D:\data")]
    [InlineData(@"\\server\share\data")]
    public void Other_drives_and_network_paths_say_only_c_is_supported(string target)
    {
        Assert.Equal($@"Only folders and files on C:\ are supported in this version: {target}", PathRules.ValidateTarget(target));
    }

    [Fact]
    public void Missing_target_says_not_found()
    {
        string missing = Path.Join(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Assert.Equal($"Not found: {missing}", PathRules.ValidateTarget(missing));
    }

    [Fact]
    public void Folder_on_c_is_accepted()
    {
        Assert.Null(PathRules.ValidateTarget(Path.GetTempPath()));
        Assert.Null(PathRules.ValidateTarget(@"C:\"));
    }

    [Theory]
    [InlineData(@"C:\data", true)]
    [InlineData(@"C:\DATA\x.txt", true)]
    [InlineData(@"C:\database\x.txt", false)]
    [InlineData(@"C:\other", false)]
    public void Exclusion_matches_folder_and_its_contents_only(string path, bool excluded)
    {
        Assert.Equal(excluded, PathRules.IsExcluded(path, [@"C:\data"]));
    }

    [Fact]
    public void Drive_root_exclusion_excludes_everything()
    {
        Assert.True(PathRules.IsExcluded(@"C:\x\y", [@"C:\"]));
    }

    [Theory]
    [InlineData(@"C:\Users\pat\Downloads\cardsift.exe", @"C:\Users\pat\Downloads\", @"C:\Users\pat\Downloads\cardsift.exe")]
    [InlineData(@"C:\Users\pat\Downloads\cardsift (1).exe", @"c:\users\PAT\downloads", @"C:\Users\pat\Downloads\cardsift (1).exe")]
    [InlineData(@"C:\cardsift.exe", @"C:\", @"C:\cardsift.exe")]
    [InlineData(@"C:\Program Files\dotnet\dotnet.exe", @"C:\src\cardsift\bin\Debug\", null)]
    [InlineData(@"C:\Users\pat\Downloads\sub\cardsift.exe", @"C:\Users\pat\Downloads\", null)]
    [InlineData(null, @"C:\Users\pat\Downloads\", null)]
    public void Own_program_file_is_the_process_only_when_it_is_in_the_app_folder(string? processPath, string appFolder, string? expected)
    {
        Assert.Equal(expected, ScanOptions.OwnProgramFile(processPath, appFolder));
    }

    [Fact]
    public void Normalize_removes_trailing_separator()
    {
        Assert.Equal(@"C:\data", PathRules.Normalize(@"C:\data\"));
        Assert.Equal(@"C:\", PathRules.Normalize(@"C:\"));
    }

    [Theory]
    [InlineData(new byte[] { 0x50, 0x4B, 0x03, 0x04, 0 }, true)]
    [InlineData(new byte[] { 0x1F, 0x8B, 8 }, true)]
    [InlineData(new byte[] { 0x25, 0x50, 0x44, 0x46, 0x2D, 0x31 }, true)]
    [InlineData(new byte[] { 0x68, 0x65, 0x6C, 0x6C, 0x6F }, false)]
    [InlineData(new byte[] { 0x50, 0x4B }, false)]
    [InlineData(new byte[] { 0x1F, 0x8B }, false)]
    public void Container_signatures(byte[] start, bool expected)
    {
        Assert.Equal(expected, ContainerFormats.IsArchive(start) || ContainerFormats.IsPdf(start));
    }

    [Fact]
    public void Exception_classification()
    {
        Assert.Equal(NotScannedReason.AccessDenied, NotScannedReasonNames.Classify(new UnauthorizedAccessException()));
        Assert.Equal(NotScannedReason.Disappeared, NotScannedReasonNames.Classify(new FileNotFoundException()));
        Assert.Equal(NotScannedReason.Locked, NotScannedReasonNames.Classify(new IOException("x", unchecked((int)0x80070020))));
        Assert.Equal(NotScannedReason.ReadError, NotScannedReasonNames.Classify(new IOException("x")));
        Assert.Null(NotScannedReasonNames.Classify(new InvalidOperationException()));
    }

    [Fact]
    public void Exit_codes()
    {
        Assert.Equal(0, new ScanResult { ReportPath = "", LogPath = "", Status = ScanStatus.Complete }.ExitCode);
        Assert.Equal(1, new ScanResult { ReportPath = "", LogPath = "", Status = ScanStatus.Incomplete, Findings = 1 }.ExitCode);
        Assert.Equal(2, new ScanResult { ReportPath = "", LogPath = "", Status = ScanStatus.Incomplete }.ExitCode);
        Assert.Equal(2, new ScanResult { ReportPath = "", LogPath = "", Status = ScanStatus.Interrupted }.ExitCode);
        Assert.Equal(3, new ScanResult { ReportPath = "", LogPath = "", Status = ScanStatus.Failed, Findings = 4 }.ExitCode);
    }

    [Theory]
    [InlineData(0, "enabled")]
    [InlineData(1, "disabled")]
    [InlineData(2, "enabled")]
    [InlineData(3, "disabled")]
    [InlineData(unchecked((int)0x80000000), "enabled")]
    [InlineData(unchecked((int)0x80000001), "disabled")]
    [InlineData(unchecked((int)0x80000002), "enabled")]
    [InlineData(unchecked((int)0x80000003), "disabled")]
    [InlineData(null, "unknown")]
    [InlineData("1", "unknown")]
    public void Last_access_setting_is_described(object? value, string expected)
    {
        Assert.Equal(expected, LastAccessUpdates.Describe(value));
    }

    [Fact]
    public void Last_access_setting_can_be_read_without_admin()
    {
        Assert.Contains(LastAccessUpdates.Read(), new[] { "enabled", "disabled", "unknown" });
    }
}
