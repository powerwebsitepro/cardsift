using System.Text.Encodings.Web;
using System.Text.Json;
using Cardsift.Detection;

namespace Cardsift.Scanning;

/// <summary>
/// Writes the JSON Lines report. Each record is flushed as soon as it is written, so an interrupted scan
/// still leaves a readable report. Every path goes through <see cref="Redactor"/> first.
/// </summary>
internal sealed class ReportWriter : IDisposable
{
    private static readonly JsonWriterOptions Options = new()
    {
        // The report is a file, not HTML, so non-ASCII path characters can stay readable.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly Stream _stream;
    private readonly Utf8JsonWriter _json;

    public ReportWriter(Stream stream)
    {
        _stream = stream;
        _json = new Utf8JsonWriter(stream, Options);
    }

    public void WriteScan(string version, DateTimeOffset started, RunMode runMode, IEnumerable<string> targets,
        IEnumerable<string> exclusions, bool backgroundMode, bool backupRights, string lastAccessUpdates) => Record("scan", j =>
    {
        j.WriteString("tool", "cardsift");
        j.WriteString("version", version);
        j.WriteString("started", started.ToUniversalTime());
        j.WriteString("run_mode", runMode == RunMode.Administrator ? "administrator" : "standard_user");
        WriteArray(j, "targets", targets);
        WriteArray(j, "exclusions", exclusions);
        j.WriteBoolean("background_mode", backgroundMode);
        j.WriteBoolean("backup_rights", backupRights);
        j.WriteString("last_access_updates", lastAccessUpdates);
    });

    public void WriteFinding(string path, Finding finding) => Record("finding", j =>
    {
        j.WriteString("level", "");
        j.WriteString("kind", finding.Kind.ToReportName());
        j.WriteString("masked", finding.MaskedPan);
        j.WriteString("brand", finding.Brand.ToReportName());
        j.WriteString("path", Redactor.Redact(path));
        if (finding.Line is long line)
        {
            j.WriteNumber("line", line);
        }
        else
        {
            j.WriteNumber("offset", finding.ByteOffset);
        }

        j.WriteString("encoding", finding.Encoding.ToReportName());
    });

    public void WriteNotScanned(string path, NotScannedReason reason) => Record("not_scanned", j =>
    {
        j.WriteString("path", Redactor.Redact(path));
        j.WriteString("reason", reason.ToReportName());
    });

    public void WriteScanError(string path, Exception exception, string logFileName) => Record("scan_error", j =>
    {
        j.WriteString("path", Redactor.Redact(path));
        j.WriteString("error", exception.GetType().FullName); // type only: messages can contain input data
        j.WriteString("log", logFileName);
    });

    public void WriteSummary(DateTimeOffset ended, ScanResult result) => Record("summary", j =>
    {
        j.WriteString("ended", ended.ToUniversalTime());
        j.WriteString("status", result.Status.ToString().ToLowerInvariant());
        j.WriteNumber("files_scanned", result.FilesScanned);
        j.WriteNumber("bytes_scanned", result.BytesScanned);
        j.WriteNumber("findings", result.Findings);
        j.WriteNumber("not_scanned", result.NotScanned);
        j.WriteNumber("containers", result.Containers);
        j.WriteNumber("scan_errors", result.ScanErrors);
        j.WriteNumber("links_skipped", result.LinksSkipped);
        j.WriteBoolean("limited_scan", result.RunMode == RunMode.StandardUser);
    });

    private static void WriteArray(Utf8JsonWriter j, string name, IEnumerable<string> values)
    {
        j.WriteStartArray(name);
        foreach (string v in values)
        {
            j.WriteStringValue(Redactor.Redact(v));
        }

        j.WriteEndArray();
    }

    private void Record(string type, Action<Utf8JsonWriter> body)
    {
        _json.WriteStartObject();
        _json.WriteString("type", type);
        body(_json);
        _json.WriteEndObject();
        _json.Flush();
        _json.Reset();
        _stream.WriteByte((byte)'\n');
        _stream.Flush();
    }

    public void Dispose()
    {
        _json.Dispose();
        _stream.Dispose();
    }
}
