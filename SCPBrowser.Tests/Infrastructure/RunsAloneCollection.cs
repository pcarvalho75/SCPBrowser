namespace SCPBrowser.Tests.Infrastructure;

/// <summary>
/// Tests that measure whether the UI thread is free, or anything else that other tests running at the same time would
/// disturb, join this collection: xUnit runs it on its own, never in parallel with another test.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class RunsAloneCollection
{
    public const string Name = "Runs alone";
}
