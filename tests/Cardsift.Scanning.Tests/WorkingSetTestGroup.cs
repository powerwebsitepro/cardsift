namespace Cardsift.Scanning.Tests;

/// <summary>
/// Tests that measure how much memory the process may lock. That limit belongs to the whole process, and every scan
/// raises it while its read buffers are locked (one per scanning thread), so these tests run on their own, never in
/// parallel with a scan.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class WorkingSetTestGroup
{
    public const string Name = "Working set";
}
