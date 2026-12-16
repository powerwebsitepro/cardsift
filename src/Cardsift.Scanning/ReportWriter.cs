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
        j.WriteString("started", started.ToLocalTime()); // local time with its offset, e.g. 2026-12-06T21:40:12-05:00
        j.WriteString("run_mode", runMode == RunMode.Administrator ? "administrator" : "standard_user");
        WriteArray(j, "targets", targets);
        WriteArray(j, "exclusions", exclusions);
        j.WriteBoolean("background_mode", backgroundMode);
        j.WriteBoolean("backup_rights", backupRights);
        j.WriteString("last_access_updates", lastAccessUpdates);
    });

    public void WriteFinding(string path, string? entry, Finding finding, FileDetails details) => Record("finding", j =>
    {
        j.WriteString("level", finding.Confidence.ToReportName());
        j.WriteStartArray("evidence"); // fixed names, nothing to redact
        foreach (string rule in finding.Evidence.ToReportNames())
        {
            j.WriteStringValue(rule);
        }

        j.WriteEndArray();
        j.WriteString("kind", finding.Kind.ToReportName());
        j.WriteString("masked", finding.MaskedPan);
        j.WriteString("brand", finding.Brand.ToReportName());
        j.WriteString("path", Redactor.Redact(path));
        WriteEntry(j, entry);
        if (finding.Line is long line)
        {
            j.WriteNumber("line", line);
        }
        else
        {
            j.WriteNumber("offset", finding.ByteOffset);
        }

        j.WriteString("encoding", finding.Encoding.ToReportName());
        if (details.Modified is DateTimeOffset modified)
        {
            j.WriteString("modified", modified);
        }
        else
        {
            j.WriteNull("modified");
        }

        if (details.Size is long size)
        {
            j.WriteNumber("size", size);
        }
        else
        {
            j.WriteNull("size");
        }

        j.WriteString("owner", details.Owner); // null when it can't be read
    });

    /// <summary>Writes a <c>not_scanned</c> record for a file, or for an entry inside a ZIP or gzip file.</summary>
    /// <remarks>
    /// <c>entries</c> is written when above 0: for <c>unsupported_compression</c>, how many entries of the ZIP weren't
    /// scanned for that reason, <c>entry</c> being the first.
    /// </remarks>
    public void WriteNotScanned(string path, NotScannedReason reason, string? entry = null, int entries = 0) => Record("not_scanned", j =>
    {
        j.WriteString("path", Redactor.Redact(path));
        WriteEntry(j, entry);
        j.WriteString("reason", reason.ToReportName());
        if (entries > 0)
        {
            j.WriteNumber("entries", entries);
        }
    });

    // The path inside a ZIP file, only for findings and entries inside one. Line and offset then count from the
    // start of the entry.
    private static void WriteEntry(Utf8JsonWriter j, string? entry)
    {
        if (entry is not null)
        {
            j.WriteString("entry", Redactor.Redact(entry));
        }
    }

    public void WriteScanError(string path, Exception exception, string logFileName) => Record("scan_error", j =>
    {
        j.WriteString("path", Redactor.Redact(path));
        j.WriteString("error", exception.GetType().FullName); // type only: messages can contain input data
        j.WriteString("log", logFileName);
    });

    public void WriteSummary(DateTimeOffset ended, ScanResult result) => Record("summary", j =>
    {
        j.WriteString("ended", ended.ToLocalTime());
        j.WriteString("status", result.Status.ToString().ToLowerInvariant());
        j.WriteNumber("files_scanned", result.FilesScanned);
        j.WriteNumber("archives_opened", result.ArchivesOpened);
        j.WriteNumber("archive_entries_scanned", result.ArchiveEntriesScanned);
        j.WriteNumber("pdfs_opened", result.PdfsOpened);
        j.WriteNumber("pdf_pages_scanned", result.PdfPagesScanned);
        j.WriteNumber("bytes_scanned", result.BytesScanned);
        j.WriteNumber("findings", result.Findings);
        j.WriteStartObject("findings_by_level");
        j.WriteNumber("high", result.HighConfidenceFindings);
        j.WriteNumber("low", result.LowConfidenceFindings);
        j.WriteNumber("test", result.TestNumberFindings);
        j.WriteEndObject();
        j.WriteNumber("not_scanned", result.NotScanned);
        j.WriteNumber("containers", result.Containers);
        j.WriteNumber("scan_errors", result.ScanErrors);
        j.WriteNumber("links_skipped", result.LinksSkipped);
        j.WriteNumber("images_skipped", result.ImagesSkipped);
        j.WriteNumber("videos_skipped", result.VideosSkipped);
        j.WriteNumber("audio_skipped", result.AudioSkipped);
        j.WriteNumber("fonts_skipped", result.FontsSkipped);
        j.WriteNumber("paused_seconds", (long)result.PausedTime.TotalSeconds);
        j.WriteNumber("active_seconds", (long)result.ActiveTime.TotalSeconds);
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
