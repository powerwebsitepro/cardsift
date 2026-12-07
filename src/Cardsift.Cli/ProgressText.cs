using System.Globalization;
using Cardsift.Scanning;

namespace Cardsift.Cli;

/// <summary>Formats scan progress, the estimated time left and durations for the console.</summary>
internal static class ProgressText
{
    /// <summary>
    /// The first folders aren't typical of the whole disk, so no estimate is shown until the scan has run this
    /// long. Before that the line shows only the percentage.
    /// </summary>
    internal static readonly TimeSpan MinElapsedForEstimate = TimeSpan.FromSeconds(30);

    /// <summary>For example "estimating time left", "3% done" or "42% done, about 1 h 5 min left".</summary>
    public static string Status(ScanProgress p)
    {
        if (p.BytesTotal is not long total)
        {
            return "estimating time left";
        }

        // Files can grow or appear after they were counted, so never claim 100% before the scan ends.
        int percent = total <= 0 ? 99 : (int)Math.Min(99, p.BytesDone * 100 / total);
        return Remaining(p) is TimeSpan left
            ? $"{percent}% done, {FormatRemaining(left)}"
            : $"{percent}% done";
    }

    /// <summary>Time left at the average speed so far, or <see langword="null"/> when it's too early to tell.</summary>
    public static TimeSpan? Remaining(ScanProgress p)
    {
        if (p.BytesTotal is not long total || p.BytesDone <= 0 || p.Elapsed < MinElapsedForEstimate)
        {
            return null;
        }

        long left = Math.Max(0, total - p.BytesDone);
        return TimeSpan.FromSeconds(p.Elapsed.TotalSeconds * left / p.BytesDone);
    }

    /// <summary>"less than a minute left", "about 12 min left", "about 2 h 5 min left".</summary>
    public static string FormatRemaining(TimeSpan left) =>
        left < TimeSpan.FromMinutes(1) ? "less than a minute left"
        : left < TimeSpan.FromHours(1) ? string.Create(CultureInfo.InvariantCulture, $"about {(int)Math.Ceiling(left.TotalMinutes)} min left")
        : string.Create(CultureInfo.InvariantCulture, $"about {(int)left.TotalHours} h {left.Minutes} min left");

    /// <summary>"45 s", "12 min 3 s", "2 h 5 min".</summary>
    public static string FormatDuration(TimeSpan d) =>
        d < TimeSpan.FromMinutes(1) ? string.Create(CultureInfo.InvariantCulture, $"{(int)d.TotalSeconds} s")
        : d < TimeSpan.FromHours(1) ? string.Create(CultureInfo.InvariantCulture, $"{d.Minutes} min {d.Seconds} s")
        : string.Create(CultureInfo.InvariantCulture, $"{(int)d.TotalHours} h {d.Minutes} min");

    /// <summary>Local date and time, for example "2026-12-06 21:40:12".</summary>
    public static string FormatTime(DateTimeOffset time) =>
        time.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
}
