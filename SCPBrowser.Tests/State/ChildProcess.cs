using System.Diagnostics;
using System.Text;

namespace SCPBrowser.Tests.State;

/// <summary>
/// Runs a program the way the tests start the scripted application: no window, standard output and error drained as they
/// arrive (so a child that writes a lot cannot block on a full pipe), and ended with its whole process tree when it has
/// not finished within the time given, or as soon as it shows a window on the desktop.
/// </summary>
internal static class ChildProcess
{
    /// <param name="WindowSeen">True when the child showed a window on the desktop; it was then killed at once.</param>
    public sealed record Result(int ExitCode, bool TimedOut, string Output, string Errors, TimeSpan Elapsed, bool WindowSeen)
    {
        /// <summary>The child's peak working set, as last read while it ran (read every 50 ms); 0 when never read.</summary>
        public long PeakWorkingSet { get; init; }

        /// <summary>The processor time the child used, user and kernel; zero when it could not be read.</summary>
        public TimeSpan ProcessorTime { get; init; }
    }

    public static Result Run(string fileName, IEnumerable<string> arguments, TimeSpan timeout,
        IDictionary<string, string>? environment = null, bool belowNormalPriority = false)
    {
        var start = new ProcessStartInfo(fileName)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (string argument in arguments)
            start.ArgumentList.Add(argument);
        if (environment != null)
            foreach (var (key, value) in environment)
                start.Environment[key] = value;

        var output = new StringBuilder();
        var errors = new StringBuilder();
        var watch = Stopwatch.StartNew();
        using var process = new Process { StartInfo = start };
        process.OutputDataReceived += (_, e) => { if (e.Data != null) lock (output) output.AppendLine(e.Data); };
        process.ErrorDataReceived += (_, e) => { if (e.Data != null) lock (errors) errors.AppendLine(e.Data); };
        process.Start();
        if (belowNormalPriority)
        {
            try { process.PriorityClass = ProcessPriorityClass.BelowNormal; }
            catch (InvalidOperationException) { }   // it has already ended
        }
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        // Every 50 ms: has the child put a window on the desktop? If so it is ended at once, before anyone sees it.
        bool windowSeen = false;
        bool timedOut = true;
        long peakWorkingSet = 0;
        while (watch.Elapsed < timeout)
        {
            try
            {
                process.Refresh();
                peakWorkingSet = Math.Max(peakWorkingSet, process.PeakWorkingSet64);
            }
            catch (InvalidOperationException) { }   // it ended in between
            if (process.WaitForExit(50))
            {
                timedOut = false;
                break;
            }
            if (ProjectWindow.VisibleWindowsOf((uint)process.Id) > 0)
            {
                windowSeen = true;
                break;
            }
        }
        if (timedOut || windowSeen)
        {
            try { process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }   // it ended in between
            process.WaitForExit(TimeSpan.FromSeconds(10));
        }
        else
        {
            process.WaitForExit();   // lets the output readers finish
        }

        TimeSpan processorTime = TimeSpan.Zero;
        try { processorTime = process.TotalProcessorTime; }
        catch (InvalidOperationException) { }
        catch (System.ComponentModel.Win32Exception) { }

        lock (output) lock (errors)
            return new Result(timedOut || windowSeen ? -1 : process.ExitCode, timedOut && !windowSeen, output.ToString(), errors.ToString(),
                watch.Elapsed, windowSeen) { PeakWorkingSet = peakWorkingSet, ProcessorTime = processorTime };
    }
}
