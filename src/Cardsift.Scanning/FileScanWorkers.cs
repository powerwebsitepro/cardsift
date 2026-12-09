using System.Collections.Concurrent;
using System.Threading.Channels;
using Cardsift.Detection;

namespace Cardsift.Scanning;

/// <summary>
/// Reads several files at once. A fixed set of worker threads each have their own <see cref="FileScanner"/>, and so
/// their own pinned, locked read buffer. The scan's thread hands out files with <see cref="Start"/> and collects
/// them with <see cref="Collect"/> in the order it handed them out, so one thread writes the whole report, in the
/// same order whatever the number of workers.
/// </summary>
/// <remarks>
/// <para>Opening a file is slow, often slower than reading it: antivirus checks each file as it's opened. With one
/// thread the disk and the CPU wait for each other; with several, those waits overlap.</para>
/// <para>Workers never write the report or the log. A worker passes a file's findings (masked only) to the scan's
/// thread as it finds them. Until the scan's thread reaches that file, at most <see cref="FindingsHeld"/> of its
/// findings wait in memory; past that the worker waits too. Workers take files in the order they're handed out, so
/// the file the scan's thread waits for has always been started and can always finish.</para>
/// </remarks>
internal sealed class FileScanWorkers : IDisposable
{
    /// <summary>Findings of one file kept in memory before the worker reading it waits for the scan's thread.</summary>
    internal const int FindingsHeld = 1024;

    private readonly BlockingCollection<Job> _queue;
    private readonly FileScanner[] _scanners;
    private readonly Thread[] _threads;
    private readonly CancellationTokenSource _stop;
    private readonly ScanPause? _pause;
    private bool _disposed;

    /// <summary>A file handed to a worker.</summary>
    internal sealed class Job(string path, string? finalPath)
    {
        public string Path { get; } = path;

        public string? FinalPath { get; } = finalPath;

        public Channel<Finding> Findings { get; } = Channel.CreateBounded<Finding>(
            new BoundedChannelOptions(FindingsHeld) { SingleReader = true, SingleWriter = true, FullMode = BoundedChannelFullMode.Wait });

        public TaskCompletionSource<FileScanResult> Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public FileScanWorkers(int threads, Func<FileScanner> createScanner, ScanPause? pause, CancellationToken cancellation)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(threads, 1);
        _pause = pause;
        _stop = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        // No limit here: a full queue would block Start while every worker waits for the scan's thread to take findings,
        // and the scan's thread would never get to take them. The caller limits how many files it hands out.
        _queue = new BlockingCollection<Job>(new ConcurrentQueue<Job>());
        _scanners = new FileScanner[threads];
        _threads = new Thread[threads];
        try
        {
            for (int i = 0; i < threads; i++)
            {
                _scanners[i] = createScanner();
            }
        }
        catch
        {
            foreach (FileScanner? scanner in _scanners)
            {
                scanner?.Dispose();
            }

            _queue.Dispose();
            _stop.Dispose();
            throw;
        }

        for (int i = 0; i < threads; i++)
        {
            FileScanner scanner = _scanners[i];
            _threads[i] = new Thread(() => Work(scanner)) { IsBackground = true, Name = $"cardsift scan {i + 1}" };
            _threads[i].Start();
        }
    }

    public IReadOnlyList<FileScanner> Scanners => _scanners;

    /// <summary>
    /// Queues a file for the next free worker. Never waits, so the caller must limit how many files it hands out
    /// before collecting them.
    /// </summary>
    public Job Start(string path, string? finalPath)
    {
        var job = new Job(path, finalPath);
        _queue.Add(job, _stop.Token);
        return job;
    }

    /// <summary>
    /// Passes <paramref name="job"/>'s findings to <paramref name="onFinding"/> as they come, then returns its result.
    /// Rethrows cancellation and anything that isn't about the file (such as running out of memory), as reading the
    /// file on this thread would.
    /// </summary>
    public static FileScanResult Collect(Job job, Action<Finding> onFinding, CancellationToken cancellation)
    {
        ChannelReader<Finding> findings = job.Findings.Reader;
        do
        {
            while (findings.TryRead(out Finding? f))
            {
                onFinding(f);
            }
        }
        while (findings.WaitToReadAsync(cancellation).AsTask().GetAwaiter().GetResult());

        return job.Done.Task.GetAwaiter().GetResult();
    }

    private void Work(FileScanner scanner)
    {
        CancellationToken stop = _stop.Token;
        try
        {
            foreach (Job job in _queue.GetConsumingEnumerable(stop))
            {
                ChannelWriter<Finding> findings = job.Findings.Writer;
                try
                {
                    FileScanResult result = scanner.Scan(job.Path, f =>
                    {
                        while (!findings.TryWrite(f))
                        {
                            _ = findings.WaitToWriteAsync(stop).AsTask().GetAwaiter().GetResult();
                        }
                    }, stop, _pause, job.FinalPath);
                    findings.Complete();
                    job.Done.SetResult(result);
                }
#pragma warning disable CA1031 // passed on to the scan's thread, which handles it as if it had read the file itself
                catch (Exception ex)
#pragma warning restore CA1031
                {
                    findings.TryComplete();
                    job.Done.SetException(ex);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // the scan stopped
        }
    }

    /// <summary>Stops the workers, waits for them, then wipes and releases their read buffers.</summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _stop.Cancel();
        _queue.CompleteAdding();
        foreach (Thread thread in _threads)
        {
            thread.Join();
        }

        // Only after every worker has stopped: disposing a scanner wipes and unlocks its buffer.
        foreach (FileScanner scanner in _scanners)
        {
            scanner.Dispose();
        }

        _queue.Dispose();
        _stop.Dispose();
    }
}
