using System.Diagnostics;
using Cardsift.Scanning;

namespace Cardsift.Cli;

/// <summary>Shows the file being scanned on one console line, updated at most four times a second.</summary>
internal sealed class ConsoleProgress(TextWriter output) : IScanProgress
{
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private long _lastUpdate = -1000;
    private bool _shown;

    public void CurrentFile(string redactedPath)
    {
        if (_clock.ElapsedMilliseconds - _lastUpdate < 250)
        {
            return;
        }

        _lastUpdate = _clock.ElapsedMilliseconds;
        int width = Math.Max(20, SafeWidth() - 1);
        string text = "Scanning " + redactedPath;
        if (text.Length > width)
        {
            text = string.Concat("Scanning ...", redactedPath.AsSpan(redactedPath.Length - (width - 12)));
        }

        output.Write("\r" + text.PadRight(width));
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
