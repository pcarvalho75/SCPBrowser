using System.Diagnostics;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Plot
{
    /// <summary>
    /// Waits for something the UI thread does later (a timer that fires after a quiet interval, a save that is not
    /// awaited) by its result rather than by a fixed sleep: the condition is checked on the STA thread until it holds,
    /// so a busy machine only makes the wait longer and a quiet one makes it short.
    /// </summary>
    internal static class Eventually
    {
        private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);

        /// <summary>Checks <paramref name="condition"/> on the STA thread until it is true; fails after 30 s.</summary>
        public static void Until(Func<bool> condition, string what)
        {
            var watch = Stopwatch.StartNew();
            while (!Sta.Run(condition))
            {
                if (watch.Elapsed > Limit)
                    throw new TimeoutException($"Still waiting for {what} after {Limit.TotalSeconds:F0} s.");
                Thread.Sleep(10);
            }
            Sta.WaitForIdle();
        }

        /// <summary>Awaits <paramref name="condition"/> (read off the STA thread, a database for example) until it is true; fails after 30 s.</summary>
        public static async Task UntilAsync(Func<Task<bool>> condition, string what)
        {
            var watch = Stopwatch.StartNew();
            while (!await condition())
            {
                if (watch.Elapsed > Limit)
                    throw new TimeoutException($"Still waiting for {what} after {Limit.TotalSeconds:F0} s.");
                await Task.Delay(10);
            }
        }
    }
}
