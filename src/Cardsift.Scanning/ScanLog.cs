using System.Globalization;
using System.Text;
using Cardsift.Detection;

namespace Cardsift.Scanning;

/// <summary>
/// Per-scan log for diagnostics such as stack traces. Every line goes through <see cref="Redactor"/>,
/// because exception messages and paths can contain card numbers.
/// </summary>
internal sealed class ScanLog : IDisposable
{
    private readonly StreamWriter _writer;

    public ScanLog(Stream stream, string fileName)
    {
        FileName = fileName;
        _writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)) { AutoFlush = true };
    }

    public string FileName { get; }

    public void Write(string message)
    {
        string stamp = DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss.fff zzz", CultureInfo.InvariantCulture);
        _writer.WriteLine($"{stamp} {Redactor.Redact(message)}");
    }

    /// <summary>
    /// Closes the log. After a failed write, closing tries to write the same text again; that failure is ignored,
    /// so that a log that can't be written (such as on a full disk) doesn't hide the scan's result.
    /// </summary>
    public void Dispose()
    {
        try
        {
            _writer.Dispose(); // closes the file even when it throws
        }
        catch (IOException)
        {
            // best effort
        }
    }
}
