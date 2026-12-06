namespace Cardsift.Detection;

/// <summary>
/// Finds card numbers and track data in a stream of bytes fed in chunks of any size. The input is read
/// as ASCII/UTF-8 and as UTF-16 (little- and big-endian) in one pass.
/// </summary>
/// <remarks>
/// <para>Results do not depend on how the input is split into chunks.</para>
/// <para>A session is reusable: call <see cref="Reset"/> before each new input. It is not thread-safe;
/// use one session per thread. <see cref="Dispose"/> clears all internal buffers.</para>
/// </remarks>
/// <example>
/// <code>
/// using var session = new DetectionSession();
/// var findings = new List&lt;Finding&gt;();
/// while ((n = stream.Read(buffer)) &gt; 0) session.Feed(buffer.AsSpan(0, n), findings);
/// session.Complete(findings);
/// </code>
/// </example>
public sealed class DetectionSession : IDisposable
{
    private readonly Lane[] _lanes =
    [
        new(wide: false, alignment: 0),
        new(wide: true, alignment: 0),
        new(wide: true, alignment: 1),
    ];

    private readonly List<Finding> _scratch = [];
    private bool _completed;
    private bool _disposed;

    /// <summary>Clears all state so the session can scan a new input.</summary>
    public void Reset()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        foreach (Lane lane in _lanes)
        {
            lane.Reset();
        }

        _scratch.Clear();
        _completed = false;
    }

    /// <summary>Scans the next chunk and adds any findings that are now certain, in offset order.</summary>
    public void Feed(ReadOnlySpan<byte> chunk, ICollection<Finding> findings)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(findings);
        if (_completed)
        {
            throw new InvalidOperationException("Call Reset before feeding a new input.");
        }

        foreach (Lane lane in _lanes)
        {
            lane.Append(chunk);
            lane.Process(final: false, _scratch);
        }

        Flush(findings);
    }

    /// <summary>Ends the input and adds the remaining findings.</summary>
    public void Complete(ICollection<Finding> findings)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(findings);
        if (_completed)
        {
            return;
        }

        foreach (Lane lane in _lanes)
        {
            lane.Process(final: true, _scratch);
        }

        _completed = true;
        Flush(findings);
    }

    /// <summary>Convenience method: scans a whole buffer.</summary>
    public static IReadOnlyList<Finding> Scan(ReadOnlySpan<byte> data)
    {
        using var session = new DetectionSession();
        var findings = new List<Finding>();
        session.Feed(data, findings);
        session.Complete(findings);
        return findings;
    }

    private void Flush(ICollection<Finding> findings)
    {
        _scratch.Sort(static (a, b) => a.ByteOffset.CompareTo(b.ByteOffset));
        foreach (Finding f in _scratch)
        {
            findings.Add(f);
        }

        _scratch.Clear();
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        foreach (Lane lane in _lanes)
        {
            lane.Dispose();
        }

        _disposed = true;
    }
}
