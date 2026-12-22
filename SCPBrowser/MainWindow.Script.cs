using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using SCPBrowser.Services;

namespace SCPBrowser
{
    /// <summary>
    /// The window's side of a scripted run (<c>SCPBrowser.exe --script actions.json --dump state.json</c>). Each action
    /// goes through the code that the menu item, button, spinner or slider it stands for runs, and then the run waits until
    /// the window is idle again. <see cref="ScriptRunner"/> reads the script, writes the dump and the pictures.
    /// </summary>
    public partial class MainWindow : IScriptHost
    {
        /// <summary>True while a script drives the window: opened projects are then left out of the recent-projects list.</summary>
        internal bool IsScripted { get; set; }

        /// <summary>
        /// A main window that never appears on the desktop, for unattended runs: it gets a window handle and lays itself
        /// out at the given size, so its views draw and can be saved as pictures, but it is never shown or activated and
        /// has no taskbar entry.
        /// </summary>
        public static MainWindow CreateHidden(double width = 1400, double height = 900)
        {
            var window = new MainWindow
            {
                WindowStartupLocation = WindowStartupLocation.Manual,
                Left = -20000,
                Top = -20000,
                Width = width,
                Height = height,
                ShowActivated = false,
                ShowInTaskbar = false,
            };
            new System.Windows.Interop.WindowInteropHelper(window).EnsureHandle();
            window.Visibility = Visibility.Hidden;   // laid out, never drawn on the desktop
            if (window.Content is FrameworkElement root)
            {
                root.Measure(new Size(width, height));
                root.Arrange(new Rect(0, 0, width, height));
                root.UpdateLayout();
            }
            return window;
        }

        Task IScriptHost.RunActionAsync(ScriptAction action) => RunScriptActionAsync(action);
        IReadOnlyList<Models.ViewState> IScriptHost.DescribeViews() => DescribeViews();
        IEnumerable<(string Name, Func<Task<FrameworkElement?>> Show)> IScriptHost.Pictures() => ScriptPictures();
        void IScriptHost.Close() => Close();
        void IScriptHost.BeginScript() => IsScripted = true;

        string IScriptHost.DescribeWork()
        {
            var work = WorkingOn();
            if (!PeptideTicTab.WhenChartIdleAsync().IsCompleted)
                work.Add("Explorer drawing");
            string tab = (MainTabControl.SelectedItem as TabItem)?.Header?.ToString() ?? "none";
            return (work.Count == 0 ? "nothing the window tracks" : string.Join(", ", work)) + $" (tab: {tab})";
        }

