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

    /// <summary>
    /// Starts a timer in this flow on the shared dispatcher and waits until its tick, which raises
    /// <paramref name="text"/>, has run. The tick is queued at Normal priority, in turn with the other tests' work on that
    /// dispatcher: at a timer's default, Background, it runs only once the dispatcher has nothing else to do, and a
    /// suite that keeps the dispatcher busy put that off past any short limit. The wait ends with the tick; its limit
    /// (<see cref="LoadProject.Ceiling"/>) is reached only by a hang. Priority does not change what the timer carries:
    /// its tick runs in the flow it was started in.
    /// </summary>
    private static Task TimerRaisesAsync(string text) => Sta.RunAsync(async () =>
    {
        var ticked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var timer = new DispatcherTimer(DispatcherPriority.Normal) { Interval = TimeSpan.Zero };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            Raise(text);
            ticked.TrySetResult();
        };
        timer.Start();
        try { await ticked.Task.WaitAsync(LoadProject.Ceiling); }
        finally { timer.Stop(); }
    });

    [Fact]
    public async Task ADispatcherTimerStartedInTheScopeRecordsItsMessage()
    {
        using var record = TestMessages.Start();
        await TimerRaisesAsync("from the timer");

        Assert.Equal(["from the timer"], Texts(record));
    }

    /// <summary>
    /// Keeps the shared dispatcher busy, as a full suite does: a queue of short jobs at <paramref name="priority"/>,
    /// refilled from a thread of its own until disposed.
    /// </summary>
    private sealed class DispatcherFlood : IDisposable
    {
        private volatile bool _stop;
        private int _queued;
        private readonly Thread _thread;

        public DispatcherFlood(DispatcherPriority priority, int depth = 50)
        {
            _thread = new Thread(() =>
            {
                while (!_stop)
                {
                    if (Volatile.Read(ref _queued) >= depth)
                    {
                        Thread.Sleep(0);
                        continue;
                    }
                    Interlocked.Increment(ref _queued);
                    Sta.Dispatcher.BeginInvoke(priority, () =>
                    {
                        Thread.SpinWait(20_000);
                        Interlocked.Decrement(ref _queued);
                    });
                }
            }) { IsBackground = true, Name = "Dispatcher flood" };
            _thread.Start();
        }

        public void Dispose()
        {
            _stop = true;
            _thread.Join();
        }
    }

    [BenchmarkFact]
    public async Task ADispatcherTimerStartedInTheScopeRecordsItsMessageTwentyTimesOnAFloodedDispatcher()
    {
        using var normal = new DispatcherFlood(DispatcherPriority.Normal);
        using var render = new DispatcherFlood(DispatcherPriority.Render);
        for (int i = 0; i < 20; i++)
        {
            using var record = TestMessages.Start();
            await TimerRaisesAsync($"tick {i}");
            Assert.Equal([$"tick {i}"], Texts(record));
        }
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
