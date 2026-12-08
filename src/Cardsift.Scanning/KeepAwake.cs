namespace Cardsift.Scanning;

/// <summary>
/// Stops Windows from going to sleep because the computer is idle, for as long as the scan runs. The screen can
/// still turn off, and the user can still choose Sleep or close the lid. Windows ties the request to the calling
/// thread, so dispose it on the thread that started it; it also ends when that thread or the process exits.
/// </summary>
internal sealed class KeepAwake : IDisposable
{
    private bool _disposed;

    private KeepAwake(bool active) => Active = active;

    /// <summary>False when Windows refused the request; the scan runs anyway.</summary>
    public bool Active { get; }

    public static KeepAwake Start() =>
        new(NativeMethods.SetThreadExecutionState(NativeMethods.EsContinuous | NativeMethods.EsSystemRequired) != 0);

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (Active)
        {
            _ = NativeMethods.SetThreadExecutionState(NativeMethods.EsContinuous); // nothing to do if it fails: thread exit ends it too
        }
    }
}
