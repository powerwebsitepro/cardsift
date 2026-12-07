using Cardsift.Cli;
using Cardsift.Scanning;

using var cancellation = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    // First Ctrl+C: stop after the current chunk and write the summary. A second one ends the process.
    if (!cancellation.IsCancellationRequested)
    {
        e.Cancel = true;
        cancellation.Cancel();
    }
};

try
{
    bool interactive = !Console.IsOutputRedirected && !Console.IsInputRedirected;
    return App.Run(args, Console.Out, Console.Error, cancellation.Token,
        showProgress: !Console.IsOutputRedirected, pauseKey: interactive);
}
#pragma warning disable CA1031 // last-resort handler: never print raw exception text
catch (Exception ex)
#pragma warning restore CA1031
{
    Console.Error.WriteLine($"cardsift failed: {ex.GetType().FullName}");
    return ExitCodes.Error;
}
