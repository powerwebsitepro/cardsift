namespace Cardsift.Scanning;

/// <summary>What every step of reading one file needs, passed down as one value.</summary>
/// <param name="OnEvent">Called with each finding, and each part that wasn't scanned, in the order found.</param>
/// <param name="Pause">Lets the user pause the scan; <see langword="null"/> when it can't be paused.</param>
/// <param name="Cancellation">Stops the scan.</param>
/// <param name="InPdf">Whether a PDF is being read: a PDF in it (attached, or in a ZIP attached to it) is scanned raw.</param>
internal readonly record struct ScanContext(Action<FileEvent> OnEvent, ScanPause? Pause, CancellationToken Cancellation, bool InPdf = false)
{
    /// <summary>Stops here if the scan was cancelled, and waits here while it's paused.</summary>
    public void Checkpoint()
    {
        Cancellation.ThrowIfCancellationRequested();
        Pause?.WaitWhilePaused(Cancellation);
    }
}
