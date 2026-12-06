using System.Diagnostics;

namespace SCPBrowser.Tests.Views;

/// <summary>
/// Waits for a state the code under test exposes, checked every 10 ms, with a ceiling that no load on the machine
/// reaches: a passing test leaves as soon as the state holds, and a state that never comes fails with what was awaited.
/// </summary>
internal static class ViewWait
{
    /// <summary>Longer than any step of these tests takes on a machine running every other suite beside them.</summary>
    public static readonly TimeSpan Ceiling = TimeSpan.FromMinutes(5);

    public static async Task UntilAsync(Func<bool> holds, string what)
    {
        var waited = Stopwatch.StartNew();
        while (!holds() && waited.Elapsed < Ceiling)
            await Task.Delay(10);
        Assert.True(holds(), $"Waited {Ceiling.TotalMinutes:0} minutes for {what}.");
    }

    public static async Task UntilAsync(Func<Task<bool>> holds, string what)
    {
        var waited = Stopwatch.StartNew();
        while (!await holds() && waited.Elapsed < Ceiling)
            await Task.Delay(10);
        Assert.True(await holds(), $"Waited {Ceiling.TotalMinutes:0} minutes for {what}.");
    }
}
