using System.Diagnostics;
using Cardsift.Scanning;

namespace Cardsift.Cli;

/// <summary>
/// Shows progress, the estimated time left and the file being scanned on one console line, updated at most
/// four times a second. While the scan is paused, the line says so instead.
/// </summary>
internal sealed class ConsoleProgress(TextWriter output) : IScanProgress
{
    internal const string PausedLine = "Paused. Press P to resume, or Ctrl+C to stop.";

    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly Lock _lock = new(); // the scan and the pause key both write the line
    private long _lastUpdate = -1000;
    private bool _shown;
    private bool _paused;

    public void CurrentFile(string redactedPath, ScanProgress progress)
    {
        lock (_lock)
        {
            if (_paused || _clock.ElapsedMilliseconds - _lastUpdate < 250)
            {
                return;
            }

            _lastUpdate = _clock.ElapsedMilliseconds;
            int width = Math.Max(20, SafeWidth() - 1);
            output.Write("\r" + Line(ProgressText.Status(progress), redactedPath, width).PadRight(width));
            _shown = true;
        }
    }

    /// <summary>Shows the paused line, or lets progress show again from the next file.</summary>
    public void SetPaused(bool paused)
    {
        lock (_lock)
        {
            _paused = paused;
            int width = Math.Max(20, SafeWidth() - 1);
            output.Write("\r" + (paused ? PausedLine : "Resuming...").PadRight(width));
            _shown = true;
            _lastUpdate = -1000; // show the next file at once
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            if (_shown)
            {
                output.Write("\r" + new string(' ', Math.Max(20, SafeWidth() - 1)) + "\r");
                _shown = false;
            }
        }
    }

    /// <summary>"42% done, about 1 h 5 min left | C:\path", with the start of the path cut to fit the width.</summary>
    internal static string Line(string status, string path, int width)
    {
        string prefix = status + " | ";
        string text = prefix + path;
        if (text.Length <= width)
        {
            return text;
        }

        int room = width - prefix.Length - 3;
        return room > 0
            ? string.Concat(prefix, "...", path.AsSpan(path.Length - room))
            : text[..width];
    }

    private static int SafeWidth()
    {
        try
        {
            return Console.WindowWidth;
        }
        catch (IOException)
        {
            return 80;
        }
    }
}
