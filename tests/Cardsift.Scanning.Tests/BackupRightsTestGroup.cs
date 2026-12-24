namespace Cardsift.Scanning.Tests;

/// <summary>
/// Tests that turn backup rights on or off. The rights belong to the whole test process, not one thread: while
/// they are on, folders and files that other tests deny themselves can be read, and those tests fail now and then.
/// So these tests run on their own, after the others, never in parallel with anything.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class BackupRightsTestGroup
{
    public const string Name = "Backup rights";
}
