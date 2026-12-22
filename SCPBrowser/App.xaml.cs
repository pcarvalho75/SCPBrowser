using System;
using System.Configuration;
using System.Data;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Markup;
using System.Windows.Threading;

namespace SCPBrowser
{
    /// <summary>
    /// Interaction logic for App.xaml
    /// </summary>
    public partial class App : Application
    {
        /// <summary>Name of the error log written next to the open project (or under LocalAppData if none).</summary>
        private const string ErrorLogFileName = "scpbrowser-errors.log";

        /// <summary>
        /// Path of the currently open project.db. Published statically so a crash report can name the project it
        /// happened in and drop its log beside the data it describes. Null when no project is open.
        /// </summary>
        public static string? CurrentProjectPath { get; set; }

        /// <summary>
        /// Set once the application has started to exit. From then on there is no window or session left to lose, so an
        /// exception escaping a background thread is logged without the fatal dialog, which would report a crash in an
        /// app the user has already closed. The case that prompted this: Visual Studio replaced the .NET runtime under a
        /// running session, and WPF's own exit-time cleanup could not find vcruntime140_cor3.dll in the removed folder.
        /// </summary>
        private static volatile bool _isShuttingDown;

        /// <summary>
        /// Makes the bindings of XAML write numbers in the format of Windows, as the code does. Left alone, WPF writes them
        /// as in the United States, so under a Windows that writes 1.234 for a thousand one row held both ways. Done once
        /// per process, before the first element is made.
        /// </summary>
        static App()
        {
            XmlLanguage language = LanguageOf(CultureInfo.CurrentCulture);
            FrameworkElement.LanguageProperty.OverrideMetadata(typeof(FrameworkElement), new FrameworkPropertyMetadata(language));
            FrameworkContentElement.LanguageProperty.OverrideMetadata(typeof(TextElement), new FrameworkPropertyMetadata(language));
        }

