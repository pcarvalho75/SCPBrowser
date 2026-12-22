using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SCPBrowser.Models;

namespace SCPBrowser.Services
{
    /// <summary>An action of a script that cannot run as written (unknown verb, missing value, no such plate).</summary>
    public sealed class ScriptException : Exception
    {
        public ScriptException(string message) : base(message) { }
    }

    /// <summary>
    /// One step of a script file. <see cref="Do"/> names it: open, switchProject (project), setProteinCutoff,
    /// setUpperProteinCutoff (value), setContaminantCutoff (value, percent as the slider shows), tickPlate, untickPlate
    /// (plate), excludeRun, restoreRun (run, from: histogram or explorer), reclassify, showTab (tab), setView (mode:
    /// PeptideTic, PCA, UMAP), setColour (mode: TargetRatio, BioCondition, Plate, CellType, KMeans), openProjectBrowser,
    /// openExportPanel, wait (value, seconds) and dump (label): a description of every view at that point.
    /// </summary>
    public sealed class ScriptAction
    {
        public string? Do { get; set; }
        public string? Project { get; set; }
        public string? Plate { get; set; }
        public string? Run { get; set; }
        public string? From { get; set; }
        public string? Tab { get; set; }
        public string? Mode { get; set; }
        public string? Label { get; set; }
        public double? Value { get; set; }
    }

    /// <summary>
    /// A script file: <c>{ "timeLimitMinutes": 60, "actions": [ { "do": "open", "project": "..." }, ... ] }</c>. The time
    /// limit covers the whole run; past it the process records the fact in the dump and ends.
    /// </summary>
    public sealed class ScriptFile
    {
        public double? TimeLimitMinutes { get; set; }
        public List<ScriptAction> Actions { get; set; } = new();
    }

    /// <summary>What a scripted run did and saw, written as the dump file.</summary>
    public sealed class ScriptReport
    {
        public string Script { get; set; } = string.Empty;
        public string Started { get; set; } = string.Empty;
        public string Finished { get; set; } = string.Empty;
        public int ExitCode { get; set; }
        public string? Error { get; set; }

        /// <summary>What the run was doing when it ended (the step or the picture).</summary>
        public string? Doing { get; set; }

        public List<ScriptStep> Steps { get; set; } = new();
        public List<ScriptDump> Dumps { get; set; } = new();
        public List<ViewState> Final { get; set; } = new();
        public List<string> Pictures { get; set; } = new();
        public List<string> PictureErrors { get; set; } = new();
        public List<ScriptMessageBox> MessageBoxes { get; set; } = new();
        public int WindowsLeftOpen { get; set; }
    }

    public sealed class ScriptStep
    {
        public int Index { get; set; }
        public ScriptAction Action { get; set; } = new();
        public bool Ok { get; set; }
        public string? Error { get; set; }
        public long Milliseconds { get; set; }
    }

    public sealed class ScriptDump
    {
        public string Label { get; set; } = string.Empty;
        public int AfterStep { get; set; }
        public List<ViewState> Views { get; set; } = new();
    }

    /// <summary>A message the program raised during the run (no box was shown), and the button that answered it.</summary>
    public sealed class ScriptMessageBox
    {
        /// <summary>The step running when it was raised; -1 after the last step (pictures, closing).</summary>
        public int Step { get; set; }
        public string Title { get; set; } = string.Empty;
        public string Text { get; set; } = string.Empty;
        public string Icon { get; set; } = string.Empty;
        public string Answer { get; set; } = string.Empty;
    }

    /// <summary>What a script drives: the main window, or a stand-in in tests.</summary>
    public interface IScriptHost
    {
        /// <summary>Called once before the first action.</summary>
        void BeginScript();

        /// <summary>Runs one action through the code its control runs and returns when the host is idle again.</summary>
        Task RunActionAsync(ScriptAction action);

        IReadOnlyList<ViewState> DescribeViews();

        /// <summary>The pictures to save at the end, each with how to bring it on screen.</summary>
        IEnumerable<(string Name, Func<Task<FrameworkElement?>> Show)> Pictures();

        void Close();

        /// <summary>What the host is still busy with, for the dump of a run its time limit ended; called on the host's thread.</summary>
        string DescribeWork();
    }

