using System.Windows.Threading;

namespace SCPBrowser.Tests.Infrastructure;

/// <summary>
/// Collects what a test expects nothing to hold any more. Work queued on the shared window thread (<see cref="Sta"/>)
/// can hold an object until it runs, at any priority and from any test running beside this one (a layout pass, a
/// Loaded event, a yield at ContextIdle), so between collections the window thread is drained down to its lowest
/// priority, SystemIdle, and not only past Normal. Every test that checks a <see cref="WeakReference"/> goes through
/// here, so that "still held" means held by the code under test.
/// </summary>
public static class Garbage
{
    /// <summary>How long a drain waits for the window thread to reach SystemIdle before the collection goes on.</summary>
    private static readonly TimeSpan DrainLimit = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Whether <paramref name="reference"/>'s object is collected, after up to <paramref name="rounds"/> collections,
    /// each followed by a drain of the window thread. Await it off the window thread.
    /// </summary>
    public static async Task<bool> CollectedAsync(WeakReference reference, int rounds = 3)
    {
        for (int i = 0; i < rounds && reference.IsAlive; i++)
        {
            Collect();
            await DrainWindowThreadAsync();
        }
        Collect();
        return !reference.IsAlive;
    }

    /// <summary>
    /// The synchronous form, for code that cannot await (a callback of the code under test): collects, drains the
    /// window thread when called from another thread, and collects again.
    /// </summary>
    public static void CollectAndDrain()
    {
        Collect();
        if (!Sta.Dispatcher.CheckAccess())
            DrainWindowThreadAsync().GetAwaiter().GetResult();
        Collect();
    }

    private static void Collect()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
    }

    /// <summary>Waits until the window thread has run everything queued above SystemIdle, or for <see cref="DrainLimit"/>.</summary>
    private static Task DrainWindowThreadAsync() =>
        Task.WhenAny(Sta.Dispatcher.InvokeAsync(static () => { }, DispatcherPriority.SystemIdle).Task, Task.Delay(DrainLimit));
}