        /// <summary>Runs one action and waits until the window is idle. Throws <see cref="ScriptException"/> for a bad action.</summary>
        internal async Task RunScriptActionAsync(ScriptAction action)
        {
            string verb = (action.Do ?? string.Empty).Trim().ToLowerInvariant();
            switch (verb)
            {
                case "open":
                case "switchproject":
                    // File > Open Project.
                    await OpenProjectAsync(Path.GetFullPath(Need(action.Project, "project")));
                    if (!_hasOpenProject)
                        throw new ScriptException($"The project did not open: {action.Project}");
                    break;

                case "setproteincutoff":
                    // The Min. Proteins spinner on the Protein Groups tab (debounced like a drag).
                    NeedProject();
                    MainControlTab.ProteinCutoff = (int)Math.Round(Need(action.Value, "value"));
                    break;

                case "setupperproteincutoff":
                    // The Max. Proteins spinner; 99999 means no upper limit.
                    NeedProject();
                    MainControlTab.MaxProteinCutoff = (int)Math.Round(Need(action.Value, "value"));
                    break;

                case "setcontaminantcutoff":
                    // The Explorer's contaminant-ratio slider, in percent as it shows (100 = Off).
                    NeedProject();
                    PeptideTicTab.ContaminantCutoffSlider.Value = Math.Clamp(Need(action.Value, "value"), 0, 100);
                    break;

                case "tickplate":
                case "untickplate":
                    // A plate button of the plate bar.
                    NeedProject();
                    if (!PlateFilterControl.SetPlateSelected(Need(action.Plate, "plate"), verb == "tickplate"))
                        throw new ScriptException($"No plate is named '{action.Plate}'.");
                    break;

                case "excluderun":
                case "restorerun":
                    NeedProject();
                    await SetRunExcludedAsync(Need(action.Run, "run"), verb == "excluderun", action.From);
                    break;

                case "reclassify":
                    // What closing the Project Browser after editing markers or priors sends.
                    NeedProject();
                    await ReclassifyFromBrowserAsync(new ReclassifyRequestedEventArgs
                    {
                        ApplyKeyMarkers = true,
                        PriorWeights = ProjectBrowserDialog.GetPriorWeights(),
                        ClassificationMethod = await ProjectClassificationMethodAsync(),
                    });
                    break;

                case "showtab":
                    NeedProject();
                    string header = Need(action.Tab, "tab");
                    var tab = MainTabControl.Items.OfType<TabItem>()
                        .FirstOrDefault(t => string.Equals(t.Header?.ToString(), header, StringComparison.OrdinalIgnoreCase))
                        ?? throw new ScriptException($"No tab is named '{header}'.");
                    if (!tab.IsEnabled)
                        throw new ScriptException($"The tab '{header}' is off: {tab.ToolTip}");
                    tab.IsSelected = true;
                    break;

                case "setview":
                    // The Explorer's view list: PeptideTic, PCA or UMAP.
                    NeedProject();
                    SelectByTag(PeptideTicTab.ViewModeComboBox, Need(action.Mode, "mode"));
                    break;

                case "setcolour":
                case "setcolor":
                    // The Explorer's Color by list: TargetRatio, BioCondition, Plate, CellType or KMeans.
                    NeedProject();
                    SelectByTag(PeptideTicTab.ColorModeComboBox, Need(action.Mode, "mode"));
                    break;

                case "openprojectbrowser":
                    // Utils > Project Browser.
                    NeedProject();
                    BringPanelToFront(ProjectBrowserDialog);
                    await ProjectBrowserDialog.ShowWithDatabaseAsync(_projectReferenceDatabasePath);
                    break;

                case "openexportpanel":
                    // Utils > Export to PatternLab (PLP).
                    NeedProject();
                    BringPanelToFront(ExportPLPControl);
                    if (!await ExportPLPControl.OpenAsync())
                        throw new ScriptException("The export panel has no data.");
                    break;

                case "wait":
                    await Task.Delay(TimeSpan.FromSeconds(Math.Max(0, action.Value ?? 1)));
                    break;

                default:
                    throw new ScriptException($"Unknown action '{action.Do}'.");
            }

            await WaitUntilIdleAsync();
        }

        /// <summary>
        /// Excludes or restores a run as the histogram's right-click does ("histogram", the default) or as unticking it in
        /// the Explorer's Selected Points grid does ("explorer"). Both change the one set of excluded runs.
        /// </summary>
        private Task SetRunExcludedAsync(string run, bool exclude, string? from)
        {
            switch ((from ?? "histogram").Trim().ToLowerInvariant())
            {
                case "histogram":
                    if (exclude)
                        MainControlTab_RunExcludeRequested(MainControlTab, run);
                    else
                        MainControlTab_RunRestoreRequested(MainControlTab, run);
                    break;

                case "explorer":
                    // The include box of the run's row in the Explorer's Selected Points grid, which lists the selected
                    // points only; its event goes through the Explorer as a click does.
                    if (!PeptideTicTab.SelectedPointsGridPanel.SetRunIncluded(run, !exclude))
                        throw new ScriptException($"'{run}' is not listed in the Explorer's Selected Points grid.");
                    break;

                default:
                    throw new ScriptException($"Unknown exclusion source '{from}' (histogram or explorer).");
            }
            return Task.CompletedTask;
        }

