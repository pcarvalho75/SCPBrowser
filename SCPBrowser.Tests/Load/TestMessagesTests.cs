using System.Windows;
using System.Windows.Threading;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Load;

/// <summary>
/// A test's own message record holds what its flow raised, on the shared dispatcher, after an await or in a task it
/// started, and nothing another flow raised at the same time; a record a helper starts inside it passes its messages on.
/// </summary>
public sealed class TestMessagesTests
{
    private static void Raise(string text) => AppMessageBox.Show(text, "Record test", MessageBoxButton.OK, MessageBoxImage.Information);

    private static string[] Texts(TestMessages record) => record.Select(m => m.Text).ToArray();

    /// <summary>Runs <paramref name="work"/> in a flow of its own, as another test class runs: nothing of this flow goes with it.</summary>
    private static Task<T> InAnotherFlow<T>(Func<Task<T>> work)
    {
        using (ExecutionContext.SuppressFlow())
            return Task.Run(work);
    }

    [Fact]
    public async Task ATestsRecordHoldsItsOwnMessagesAndNoneAnotherFlowRaisesMeanwhile()
    {
        using var ownMessages = TestMessages.Start();
        var otherStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ownRaised = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        // The other flow raises on the same dispatcher between this flow's messages.
        var theirs = InAnotherFlow(async () =>
        {
            using var otherMessages = TestMessages.Start();
            otherStarted.SetResult();
            await ownRaised.Task;
            await Sta.RunAsync(() => { Raise("theirs"); return Task.CompletedTask; });
            return Texts(otherMessages);
        });
        await otherStarted.Task;

        await Sta.RunAsync(async () =>
        {
            Raise("on the dispatcher");
            ownRaised.SetResult();
            await theirs;
            await Task.Run(() => Raise("in a task it started"));
            await Task.Yield();
            Raise("after an await");
        });
        Raise("off the dispatcher");

        Assert.Equal(["on the dispatcher", "in a task it started", "after an await", "off the dispatcher"], Texts(ownMessages));
        Assert.Equal(["theirs"], await theirs);
    }

    [Fact]
    public async Task ARecordStartedInsideAnotherPassesItsMessagesOnAndEndsWithItsFlow()
    {
        using var ownMessages = TestMessages.Start();

        async Task<string[]> Helper()
        {
            using var helperMessages = TestMessages.Start();
            await Sta.RunAsync(() => { Raise("in the helper"); return Task.CompletedTask; });
            return Texts(helperMessages);
        }

        string[] helper = await Helper();
        Raise("after the helper");

        Assert.Equal(["in the helper"], helper);
        Assert.Equal(["in the helper", "after the helper"], Texts(ownMessages));
    }

    [Fact]
    public async Task ADispatcherTimerStartedInTheScopeRecordsItsMessage()
    {
        using var record = TestMessages.Start();
        await Sta.RunAsync(async () =>
        {
            var ticked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1) };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                Raise("from the timer");
                ticked.SetResult();
            };
            timer.Start();
            try { await ticked.Task.WaitAsync(TimeSpan.FromSeconds(15)); }
            finally { timer.Stop(); }
        });

        Assert.Equal(["from the timer"], Texts(record));
    }

    [Fact]
    public async Task WorkResumingAfterAnInnerRecordClosesOnlyReachesTheOpenOuterRecord()
    {
        using var outer = TestMessages.Start();
        using var inner = TestMessages.Start();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task queued = Task.Run(async () =>
        {
            await release.Task;
            Raise("after the inner record closed");
        });

        inner.Dispose();
        release.SetResult();
        await queued;

        Assert.Empty(inner);
        Assert.Equal(["after the inner record closed"], Texts(outer));
    }
}
