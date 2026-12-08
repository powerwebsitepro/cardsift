namespace Cardsift.Scanning.Tests;

/// <summary>A temporary folder (on C:\) with a scan area and a separate output folder.</summary>
internal sealed class TempFolder : IDisposable
{
    public TempFolder()
    {
        Root = Path.Join(Path.GetTempPath(), "cardsift-tests", Guid.NewGuid().ToString("N"));
        Data = Path.Join(Root, "data");
        Output = Path.Join(Root, "out");
        Directory.CreateDirectory(Data);
    }

    public string Root { get; }

    public string Data { get; }

    public string Output { get; }

    public string Write(string relative, string text, System.Text.Encoding? encoding = null) =>
        WriteBytes(relative, (encoding ?? System.Text.Encoding.UTF8).GetBytes(text));

    public string WriteBytes(string relative, byte[] bytes)
    {
        string path = Path.Join(Data, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(Root, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best effort: a file still held open (for example by antivirus) must not fail the test.
            // The folder is under %TEMP% with a random name, so a leftover does no harm.
        }
    }
}

internal static class TestCards
{
    public const string Visa = "4111111111111111";
    public const string Amex = "378282246310005";
    public const string Mastercard = "5555555555554444";
    public const string Jcb = "3530111333300000";

    public static readonly string[] All = [Visa, Amex, Mastercard, Jcb];

    // Generated numbers that pass the card checks but aren't published test numbers, so they rate "high".
    public const string GeneratedVisa = "4000123456789017";
    public const string GeneratedMastercard = "5412345678901232";
}
