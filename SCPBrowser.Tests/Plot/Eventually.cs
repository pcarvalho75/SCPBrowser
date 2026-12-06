using System.Diagnostics;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Plot
{
    /// <summary>
    /// Waits for something the UI thread does later (a timer that fires after a quiet interval, a save that is not
    /// awaited) by its result rather than by a fixed sleep: the condition is checked until it holds, so a busy machine
    /// only makes the wait longer and a quiet one makes it short. The limit is a ceiling no load reaches (the waits are
    /// for milliseconds to seconds of work), so it fails only a test whose condition never comes; a passing test leaves
    /// as soon as the condition holds.
    /// </summary>
    internal static class Eventually
    {
        public static readonly TimeSpan Limit = TimeSpan.FromMinutes(5);

        /// <summary>Checks <paramref name="condition"/> on the STA thread until it is true; fails after <see cref="Limit"/>.</summary>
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

        /// <summary>Awaits <paramref name="condition"/> (read off the STA thread, a database for example) until it is true; fails after <see cref="Limit"/>.</summary>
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

        /// <summary>
        /// For a test already running on the STA thread: checks <paramref name="condition"/> there, yielding between
        /// checks so the work it waits for can run, until it is true; fails after <see cref="Limit"/>.
        /// </summary>
        public static async Task UntilHereAsync(Func<bool> condition, string what)
        {
            var watch = Stopwatch.StartNew();
            while (!condition())
            {
                if (watch.Elapsed > Limit)
                    throw new TimeoutException($"Still waiting for {what} after {Limit.TotalSeconds:F0} s.");
                await Task.Delay(10);
            }
        }
    }
}