    /// <summary>
    /// Runs a script file, unattended: <c>SCPBrowser.exe --script actions.json --dump state.json</c>. Nothing appears on the
    /// desktop: the window is created hidden and every message the program raises is recorded instead of shown (see
    /// <see cref="AppMessageBox"/>), answered with the default button. Every action runs and is waited for in turn; an
    /// action fails when it throws or when the program reports an error or a warning while it runs, and the rest are then
    /// skipped. After the last action every view is described once more, one PNG is saved per tab (beside the dump, named
    /// after it), the window is closed and the dump is written. The whole run has a time limit (60 minutes unless the
    /// script sets one); past it the dump is written as it stands and the process ends. Exit code: 0 when every action
    /// ran, 1 when one failed or a picture could not be saved, 2 when the script could not be read, 3 when the run itself
    /// broke off (the window could not be made, prepared, described or closed), 4 when the time limit ended the run. The
    /// dump is written in each case and says where the run stood.
    /// </summary>
    public static class ScriptRunner
    {
        public const string ScriptOption = "--script";
        public const string DumpOption = "--dump";
        public const int ExitBrokeOff = 3;
        public const int ExitTimeLimit = 4;
        public static readonly TimeSpan DefaultTimeLimit = TimeSpan.FromMinutes(60);

        private static readonly JsonSerializerOptions ReadOptions = new()
        {
            PropertyNameCaseInsensitive = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
        };

        private static readonly JsonSerializerOptions WriteOptions = new()
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        };

        /// <summary>
        /// The script and dump paths the arguments name (the argument after each option). The script is null when
        /// <c>--script</c> is absent; the dump defaults to state.json beside the script.
        /// </summary>
        public static (string? Script, string? Dump) RequestedPaths(string[]? args)
        {
            string? script = ValueAfter(args, ScriptOption);
            if (script == null)
                return (null, null);
            string dump = ValueAfter(args, DumpOption)
                ?? Path.Combine(Path.GetDirectoryName(Path.GetFullPath(script)) ?? ".", "state.json");
            return (script, dump);
        }

