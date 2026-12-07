namespace Cardsift.Scanning.Tests;

public class CrashDumpsTests
{
    [Fact]
    public void Windows_accepts_leaving_the_heap_out()
    {
        Assert.True(CrashDumps.LeaveOutHeap());
    }

    [Fact]
    public void Read_buffer_is_excluded_while_the_scanner_lives()
    {
        using var scanner = new FileScanner();
        Assert.True(scanner.ExcludedFromCrashDumps);
    }

    [Fact]
    public void A_buffer_can_be_excluded_and_released_again()
    {
        byte[] buffer = GC.AllocateArray<byte>(4096, pinned: true);
        Assert.True(CrashDumps.Exclude(buffer));
        Assert.True(CrashDumps.StopExcluding(buffer));
        Assert.False(CrashDumps.StopExcluding(buffer)); // already released
    }

    [Theory]
    [InlineData("DOTNET_DbgEnableMiniDump", "1", "DOTNET_DbgEnableMiniDump")]
    [InlineData("COMPlus_DbgEnableMiniDump", " 1 ", "COMPlus_DbgEnableMiniDump")]
    [InlineData("DOTNET_DbgEnableMiniDump", "0", null)]
    [InlineData("OTHER", "1", null)]
    public void Dotnet_dump_setting_is_detected(string name, string value, string? expected)
    {
        Assert.Equal(expected, CrashDumps.DotNetDumpSetting(n => n == name ? value : null));
    }
}