        /// <summary>
        /// Waits until nothing the window started is running: no load, filter pass or reclassification under the wait
        /// screen, no debounced spinner pending, no BioTessera refresh, and the Explorer has drawn, for half a second in a
        /// row. Debounced controls fire within 400 ms, so the wait starts after 700 ms. A PCA of thousands of cells can
        /// take many minutes, hence the hour; past it the exception names what was still running.
        /// </summary>
        internal async Task WaitUntilIdleAsync(TimeSpan? limit = null)
        {
            var max = limit ?? TimeSpan.FromMinutes(60);
            var total = Stopwatch.StartNew();
            await Task.Delay(700);
            var quiet = Stopwatch.StartNew();
            while (total.Elapsed < max)
            {
                await Dispatcher.InvokeAsync(static () => { }, DispatcherPriority.ApplicationIdle);
                if (WorkingOn().Count > 0)
                {
                    quiet.Restart();
                }
                else if (quiet.ElapsedMilliseconds >= 500)
                {
                    Task chart = PeptideTicTab.WhenChartIdleAsync();
                    TimeSpan left = max - total.Elapsed;
                    if (left > TimeSpan.Zero && await Task.WhenAny(chart, Task.Delay(left)) == chart && WorkingOn().Count == 0)
                        return;
                    quiet.Restart();
                }
                await Task.Delay(50);
            }
            var still = WorkingOn();
            if (!PeptideTicTab.WhenChartIdleAsync().IsCompleted)
                still.Add("Explorer drawing");
            throw new TimeoutException(
                $"The window was still working after {max.TotalMinutes:0} minutes: {string.Join(", ", still)}.");
        }

        private List<string> WorkingOn()
        {
            var busy = new List<string>();
            if (IsBusy) busy.Add("project load");
            if (IsLoadingProjectData) busy.Add("data load");
            if (_bioTesseraRefreshing) busy.Add("BioTessera refresh");
            if (_proteinCutoffDebounceTimer.IsEnabled || _maxProteinCutoffDebounceTimer.IsEnabled) busy.Add("protein cutoff");
            if (LoadingOverlay.Visibility == Visibility.Visible) busy.Add("wait screen");
            if (Volatile.Read(ref _exclusionChangesRunning) > 0) busy.Add("exclusion change");
            if (ExportPLPControl.IsRebuilding) busy.Add("export panel update");
            if (ProjectBrowserDialog.IsReloading) busy.Add("Project Browser reload");
            return busy;
        }

        /// <summary>
        /// The pictures a script run saves, in order: each tab of the main window, then the Project Browser and the export
        /// panel. Each entry brings its view on screen and returns what to draw, the whole window content as the user
        /// would see it (null when the view has nothing to show, as BioTessera without a GO database).
        /// </summary>
        internal IEnumerable<(string Name, Func<Task<FrameworkElement?>> Show)> ScriptPictures()
        {
            foreach (TabItem tab in MainTabControl.Items.OfType<TabItem>().ToList())
            {
                yield return (tab.Header?.ToString() ?? "Tab", async () =>
                {
                    if (!tab.IsEnabled)
                        return null;
                    ProjectBrowserDialog.Visibility = Visibility.Collapsed;
                    ExportPLPControl.Visibility = Visibility.Collapsed;
                    tab.IsSelected = true;
                    PerfLog.Write("script tab selected", 0, tab.Header?.ToString());
                    await WaitUntilIdleAsync();
                    return Content as FrameworkElement;
                });
            }

            yield return ("Project Browser", async () =>
            {
                if (!_hasOpenProject)
                    return null;
                ExportPLPControl.Visibility = Visibility.Collapsed;
                await ProjectBrowserDialog.ShowWithDatabaseAsync(_projectReferenceDatabasePath);
                await WaitUntilIdleAsync();
                return Content as FrameworkElement;
            });

            yield return ("Export", async () =>
            {
                ProjectBrowserDialog.Visibility = Visibility.Collapsed;
                if (!_hasOpenProject || !await ExportPLPControl.OpenAsync())
                    return null;
                await WaitUntilIdleAsync();
                return Content as FrameworkElement;
            });
        }

        private void NeedProject()
        {
            if (!_hasOpenProject)
                throw new ScriptException("No project is open; start the script with an open action.");
        }

        private static string Need(string? value, string name) =>
            string.IsNullOrWhiteSpace(value) ? throw new ScriptException($"The action needs \"{name}\".") : value;

        private static double Need(double? value, string name) =>
            value ?? throw new ScriptException($"The action needs \"{name}\".");

        private static void SelectByTag(ComboBox combo, string tag)
        {
            var item = combo.Items.OfType<ComboBoxItem>()
                .FirstOrDefault(i => string.Equals(i.Tag?.ToString(), tag, StringComparison.OrdinalIgnoreCase))
                ?? throw new ScriptException($"'{tag}' is not in the list.");
            if (!item.IsEnabled)
                throw new ScriptException($"'{tag}' is greyed out in the list.");
            combo.SelectedItem = item;
        }
    }
}
