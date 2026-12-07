using System.Diagnostics;

namespace Cardsift.Scanning;

/// <summary>
/// Lets the user pause and resume a running scan. The scan stops at the next point it checks (before each file,
/// and between 1 MB reads in a large file), so it holds no more than one open file and one buffer while paused.
/// Time spent paused is left out of the progress estimate and recorded in the report.
/// </summary>
public sealed class ScanPause : IDisposable
{
    private readonly ManualResetEventSlim _running = new(initialState: true);
    private readonly Stopwatch _paused = new();
    private readonly Lock _lock = new();

    /// <summary>Whether the scan is paused (or will pause at its next check).</summary>
    public bool IsPaused
    {
        get
        {
            lock (_lock)
            {
                return _paused.IsRunning;
            }
        }
    }

    /// <summary>Total time spent paused so far, including a pause still going on.</summary>
    public TimeSpan PausedTime
    {
        get
        {
            lock (_lock)
            {
                return _paused.Elapsed;
            }
        }
    }

    /// <summary>Pauses the scan. Does nothing if it's already paused.</summary>
    public void Pause()
    {
        lock (_lock)
        {
            if (!_paused.IsRunning)
            {
                _paused.Start();
                _running.Reset();
            }
        }
    }

    /// <summary>Resumes the scan. Does nothing if it isn't paused.</summary>
    public void Resume()
    {
        lock (_lock)
        {
            if (_paused.IsRunning)
            {
                _paused.Stop();
                _running.Set();
            }
        }
    }

    /// <summary>Pauses a running scan or resumes a paused one. Returns whether it's now paused.</summary>
    public bool Toggle()
    {
        lock (_lock)
        {
            if (_paused.IsRunning)
            {
                Resume();
                return false;
            }

            Pause();
            return true;
        }
    }

    /// <summary>Blocks while paused. Throws <see cref="OperationCanceledException"/> if the scan is stopped meanwhile.</summary>
    internal void WaitWhilePaused(CancellationToken cancellation) => _running.Wait(cancellation);

    /// <summary>Releases the wait handle.</summary>
    public void Dispose() => _running.Dispose();
}
