using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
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

    /// <summary>A script file: <c>{ "actions": [ { "do": "open", "project": "..." }, ... ] }</c>.</summary>
    public sealed class ScriptFile
    {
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

    /// <summary>A message box that appeared during the run, its text and the button that answered it.</summary>
    public sealed class ScriptMessageBox
    {
        /// <summary>The step running when it appeared; -1 after the last step (pictures, closing).</summary>
        public int Step { get; set; }
        public string Title { get; set; } = string.Empty;
        public string Text { get; set; } = string.Empty;
        public string Answer { get; set; } = string.Empty;
    }

    /// <summary>
    /// Runs a script file against the main window, unattended: <c>SCPBrowser.exe --script actions.json --dump state.json</c>.
    /// The window is placed off screen. Every action runs and is waited for in turn; a message box that appears is
    /// answered with its default button (what Enter does) and recorded. After the last action every view is described
    /// once more, one PNG is saved per tab (beside the dump, named after it), the window is closed and the dump is
    /// written. Exit code: 0 when every action ran, 1 when one failed (the rest are skipped) or a picture could not be
    /// saved, 2 when the script could not be read.
    /// </summary>
    public static class ScriptRunner
    {
        public const string ScriptOption = "--script";
        public const string DumpOption = "--dump";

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

        /// <summary>Runs the script against <paramref name="window"/> (on its thread), then closes it. Returns the exit code.</summary>
        public static async Task<int> RunAsync(MainWindow window, string scriptPath, string dumpPath)
        {
            string fullDump = Path.GetFullPath(dumpPath);
            var report = new ScriptReport { Script = Path.GetFullPath(scriptPath), Started = Now() };

            ScriptFile script;
            try
            {
                script = ReadScript(scriptPath);
            }
            catch (Exception ex)
            {
                report.Error = $"The script could not be read: {ex.Message}";
                report.ExitCode = 2;
                window.Close();
                report.WindowsLeftOpen = Application.Current?.Windows.Count ?? 0;
                report.Finished = Now();
                WriteReport(report, fullDump);
                return report.ExitCode;
            }

            window.IsScripted = true;
            using var answerer = new MessageBoxAnswerer(report.MessageBoxes);
            for (int i = 0; i < script.Actions.Count; i++)
            {
                ScriptAction action = script.Actions[i];
                answerer.Step = i;
                var step = new ScriptStep { Index = i, Action = action };
                var watch = Stopwatch.StartNew();
                try
                {
                    if (string.Equals(action.Do?.Trim(), "dump", StringComparison.OrdinalIgnoreCase))
                        report.Dumps.Add(new ScriptDump { Label = action.Label ?? $"after step {i - 1}", AfterStep = i - 1, Views = window.DescribeViews().ToList() });
                    else
                        await window.RunScriptActionAsync(action);
                    step.Ok = true;
                }
                catch (Exception ex)
                {
                    step.Error = ex is ScriptException ? ex.Message : ex.ToString();
                    report.ExitCode = 1;
                }
                step.Milliseconds = watch.ElapsedMilliseconds;
                report.Steps.Add(step);
                if (!step.Ok)
                    break;
            }

            answerer.Step = -1;
            report.Final = window.DescribeViews().ToList();

            string folder = Path.GetDirectoryName(fullDump) ?? ".";
            Directory.CreateDirectory(folder);
            string stem = Path.GetFileNameWithoutExtension(fullDump);
            foreach (var (name, show) in window.ScriptPictures())
            {
                try
                {
                    FrameworkElement? element = await show();
                    if (element == null)
                        continue;
                    string png = Path.Combine(folder, $"{stem}-{FileSafe(name)}.png");
                    SavePng(element, png);
                    report.Pictures.Add(png);
                }
                catch (Exception ex)
                {
                    report.PictureErrors.Add($"{name}: {ex.Message}");
                    report.ExitCode = Math.Max(report.ExitCode, 1);
                }
            }

            window.Close();
            await window.Dispatcher.InvokeAsync(static () => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            report.WindowsLeftOpen = Application.Current?.Windows.Count ?? 0;
            report.Finished = Now();
            WriteReport(report, fullDump);
            return report.ExitCode;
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

        /// <summary>Draws <paramref name="element"/> as it is laid out, on white, at 96 dpi.</summary>
        public static void SavePng(FrameworkElement element, string path)
        {
            element.UpdateLayout();
            int width = (int)Math.Ceiling(element.ActualWidth), height = (int)Math.Ceiling(element.ActualHeight);
            if (width <= 0 || height <= 0)
                throw new ScriptException("the view has no size on screen");

            var visual = new DrawingVisual();
            using (DrawingContext dc = visual.RenderOpen())
            {
                var area = new Rect(0, 0, width, height);
                dc.DrawRectangle(Brushes.White, null, area);
                dc.DrawRectangle(new VisualBrush(element)
                {
                    Stretch = Stretch.None,
                    AlignmentX = AlignmentX.Left,
                    AlignmentY = AlignmentY.Top,
                    ViewboxUnits = BrushMappingMode.Absolute,
                    Viewbox = area,
                }, null, area);
            }
            var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(visual);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var stream = File.Create(path);
            encoder.Save(stream);
        }

        /// <summary>
        /// Watches the UI thread for dialog windows while a script runs. A message box is recorded and answered with its
        /// default button, as pressing Enter would; any other dialog (a file picker, say) is recorded and cancelled.
        /// </summary>
        private sealed class MessageBoxAnswerer : IDisposable
        {
            private const uint WmCommand = 0x0111, WmClose = 0x0010, DmGetDefId = 0x0400;
            private const int DcHasDefId = 0x534B, IdOk = 1, MessageTextId = 0xFFFF;

            private readonly uint _uiThread = GetCurrentThreadId();
            private readonly List<ScriptMessageBox> _log;
            private readonly HashSet<IntPtr> _answered = new();
            private readonly Timer _timer;
            private int _scanning;

            public volatile int Step;

            public MessageBoxAnswerer(List<ScriptMessageBox> log)
            {
                _log = log;
                _timer = new Timer(_ => Scan(), null, 200, 200);
            }

            public void Dispose() => _timer.Dispose();

            private void Scan()
            {
                if (Interlocked.Exchange(ref _scanning, 1) == 1)
                    return;
                try
                {
                    var present = new HashSet<IntPtr>();
                    EnumThreadWindows(_uiThread, (hwnd, _) =>
                    {
                        if (IsWindowVisible(hwnd) && ClassName(hwnd) == "#32770")
                        {
                            present.Add(hwnd);
                            if (_answered.Add(hwnd))
                                Answer(hwnd);
                        }
                        return true;
                    }, IntPtr.Zero);
                    _answered.IntersectWith(present);
                }
                finally
                {
                    Volatile.Write(ref _scanning, 0);
                }
            }

            private void Answer(IntPtr hwnd)
            {
                var entry = new ScriptMessageBox { Step = Step, Title = WindowText(hwnd) };
                IntPtr textControl = GetDlgItem(hwnd, MessageTextId);
                if (textControl == IntPtr.Zero)
                {
                    entry.Text = "(a dialog that is not a message box)";
                    entry.Answer = "closed";
                    lock (_log) _log.Add(entry);
                    PostMessage(hwnd, WmClose, IntPtr.Zero, IntPtr.Zero);
                    return;
                }

                entry.Text = WindowText(textControl);
                int id = IdOk;
                if (SendMessageTimeout(hwnd, DmGetDefId, IntPtr.Zero, IntPtr.Zero, 0x0002, 1000, out IntPtr result) != IntPtr.Zero)
                {
                    long value = result.ToInt64();
                    if (((value >> 16) & 0xFFFF) == DcHasDefId)
                        id = (int)(value & 0xFFFF);
                }
                entry.Answer = id switch { 1 => "OK", 2 => "Cancel", 3 => "Abort", 4 => "Retry", 5 => "Ignore", 6 => "Yes", 7 => "No", _ => id.ToString() };
                lock (_log) _log.Add(entry);
                PostMessage(hwnd, WmCommand, (IntPtr)id, IntPtr.Zero);
            }

            private static string ClassName(IntPtr hwnd)
            {
                var sb = new StringBuilder(64);
                return GetClassName(hwnd, sb, sb.Capacity) > 0 ? sb.ToString() : string.Empty;
            }

            private static string WindowText(IntPtr hwnd)
            {
                int length = GetWindowTextLength(hwnd);
                var sb = new StringBuilder(Math.Max(length + 1, 1));
                GetWindowText(hwnd, sb, sb.Capacity);
                return sb.ToString();
            }

            private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);

            [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
            [DllImport("user32.dll")] private static extern bool EnumThreadWindows(uint threadId, EnumWindowsProc callback, IntPtr lParam);
            [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hwnd);
            [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr hwnd, StringBuilder name, int max);
            [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr hwnd, StringBuilder text, int max);
            [DllImport("user32.dll")] private static extern int GetWindowTextLength(IntPtr hwnd);
            [DllImport("user32.dll")] private static extern IntPtr GetDlgItem(IntPtr dialog, int id);
            [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
            [DllImport("user32.dll")]
            private static extern IntPtr SendMessageTimeout(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam, uint flags, uint timeoutMs, out IntPtr result);
        }
    }
}
