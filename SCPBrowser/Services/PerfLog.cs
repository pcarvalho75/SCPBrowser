using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;

namespace SCPBrowser.Services
{
    /// <summary>
    /// Timing log, switched on by the command-line option <c>--perf</c> (optionally followed by a file path). Each stage
    /// of the work (open, load, parse, filter pass, HVP, GO enrichment, classification, PCA, UMAP, redraw) writes one
    /// tab-separated line when it ends: local time, stage, milliseconds, and a detail such as the run count. Lines are
    /// flushed as they are written, so a log survives a crash and can be read while the app runs.
    ///
    /// Off by default. When off, <see cref="Stage"/> returns one shared scope that does nothing, so a call site costs
    /// the formatting of its detail string and nothing else.
    /// </summary>
    public static class PerfLog
    {
        /// <summary>The command-line option that switches the log on.</summary>
        public const string Option = "--perf";

        /// <summary>File name used when <c>--perf</c> is given without a path.</summary>
        public const string DefaultFileName = "scpbrowser-perf.log";

        private static readonly object Gate = new();
        private static StreamWriter? _writer;

        /// <summary>True while lines are being written.</summary>
        public static bool Enabled { get; private set; }

        /// <summary>Full path of the log file, or null when the log is off.</summary>
        public static string? FilePath { get; private set; }

        /// <summary>Where the log goes when <c>--perf</c> is given without a path: beside the error log.</summary>
        public static string DefaultPath => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SCPBrowser", DefaultFileName);

        /// <summary>
        /// Reads <c>--perf [path]</c> from the command-line arguments and starts the log when the option is present.
        /// A path is the next argument when it does not itself start with <c>--</c>. Returns false, with the reason,
        /// when the option is present but the file cannot be opened; the app then runs without the log.
        /// </summary>
        public static bool ConfigureFromArgs(string[]? args, out string? error)
        {
            error = null;
            string? path = RequestedPath(args);
            if (path == null)
                return true;

            try
            {
                Start(path);
                return true;
            }
            catch (Exception ex)
            {
                error = $"The timing log could not be opened at {path}: {ex.Message}";
                return false;
            }
        }

        /// <summary>
        /// The log file the arguments ask for: the argument after <c>--perf</c> unless it starts with <c>--</c>, else
        /// <see cref="DefaultPath"/>. Null when <c>--perf</c> is absent.
        /// </summary>
        public static string? RequestedPath(string[]? args)
        {
            if (args == null)
                return null;

            for (int i = 0; i < args.Length; i++)
            {
                if (!string.Equals(args[i], Option, StringComparison.OrdinalIgnoreCase))
                    continue;
                return i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal)
                    ? args[i + 1]
                    : DefaultPath;
            }
            return null;
        }

        /// <summary>Starts writing to <paramref name="path"/> (appending), after a header line naming this session.</summary>
        public static void Start(string path)
        {
            string fullPath = Path.GetFullPath(path);
            string? dir = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            var stream = new FileStream(fullPath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
            var writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true };

            lock (Gate)
            {
                _writer?.Dispose();
                _writer = writer;
                FilePath = fullPath;
                Enabled = true;
                string version = typeof(PerfLog).Assembly.GetName().Version?.ToString() ?? "unknown";
                _writer.WriteLine(string.Format(CultureInfo.InvariantCulture,
                    "# SCPBrowser {0} timing log, process {1}, started {2:yyyy-MM-dd HH:mm:ss}",
                    version, Environment.ProcessId, DateTime.Now));
                _writer.WriteLine("# time\tstage\tms\tdetail");
            }
        }

        /// <summary>Stops writing and closes the file. Safe to call when the log is off.</summary>
        public static void Stop()
        {
            lock (Gate)
            {
                Enabled = false;
                FilePath = null;
                _writer?.Dispose();
                _writer = null;
            }
        }

        /// <summary>
        /// Starts timing one stage; the line is written when the returned scope is disposed. Use with
        /// <c>using var perf = PerfLog.Stage("filter");</c>. <see cref="Scope.Detail"/> can be set before the end,
        /// once the counts are known.
        /// </summary>
        public static Scope Stage(string stage, string? detail = null) =>
            Enabled ? new Scope(stage, detail) : Scope.Off;

        /// <summary>Writes one line for a stage whose duration was measured elsewhere.</summary>
        public static void Write(string stage, double milliseconds, string? detail = null)
        {
            if (!Enabled)
                return;

            string line = string.Format(CultureInfo.InvariantCulture, "{0:yyyy-MM-dd HH:mm:ss.fff}\t{1}\t{2:0.0}\t{3}",
                DateTime.Now, stage, milliseconds, Clean(detail));
            lock (Gate)
            {
                try
                {
                    _writer?.WriteLine(line);
                }
                catch (Exception ex)
                {
                    // A full disk or a removed folder must not take the app down for the sake of a timing line.
                    Debug.WriteLine($"[PerfLog] {ex.Message}");
                }
            }
        }

        // Tabs and line breaks would split one entry over several columns or lines.
        private static string Clean(string? detail) =>
            string.IsNullOrEmpty(detail) ? string.Empty
            : detail.Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ');

        /// <summary>One timed stage. Disposing it writes the line once.</summary>
        public sealed class Scope : IDisposable
        {
            internal static readonly Scope Off = new();

            private readonly string? _stage; // null only in the shared scope used while the log is off
            private readonly long _startTimestamp;
            private string? _detail;
            private bool _written;

            private Scope()
            {
                _written = true;
            }

            internal Scope(string stage, string? detail)
            {
                _stage = stage;
                _detail = detail;
                _startTimestamp = Stopwatch.GetTimestamp();
            }

            /// <summary>
            /// Text written after the duration, such as run and protein counts. The shared scope used while the log is
            /// off keeps nothing, so call sites shared by every pass cannot make it grow.
            /// </summary>
            public string? Detail
            {
                get => _detail;
                set
                {
                    if (_stage != null)
                        _detail = value;
                }
            }

            public void Dispose()
            {
                if (_written)
                    return;
                _written = true;
                Write(_stage!, Stopwatch.GetElapsedTime(_startTimestamp).TotalMilliseconds, Detail);
            }
        }
    }
}