        /// <summary>The language that gives an element the number format of <paramref name="culture"/>; WPF's own default when it has none for it.</summary>
        internal static XmlLanguage LanguageOf(CultureInfo culture)
        {
            var standard = XmlLanguage.GetLanguage("en-US");
            if (culture.Name.Length == 0)
                return standard;
            try
            {
                var language = XmlLanguage.GetLanguage(culture.IetfLanguageTag);
                language.GetSpecificCulture();   // what a binding asks it for
                return language;
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
            {
                return standard;
            }
        }

        public App()
        {
            // Initialize SQLite
            SQLitePCL.Batteries.Init();

            // Several handlers on the import/reconcile path are bare async void. Without these, an exception
            // escaping one of them tears the process down with the Windows crash dialog, so a bench scientist
            // is left with nothing to report and no way to recover.
            DispatcherUnhandledException += OnDispatcherUnhandledException;
            AppDomain.CurrentDomain.UnhandledException += OnAppDomainUnhandledException;
        }

        protected override void OnStartup(StartupEventArgs e)
        {
            var (script, dump) = Services.ScriptRunner.RequestedPaths(e.Args);

            // A scripted run shows nothing on the desktop: messages are recorded in its dump instead (see AppMessageBox).
            // Nor does it touch the user's settings: they start from their defaults and stay in memory, before the
            // window's first read (see SettingsKeptInMemory).
            if (script != null)
            {
                Services.AppMessageBox.Unattended = true;
                Services.SettingsKeptInMemory.Install(Settings.Default);
            }

            // --perf [path]: one timing line per stage of the work (see PerfLog). A log that cannot be opened is
            // reported and the app runs without it.
            // A scripted run says it in its dump, once the runner records messages.
            if (!Services.PerfLog.ConfigureFromArgs(e.Args, out string? perfError) && script == null)
                MessageBox.Show(perfError, Services.ScriptRunner.TimingLogCaption, MessageBoxButton.OK, MessageBoxImage.Warning);

            base.OnStartup(e);

            // The main window opens only when SCPBrowser.exe itself is the program. A host that creates this App for
            // its resources alone (a test run) gets no window.
            if (System.Reflection.Assembly.GetEntryAssembly() != typeof(App).Assembly)
                return;

            // Work nobody waited for that failed leaves a record; it changes nothing else.
            System.Threading.Tasks.TaskScheduler.UnobservedTaskException += (_, failed) =>
            {
                TryWriteErrorLog(failed.Exception, "a background task nobody waited for");
                failed.SetObserved();
            };

            if (script != null)
                StartScript(script, dump!, perfError);
            else
                OpenMainWindow();
        }

        // How the main window is made; a check of a start that fails gives another way.
        private Func<Window> _createMainWindow = () => new MainWindow();

        /// <summary>
        /// Opens the main window with settings it can read (see StartupSettings). When the window cannot be opened, the user
        /// is told why and the program ends: the general handler below keeps it running, which without a window is a process
        /// nobody sees.
        /// </summary>
        private void OpenMainWindow()
        {
            if (Services.StartupSettings.Prepare(Settings.Default) is string note)
                MessageBox.Show(note, "SCP Browser - Settings", MessageBoxButton.OK, MessageBoxImage.Warning);
            try
            {
                _createMainWindow().Show();
            }
            catch (Exception ex)
            {
                string logPath = WriteErrorLog(ex, "the main window could not be opened");
                MessageBox.Show(
                    BuildErrorMessage(ex, logPath, fatal: true),
                    "SCP Browser - Fatal Error",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
                Shutdown(1);
            }
        }

        /// <summary>
        /// --script actions.json [--dump state.json]: the main window is created hidden (it never appears on the desktop,
        /// see MainWindow.CreateHidden), the script runs once the dispatcher is idle, and the application exits with the
        /// runner's code. The runner's own time limit ends the process if the script hangs (see ScriptRunner).
        /// </summary>
        private void StartScript(string script, string dump, string? startWarning)
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            MainWindow window;
            try
            {
                window = SCPBrowser.MainWindow.CreateHidden();
            }
            catch (Exception ex)
            {
                // Nobody sees this run: without its dump and an exit it would stay behind unseen for good.
                TryWriteErrorLog(ex, "script run");
                Environment.ExitCode = Services.ScriptRunner.ReportNoStart(script, dump, ex);
                Shutdown(Environment.ExitCode);
                return;
            }

            Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(async () =>
            {
                int code;
                try
                {
                    code = await Services.ScriptRunner.RunAsync(window, script, dump, startWarning: startWarning);
                }
                catch (Exception ex)
                {
                    TryWriteErrorLog(ex, "script run");
                    code = Services.ScriptRunner.ExitBrokeOff;
                }
                Environment.ExitCode = code;
                Shutdown(code);
            }));
        }

        protected override void OnExit(ExitEventArgs e)
        {
            _isShuttingDown = true;
            Services.PerfLog.Stop();
            base.OnExit(e);
        }

        /// <summary>True once the app is exiting, whether through Application.Exit or a dispatcher shutdown.</summary>
        private static bool IsShuttingDown()
        {
            if (_isShuttingDown) return true;
            try
            {
                return Current?.Dispatcher.HasShutdownStarted == true;
            }
            catch
            {
                return true; // the application object is already being torn down
            }
        }

        private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
        {
            // The message box runs the window's own loop, so an error of a drawing or a timer comes back while it is up. It
            // is then logged (the first few times), not shown: each new box would only bring the next.
            if (!ShowErrorOnce(() =>
                {
                    string logPath = TryWriteErrorLog(e.Exception, "UI thread");
                    MessageBox.Show(
                        BuildErrorMessage(e.Exception, logPath, fatal: false),
                        "SCP Browser - Unexpected Error",
                        MessageBoxButton.OK,
                        MessageBoxImage.Error);
                })
                && _errorsWhileOneIsShown++ < MaxLoggedWhileOneIsShown)
                TryWriteErrorLog(e.Exception, "UI thread, while an error was on screen");

            // Keep the window alive: losing the whole session (open project, loaded data, review state) is worse
            // than living with one failed action, and the message above tells the user what to re-check.
            e.Handled = true;
        }

