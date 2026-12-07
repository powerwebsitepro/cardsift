using System.Diagnostics;
using Cardsift.Scanning;

namespace Cardsift.Cli;

/// <summary>
/// Shows progress, the estimated time left and the file being scanned on one console line, updated at most
/// four times a second.
/// </summary>
internal sealed class ConsoleProgress(TextWriter output) : IScanProgress
{
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private long _lastUpdate = -1000;
    private bool _shown;

    public void CurrentFile(string redactedPath, ScanProgress progress)
    {
        if (_clock.ElapsedMilliseconds - _lastUpdate < 250)
        {
            return;
        }

        _lastUpdate = _clock.ElapsedMilliseconds;
        int width = Math.Max(20, SafeWidth() - 1);
        output.Write("\r" + Line(ProgressText.Status(progress), redactedPath, width).PadRight(width));
        _shown = true;
    }

    public void Clear()
    {
        if (_shown)
        {
            output.Write("\r" + new string(' ', Math.Max(20, SafeWidth() - 1)) + "\r");
            _shown = false;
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
