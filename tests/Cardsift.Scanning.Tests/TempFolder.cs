namespace Cardsift.Scanning.Tests;

/// <summary>A temporary folder (on C:\) with a scan area and a separate output folder.</summary>
internal sealed class TempFolder : IDisposable
{
    public TempFolder()
    {
        Root = Path.Combine(Path.GetTempPath(), "cardsift-tests", Guid.NewGuid().ToString("N"));
        Data = Path.Combine(Root, "data");
        Output = Path.Combine(Root, "out");
        Directory.CreateDirectory(Data);
    }

    public string Root { get; }

    public string Data { get; }

    public string Output { get; }

    public string Write(string relative, string text, System.Text.Encoding? encoding = null) =>
        WriteBytes(relative, (encoding ?? System.Text.Encoding.UTF8).GetBytes(text));

    public string WriteBytes(string relative, byte[] bytes)
    {
        string path = Path.Combine(Data, relative);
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
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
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
}