        private static string? ValueAfter(string[]? args, string option)
        {
            if (args == null)
                return null;
            int i = Array.FindIndex(args, a => string.Equals(a, option, StringComparison.OrdinalIgnoreCase));
            return i >= 0 && i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal) ? args[i + 1] : null;
        }

        /// <summary>Reads a script file. Throws when it cannot be read or holds no action.</summary>
        public static ScriptFile ReadScript(string path)
        {
            var script = JsonSerializer.Deserialize<ScriptFile>(File.ReadAllText(path), ReadOptions)
                ?? throw new ScriptException("The script file is empty.");
            if (script.Actions == null || script.Actions.Count == 0)
                throw new ScriptException("The script has no actions.");
            return script;
        }

        public const string TimingLogCaption = "SCP Browser - Timing Log";

        /// <summary>
        /// Writes the dump of a run that never began, because the window it drives could not be made, and returns
        /// <see cref="ExitBrokeOff"/>.
        /// </summary>
        public static int ReportNoStart(string scriptPath, string dumpPath, Exception failure)
        {
            var report = new ScriptReport
            {
                Script = Path.GetFullPath(scriptPath),
                Started = Now(),
                Finished = Now(),
                Doing = "making the window",
                Error = $"The run broke off: {failure}",
                ExitCode = ExitBrokeOff,
            };
            TryWriteReport(report, Path.GetFullPath(dumpPath));
            return ExitBrokeOff;
        }

        /// <summary>
        /// Runs the script against <paramref name="host"/> (on its thread), then closes it, and returns the exit code. When
        /// the time limit passes first, the dump is written as it stands and <paramref name="endProcess"/> is called with
        /// <see cref="ExitTimeLimit"/> (by default the process ends there).
        /// </summary>
        public static async Task<int> RunAsync(IScriptHost host, string scriptPath, string dumpPath,
            Action<int>? endProcess = null, TimeSpan? timeLimit = null, string? startWarning = null)
        {
            string fullDump = Path.GetFullPath(dumpPath);
            var report = new ScriptReport { Script = Path.GetFullPath(scriptPath), Started = Now() };
            endProcess ??= EndThisProcess;

            ScriptFile script;
            try
            {
                script = ReadScript(scriptPath);
            }
            catch (Exception ex)
            {
                report.Error = $"The script could not be read: {ex.Message}";
                report.ExitCode = 2;
                host.Close();
                report.WindowsLeftOpen = OpenWindowCount();
                report.Finished = Now();
                WriteReport(report, fullDump);
                return report.ExitCode;
            }

            TimeSpan limit = timeLimit ?? (script.TimeLimitMinutes is double minutes && minutes > 0
                ? TimeSpan.FromMinutes(minutes) : DefaultTimeLimit);
            int finished = 0;
            var done = new ManualResetEventSlim(false);   // not disposed: the watchdog may still be waiting on it
            // A thread, not a timer: a timer that only a stalled await refers to can be collected and never fire.
            var watchdog = new Thread(() =>
            {
                if (done.Wait(limit) || Interlocked.Exchange(ref finished, 1) == 1)
                    return;
                string work;
                try
                {
                    var dispatcher = Application.Current?.Dispatcher;
                    var ask = dispatcher != null ? dispatcher.InvokeAsync(host.DescribeWork).Task : Task.FromResult(host.DescribeWork());
                    work = ask.Wait(TimeSpan.FromSeconds(5)) ? ask.Result : "the window did not answer within 5 seconds";
                }
                catch (Exception ex)
                {
                    work = "the window could not be asked: " + ex.Message;
                }
                lock (report)
                {
                    report.Error = $"The script did not finish within {limit.TotalMinutes:0.##} minutes; the run was ended there. Still working on: {work}.";
                    report.ExitCode = ExitTimeLimit;
                    report.Finished = Now();
                    TryWriteReport(report, fullDump);
                }
                endProcess(ExitTimeLimit);
            })
            { IsBackground = true, Name = "Script time limit" };
            watchdog.Start();

            bool wasUnattended = AppMessageBox.Unattended;
            AppMessageBox.Unattended = true;
            int step = -1;
            var problems = new List<AppMessage>();
            void OnMessage(AppMessage message)
            {
                lock (report)
                {
                    report.MessageBoxes.Add(new ScriptMessageBox
                    {
                        Step = step,
                        Title = message.Caption,
                        Text = message.Text,
                        Icon = IconName(message.Icon),
                        Answer = message.Answer.ToString(),
                    });
                    if (message.IsProblem)
                        problems.Add(message);
                }
            }
            AppMessageBox.Recorded += OnMessage;
            // Said by the program before the runner was listening: a timing log that could not be opened.
            if (startWarning != null)
                AppMessageBox.Show(startWarning, TimingLogCaption, MessageBoxButton.OK, MessageBoxImage.Warning);

            try
            {
                report.Doing = "preparing the window";
                host.BeginScript();
                for (int i = 0; i < script.Actions.Count; i++)
                {
                    ScriptAction action = script.Actions[i];
                    step = i;
                    lock (report) report.Doing = $"step {i}: {action.Do}";
                    var record = new ScriptStep { Index = i, Action = action };
                    int problemsBefore;
                    lock (report) problemsBefore = problems.Count;
                    var watch = Stopwatch.StartNew();
                    try
                    {
                        if (string.Equals(action.Do?.Trim(), "dump", StringComparison.OrdinalIgnoreCase))
                        {
                            var views = host.DescribeViews().ToList();
                            lock (report)
                                report.Dumps.Add(new ScriptDump { Label = action.Label ?? $"after step {i - 1}", AfterStep = i - 1, Views = views });
                        }
                        else
                        {
                            using (PerfLog.Stage("script action", action.Do))
                                await host.RunActionAsync(action);
                        }

                        // The program's handlers report their own failures with a message; such an action did not work.
                        AppMessage? problem;
                        lock (report) problem = problems.Skip(problemsBefore).FirstOrDefault();
                        if (problem != null)
                            record.Error = $"The program reported: {problem.Caption}: {problem.Text}";
                        else
                            record.Ok = true;
                    }
                    catch (Exception ex)
                    {
                        record.Error = ex is ScriptException ? ex.Message : ex.ToString();
                    }
                    record.Milliseconds = watch.ElapsedMilliseconds;
                    lock (report)
                    {
                        report.Steps.Add(record);
                        if (!record.Ok)
                            report.ExitCode = 1;
                    }
                    if (!record.Ok)
                        break;
                }

                step = -1;
                lock (report) report.Doing = "describing the views";
                var final = host.DescribeViews().ToList();
                lock (report) report.Final = final;

                string folder = Path.GetDirectoryName(fullDump) ?? ".";
                Directory.CreateDirectory(folder);
                string stem = Path.GetFileNameWithoutExtension(fullDump);
                foreach (var (name, show) in host.Pictures())
                {
                    lock (report) report.Doing = $"picture {name}";
                    try
                    {
                        FrameworkElement? element;
                        using (PerfLog.Stage("script view", name))
                            element = await show();
                        if (element == null)
                            continue;
                        string png = Path.Combine(folder, $"{stem}-{FileSafe(name)}.png");
                        using (PerfLog.Stage("script picture", name))
                            SavePng(element, png);
                        lock (report) report.Pictures.Add(png);
                    }
                    catch (Exception ex)
                    {
                        lock (report)
                        {
                            report.PictureErrors.Add($"{name}: {ex.Message}");
                            report.ExitCode = Math.Max(report.ExitCode, 1);
                        }
                    }
                }

                lock (report) report.Doing = "closing";
                host.Close();
                if (Application.Current != null)
                    await Application.Current.Dispatcher.InvokeAsync(static () => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                lock (report) report.Doing = null;
            }
            catch (Exception ex)
            {
                // Outside any action: the dump is still written, with what the run was doing and why it ended there.
                lock (report)
                {
                    report.Error = $"The run broke off: {ex}";
                    report.ExitCode = ExitBrokeOff;
                }
                try { host.Close(); }
                catch { /* the window that broke the run */ }
            }
            finally
            {
                AppMessageBox.Recorded -= OnMessage;
                AppMessageBox.Unattended = wasUnattended;
            }

            done.Set();
            if (Interlocked.Exchange(ref finished, 1) == 1)
                return ExitTimeLimit;   // the watchdog has already written the dump
            lock (report)
            {
                report.WindowsLeftOpen = OpenWindowCount();
                report.Finished = Now();
                WriteReport(report, fullDump);
                return report.ExitCode;
            }
        }

        // Environment.Exit can wait on a stuck UI thread while the process shuts down; if it has not ended the process
        // within five seconds, the process is killed.
        private static void EndThisProcess(int code)
        {
            var exit = new Thread(() => Environment.Exit(code)) { IsBackground = true };
            exit.Start();
            if (!exit.Join(TimeSpan.FromSeconds(5)))
                Process.GetCurrentProcess().Kill();
        }

        // The enum has two names for each icon (Warning and Exclamation, for one); the dump uses the plain one.
        private static string IconName(MessageBoxImage icon) => icon switch
        {
            MessageBoxImage.Error => "Error",
            MessageBoxImage.Warning => "Warning",
            MessageBoxImage.Information => "Information",
            MessageBoxImage.Question => "Question",
            _ => string.Empty,
        };

        // Application.Windows belongs to the UI thread.
        private static int OpenWindowCount()
        {
            Application? app = Application.Current;
            if (app == null)
                return 0;
            return app.Dispatcher.CheckAccess() ? app.Windows.Count : app.Dispatcher.Invoke(() => app.Windows.Count);
        }

        private static string Now() => DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);

        private static string FileSafe(string name) =>
            new string(name.Select(c => char.IsLetterOrDigit(c) ? char.ToLowerInvariant(c) : '-').ToArray()).Trim('-');

        private static void WriteReport(ScriptReport report, string path)
        {
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            File.WriteAllText(path, JsonSerializer.Serialize(report, WriteOptions), new UTF8Encoding(false));
        }

        // From the watchdog's thread, while the UI thread may be stuck: whatever can be written is better than nothing.
        private static void TryWriteReport(ScriptReport report, string path)
        {
            try
            {
                WriteReport(report, path);
            }
            catch (Exception ex)
            {
                try { File.WriteAllText(path, JsonSerializer.Serialize(new { exitCode = report.ExitCode, error = report.Error, writeError = ex.Message }, WriteOptions)); }
                catch { /* nothing left to try */ }
            }
        }

        /// <summary>
        /// Draws <paramref name="element"/> as it is laid out, on white, at 96 dpi. The element is drawn directly, not
        /// through a VisualBrush: a brush stays attached to the element and redraws it at every later layout pass, which
        /// with a large grid on screen made each pass take many seconds. The element must sit at the origin of its parent
        /// (a window's content does).
        /// </summary>
        public static void SavePng(FrameworkElement element, string path)
        {
            element.UpdateLayout();
            int width = (int)Math.Ceiling(element.ActualWidth), height = (int)Math.Ceiling(element.ActualHeight);
            if (width <= 0 || height <= 0)
                throw new ScriptException("the view has no size on screen");

            var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
            var background = new DrawingVisual();
            using (DrawingContext dc = background.RenderOpen())
                dc.DrawRectangle(Brushes.White, null, new Rect(0, 0, width, height));
            bitmap.Render(background);
            bitmap.Render(element);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var stream = File.Create(path);
            encoder.Save(stream);
        }
    }
}
