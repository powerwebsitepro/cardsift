namespace Cardsift.Scanning;

/// <summary>
/// Adds up the size of the files a scan will read, on a separate low-priority thread, so the console can show
/// how far along the scan is and estimate the time left. It walks the same targets and exclusions as the scan
/// but only lists folders; file contents are never read. Listing is much faster than reading, so the total
/// is usually known early in the scan.
/// </summary>
internal sealed class SizeEstimate : IDisposable
{
    private readonly CancellationTokenSource _stop;
    private readonly Task _task;
    private long _total = -1;
    private bool _disposed;

    private SizeEstimate(IReadOnlyList<string> targets, IReadOnlyList<string> exclusions, ScanPause? pause, CancellationToken cancellation)
    {
        _stop = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        CancellationToken token = _stop.Token;
        _task = Task.Factory.StartNew(
            () => Count(targets, exclusions, pause, token),
            token,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
    }

    /// <summary>Total bytes of the files to scan, or <see langword="null"/> while still counting (or if counting failed).</summary>
    public long? Total => Volatile.Read(ref _total) is long total and >= 0 ? total : null;

    /// <summary>Starts counting in the background.</summary>
    public static SizeEstimate Start(IReadOnlyList<string> targets, IReadOnlyList<string> exclusions, CancellationToken cancellation,
        ScanPause? pause = null) =>
        new(targets, exclusions, pause, cancellation);

    /// <summary>Waits until counting is finished (tests only).</summary>
    internal bool WaitForTotal(TimeSpan timeout)
    {
        try
        {
            return _task.Wait(timeout);
        }
        catch (AggregateException)
        {
            return true;
        }
    }

    private void Count(IReadOnlyList<string> targets, IReadOnlyList<string> exclusions, ScanPause? pause, CancellationToken token)
    {
        Thread.CurrentThread.Priority = ThreadPriority.BelowNormal;
        long sum = 0;
        try
        {
            foreach (WalkItem item in FileWalker.Walk(targets, exclusions))
            {
                token.ThrowIfCancellationRequested();
                pause?.WaitWhilePaused(token); // a paused scan also stops listing folders
                if (item.Kind == WalkItemKind.File)
                {
                    sum += item.Length;
                }
            }

            Volatile.Write(ref _total, sum);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The estimate is only for display: if listing fails unexpectedly, the console shows no time left.
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _stop.Cancel();
        try
        {
            _task.Wait();
        }
        catch (AggregateException)
        {
            // Cancelled, which is expected when the scan ends before counting does.
        }

        _stop.Dispose();
    }
}