        private const int MaxLoggedWhileOneIsShown = 5;
        private static bool _errorIsShown;            // the UI thread's
        private static int _errorsWhileOneIsShown;    // the UI thread's

        /// <summary>
        /// Runs <paramref name="show"/>, which shows an error to its end, unless one is on screen already; false when it was
        /// not run. On the UI thread only.
        /// </summary>
        internal static bool ShowErrorOnce(Action show)
        {
            if (_errorIsShown)
                return false;
            _errorIsShown = true;
            _errorsWhileOneIsShown = 0;
            try
            {
                show();
                return true;
            }
            finally
            {
                _errorIsShown = false;
            }
        }

        private void OnAppDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
        {
            // A background-thread escape cannot be swallowed - the runtime is going to terminate either way, so
            // the only job here is to leave a record behind and say where it is.
            if (e.ExceptionObject is not Exception ex) return;

            if (IsShuttingDown())
            {
                TryWriteErrorLog(ex, "background thread during shutdown (no dialog shown)");
                return;
            }

            string logPath = TryWriteErrorLog(ex, "background thread");

            try
            {
                MessageBox.Show(
                    BuildErrorMessage(ex, logPath, fatal: true),
                    "SCP Browser - Fatal Error",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
            catch
            {
                // The UI may already be torn down; the log file is the deliverable in that case.
            }
        }

        private static string BuildErrorMessage(Exception ex, string logPath, bool fatal)
        {
            var sb = new StringBuilder();
            sb.AppendLine("Something went wrong inside SCP Browser.");
            sb.AppendLine();
            sb.AppendLine($"{ex.GetType().Name}: {ex.Message}");
            if (ex.GetBaseException() is var cause && !ReferenceEquals(cause, ex))
                sb.AppendLine($"{cause.GetType().Name}: {cause.Message}");
            sb.AppendLine();
            sb.AppendLine(string.IsNullOrWhiteSpace(CurrentProjectPath)
                ? "Project: none open"
                : $"Project: {CurrentProjectPath}");
            sb.AppendLine();
            sb.AppendLine(string.IsNullOrEmpty(logPath)
                ? "The full details could NOT be written to a log file."
                : $"Full details were appended to:{Environment.NewLine}{logPath}");
            sb.AppendLine();
            sb.Append(fatal
                ? "The application has to close. Send the log file above with your bug report."
                : "The action was interrupted part-way. Re-check whatever was running before you continue, and send the log file above with your bug report.");
            return sb.ToString();
        }

        private static string TryWriteErrorLog(Exception ex, string source) => WriteErrorLog(ex, $"unhandled exception on {source}");

        /// <summary>
        /// Appends <paramref name="ex"/> to the error log under the line <paramref name="what"/>. Returns the log's path, or an
        /// empty text when it could not be written; never throws.
        /// </summary>
        internal static string WriteErrorLog(Exception ex, string what)
        {
            try
            {
                string logPath = ResolveErrorLogPath();

                var sb = new StringBuilder();
                sb.AppendLine("================================================================");
                sb.AppendLine($"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {what}");
                sb.AppendLine($"Project: {(string.IsNullOrWhiteSpace(CurrentProjectPath) ? "(none open)" : CurrentProjectPath)}");
                sb.AppendLine(ex.ToString());
                sb.AppendLine();

                File.AppendAllText(logPath, sb.ToString());
                return logPath;
            }
            catch
            {
                // Logging must never itself take the app down, and an unwritable log is not worth a second dialog.
                return string.Empty;
            }
        }

        private static string ResolveErrorLogPath()
        {
            // Next to the project when one is open, so the log travels with the data it describes.
            string? projectDir = string.IsNullOrWhiteSpace(CurrentProjectPath)
                ? null
                : Path.GetDirectoryName(CurrentProjectPath);

            if (!string.IsNullOrEmpty(projectDir) && Directory.Exists(projectDir))
                return Path.Combine(projectDir, ErrorLogFileName);

            string appDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SCPBrowser");
            Directory.CreateDirectory(appDir);
            return Path.Combine(appDir, ErrorLogFileName);
        }
    }
}
