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

    public void Dispose() => _writer.Dispose();
}
