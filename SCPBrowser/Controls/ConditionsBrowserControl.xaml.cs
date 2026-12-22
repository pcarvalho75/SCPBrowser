// ConditionsBrowserControl.xaml.cs
// Child control for browsing biological conditions, marking negative controls (blanks) and their background removal,
// and triggering condition-level cascade deletes.
// Location: SCPBrowser/Controls/ConditionsBrowserControl.xaml.cs

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using SCPBrowser.Models;
using SCPBrowser.Services;

namespace SCPBrowser
{
    /// <summary>
    /// Raised after a successful cascade delete so parent controls and the main
    /// window can refresh dependent data and views.
    /// </summary>
    public class ConditionDeletedEventArgs : EventArgs
    {
        public string Condition { get; init; } = string.Empty;
        public DeleteConditionResult DeleteResult { get; init; } = new();
        public string BackupPath { get; init; } = string.Empty;
    }

    public partial class ConditionsBrowserControl : UserControl
    {
        private string _databasePath = string.Empty;
        private ParquetDataService? _parquetService;
        private List<RawFileInfo> _allRawFiles = new();
        private List<PlateInfo> _plates = new();

        // The plot/blast-radius split while a condition is selected, kept when the user drags the splitter.
        private GridLength _plotShare = new(2, GridUnitType.Star);
        private GridLength _statsShare = new(1, GridUnitType.Star);

        // Negative controls: the settings saved in the project (what the last load applied) and the draft being
        // edited here. The plot, the preview and the Blank Proteins tab always show the draft.
        private NegativeControlSettings _savedSettings = new();
        private NegativeControlSettings _draft = new();
        private BackgroundRemovalPlan? _plan;
        private BackgroundRemovalResult? _preview;
        private List<BlankProteinView> _blankProteins = new();
        private bool _blankProteinsStale = true;
        private bool _syncingNegativeControls;
        private bool _syncingBlankList;
        private string _blankListShown = "";      // the blank runs the checklist was built for
        private bool _numbersValid = true;         // every number box parses; Apply waits for it
        private HashSet<string> _excludedRuns = new(StringComparer.Ordinal);   // excluded by hand in the Explorer

        /// <summary>Every run the Conditions tab counts (the project's registered runs), as last loaded.</summary>
        internal IReadOnlyList<RawFileInfo> ListedRuns => _allRawFiles;

        /// <summary>The runs excluded by hand that the tab leaves out of its plots, as last loaded.</summary>
        internal IReadOnlyCollection<string> ExcludedByHand => _excludedRuns;

        // The preview is rebuilt once typing in a number box pauses, not on every keystroke (about 0.1 s per rebuild at
        // 470 runs).
        private readonly DispatcherTimer _numberDebounce = new() { Interval = TimeSpan.FromMilliseconds(250) };

        // Proteins after removing each condition, for the tile and the chart: counted for every condition at once, on a
        // background thread, once per loaded-data object and raw-file list (both compared by reference).
        private Task<ConditionProteinOverlap>? _overlapTask;
        private ProteomicsData? _overlapData;
        private List<RawFileInfo>? _overlapRawFiles;
        // What the chart rows show: rebuilt only when these change, so a click that selects a condition does not
        // replace the bar under the mouse (the second click of a double-click must land on the same element).
        private ConditionProteinOverlap? _chartOverlap;
        private ProteomicsData? _chartData;
        private string _chartKey = "";
        private readonly Dictionary<string, (Border Row, TextBlock Name)> _chartRows = new(StringComparer.Ordinal);
        // The latest stats request; an older one finishing late must not paint over it (a reload can reselect the same name).
        private int _statsRequest;

        /// <summary>
        /// Lightweight DTO for the left-side conditions list.
        /// </summary>
        private class ConditionListItem
        {
            public string Name { get; set; } = string.Empty;
            public int RawFileCount { get; set; }
            public string RunsText => CountText.Of(RawFileCount, "run");
            public bool IsNegativeControl { get; set; }
        }

        /// <summary>One row of the Blank Proteins table, with the texts and blanks the grid shows.</summary>
        private sealed class BlankProteinView
        {
            public BlankProteinRow Row { get; init; } = new();
            public string Protein => Row.Protein;
            public string Genes => Row.Genes;
            public string Scope => Row.Scope;
            public string BlanksText => $"{Row.BlankDetections}/{Row.SelectedBlanks}";
            public double BlankFraction => Row.BlankFraction;
            public double? BlankLevel => double.IsNaN(Row.BlankLevel) ? null : Row.BlankLevel;
            public string CellsText => $"{Row.CellDetections}/{Row.CellRuns}";
            public double CellFraction => Row.CellRuns > 0 ? Row.CellDetections / (double)Row.CellRuns : 0;
            public double? MedianRatio => double.IsNaN(Row.MedianCellToBlank) ? null : Row.MedianCellToBlank;
            public int CellKept => Row.CellKept;
            public string Status => Row.Status;
        }

        /// <summary>
        /// Raised after a successful cascade delete. Parents should refresh dependent state.
        /// </summary>
        public event EventHandler<ConditionDeletedEventArgs>? ConditionDeleted;

        /// <summary>
        /// Raised after new negative-control settings were saved; the host rebuilds the analyses from the loaded data.
        /// </summary>
        public event EventHandler? NegativeControlsApplied;

        /// <summary>Raised with a sentence for the user when the tab shows less than it should, such as after a failed read.</summary>
        public event EventHandler<string>? ProblemFound;

        /// <summary>
        /// The data as loaded for analysis, for the box plot's per-run values (the database's per-run counts can predate
        /// the FDR filter). Set by the host.
        /// </summary>
        public Func<ProteomicsData?>? LoadedDataSource { get; set; }

        /// <summary>What the applied negative controls did on the last load (null when none apply). Set by the host.</summary>
        public Func<BackgroundRemovalResult?>? AppliedRemovalSource { get; set; }

        /// <summary>Plate colors by plate id for the plot's dots (PlateFilterControl's, the single source).</summary>
        public Func<IReadOnlyDictionary<int, Color>?>? PlateColorSource
        {
            get => IdentificationsPlot.PlateColorSource;
            set => IdentificationsPlot.PlateColorSource = value;
        }

        /// <summary>Condition colors by name for the plot's boxes (the Explorer legend's).</summary>
        public Func<IReadOnlyDictionary<string, Color>?>? ConditionColorSource
        {
            get => IdentificationsPlot.ConditionColorSource;
            set => IdentificationsPlot.ConditionColorSource = value;
        }

        public ConditionsBrowserControl()
        {
            InitializeComponent();
            _numberDebounce.Tick += (s, e) =>
            {
                _numberDebounce.Stop();
                RefreshNegativeControls();
            };
            ScrollingPaneLayout.Attach(RightPaneScroller, RightPane, RequiredRightPaneHeight);
            IdentificationsPlot.CategoryClicked += (s, condition) => SelectCondition(condition);
            IdentificationsPlot.BarClicked += (s, e) => ShowRunProteins(e.RunName, e.RemovedPart);
            IdentificationsPlot.RunClicked += (s, run) =>
            {
                string? condition = _allRawFiles.FirstOrDefault(rf => rf.RawFileName == run)?.BiologicalCondition;
                // A blank's dot puts it in or out of the background estimate.
                if (_plan != null && _plan.BlankRuns.Contains(run))
                {
                    if (_plan.ManuallyExcludedBlanks.Contains(run))
                    {
                        NcSuggestText.Text = "That blank is excluded in the Explorer, so it is never used for the estimate. Restore it there to use it.";
                        NcSuggestText.Visibility = Visibility.Visible;
                    }
                    else
                        SetBlankUsed(run, _draft.LeftOutRuns.Contains(run, StringComparer.Ordinal));
                    if (!string.IsNullOrEmpty(condition))
                        SelectCondition(condition);
                    DetailTabs.SelectedItem = NegativeControlsTab;
                    return;
                }
                if (!string.IsNullOrEmpty(condition))
                    SelectCondition(condition);
            };
        }

        /// <summary>The proteins of one run under the settings shown (the draft, applied or not).</summary>
        private void ShowRunProteins(string run, bool removedPart) => CreateRunProteinsWindow(run, removedPart)?.Show();

        /// <summary>
        /// The window listing one run's proteins under the settings shown, not shown yet. It stays current while the
        /// loaded data, the settings being edited, the saved settings and the applied removal are the ones it was made
        /// from; any change, or a closed project, makes it out of date. Null when no data is loaded.
        /// </summary>
        public RunProteinsWindow? CreateRunProteinsWindow(string run, bool removedPart)
        {
            var data = LoadedDataSource?.Invoke();
            if (data == null)
                return null;
            var plan = _plan ?? BackgroundRemovalService.BuildPlan(data, new NegativeControlSettings(), null, null);
            string note = _plan == null ? "No negative control is marked."
                : !_draft.RemovalEnabled ? "Preview: background removal is not switched on."
                : _draft.SameAs(_savedSettings) ? "As applied to the analyses." : "Preview of the settings being edited, not applied yet.";
            note = ProteinValues.WithIntensity(note, data);
            var draft = _draft.Clone();
            var saved = _savedSettings.Clone();
            var applied = AppliedRemovalSource?.Invoke();
            return new RunProteinsWindow(run, BackgroundRemovalService.DescribeRun(data, plan, run), removedPart, note,
                stillCurrent: () => ReferenceEquals(LoadedDataSource?.Invoke(), data) && _draft.SameAs(draft)
                                    && _savedSettings.SameAs(saved) && ReferenceEquals(AppliedRemovalSource?.Invoke(), applied))
            {
                Owner = Window.GetWindow(this),
                SearchEnginesSource = () => SearchEngines.DescribeForExportAsync(_databasePath),
            };
        }

        private void SelectCondition(string condition)
        {
            var item = (ConditionsListBox.ItemsSource as IEnumerable<ConditionListItem>)?.FirstOrDefault(c => c.Name == condition);
            if (item == null)
                return;
            ConditionsListBox.SelectedItem = item;
            ConditionsListBox.ScrollIntoView(item);
        }

        /// <summary>
        /// Loads the list of biological conditions for the given project database.
        /// </summary>
        public async Task LoadDataAsync(string databasePath)
        {
            // Reopening the browser on the same project keeps negative-control changes not yet applied; closing it asks
            // about them first (ProjectBrowser2), so only a reload reaches here with a draft.
            bool keepDraft = string.Equals(_databasePath, databasePath, StringComparison.OrdinalIgnoreCase)
                             && HasPendingNegativeControlChanges;
            _databasePath = databasePath;
            _parquetService = new ParquetDataService(databasePath);
            _savedSettings = await ReadSavedSettingsAsync(databasePath);
            if (!keepDraft)
            {
                _draft = _savedSettings.Clone();
                NcSuggestText.Visibility = Visibility.Collapsed;
            }
            await PopulateConditionsListAsync();
            ResetDetailsPane();
        }

        // Why the stored negative-control settings could not be read, for the preview; null when they were.
        private string? _unreadableSettings;

        /// <summary>The stored settings; the defaults, with the reason kept for the preview, when they cannot be read, so that they can be set again here.</summary>
        private async Task<NegativeControlSettings> ReadSavedSettingsAsync(string databasePath)
        {
            _unreadableSettings = null;
            try
            {
                return await NegativeControlSettings.LoadAsync(new ProjectDatabaseService(databasePath));
            }
            catch (UnreadableSettingException ex)
            {
                _unreadableSettings = ex.Message;
                return new NegativeControlSettings();
            }
        }

        /// <summary>True when the negative controls were changed here and not applied.</summary>
        public bool HasPendingNegativeControlChanges => !_draft.SameAs(_savedSettings);

        private async Task PopulateConditionsListAsync()
        {
            if (_parquetService == null)
                return;

            var allRawFiles = await _parquetService.GetRawFilesAsync();
            var items = allRawFiles
                .Where(rf => !string.IsNullOrEmpty(rf.BiologicalCondition))
                .GroupBy(rf => rf.BiologicalCondition!)
                .Select(g => new ConditionListItem
                {
                    Name = g.Key,
                    RawFileCount = g.Count(),
                    IsNegativeControl = _draft.IsNegativeControl(g.Key)
                })
                .OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();

            ConditionsListBox.ItemsSource = items;

            // Identifications per run of every condition, from the data as loaded for the Explorer
            _allRawFiles = allRawFiles;
            // New runs or conditions: the overlap is counted again, starting now so the first selection waits less.
            InvalidateOverlap();
            _ = GetOverlapTask();
            _plates = await new PlateService(_databasePath).GetPlatesAsync();
            HashSet<string> excludedRuns;
            try
            {
                excludedRuns = await _parquetService.GetExcludedRunNamesAsync();
            }
            catch (Exception ex)
            {
                ProblemFound?.Invoke(this, $"The runs excluded from the analyses could not be read ({ex.Message.TrimEnd('.')}): the Conditions tab counts them as included, " +
                    "and an excluded blank counts in the preview of the background.");
                excludedRuns = new HashSet<string>();
            }
            _excludedRuns = new HashSet<string>(excludedRuns, StringComparer.Ordinal);
            RefreshNegativeControls(rebuildPlot: false);   // SetData below draws the plot once, with the overlay
            IdentificationsPlot.SetData(allRawFiles, _plates, LoadedDataSource?.Invoke(), excludedRuns);
        }

        private async void ConditionsListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (ConditionsListBox.SelectedItem is ConditionListItem selected)
            {
                IdentificationsPlot.HighlightedKey = selected.Name;
                ShowConditionBeingRead(selected);
                await LoadConditionStatsAsync(selected.Name);
            }
            else
            {
                ResetDetailsPane();
            }
        }

        private const string NotReadYet = "\u2026";   // an ellipsis where a number is still being read

        /// <summary>
        /// The panel of a condition just selected, before its numbers are read: its own name and box at once, no number of
        /// the condition shown before, and no delete until the numbers of what it deletes are there.
        /// </summary>
        private void ShowConditionBeingRead(ConditionListItem selected)
        {
            ConditionHeaderText.Text = $"Condition: {selected.Name}";
            ConditionSubText.Text = "Reading what depends on this condition...";
            ConditionSubText.Visibility = Visibility.Visible;
            _syncingNegativeControls = true;
            NegativeControlCheckBox.IsChecked = _draft.IsNegativeControl(selected.Name);
            _syncingNegativeControls = false;
            NegativeControlCheckBox.Visibility = Visibility.Visible;
            foreach (var number in new[] { StatRawFilesText, StatPlatesText, StatProteinsAfterText, StatClassificationsText, StatExclusionsText, StatOrphanImportsText })
                number.Text = NotReadYet;
            StatProteinsDetailText.Visibility = Visibility.Collapsed;
            PlateNamesList.ItemsSource = null;
            HighlightOverlapRow(selected.Name);
            DeleteConditionButton.IsEnabled = false;
        }

        private async Task LoadConditionStatsAsync(string condition)
        {
            if (_parquetService == null)
                return;
            int request = ++_statsRequest;

            try
            {
                var stats = await _parquetService.GetConditionStatsAsync(condition);

                // What deleting the condition takes out of the project's distinct proteins, from the data as loaded (the
                // database's per-run rows can predate the FDR filter). Distinct counts, never sums: the tile once showed
                // protein-quant rows, one per protein per run (95,988 for 2,744 proteins in one condition of
                // a large project); that row count stays in the delete dialog.
                ConditionProteinOverlap? overlap = null;
                var overlapTask = GetOverlapTask();
                var overlapData = _overlapData;   // the data that task counts (genes for the protein lists)
                if (overlapTask != null)
                {
                    try
                    {
                        overlap = await overlapTask;
                    }
                    catch (Exception ex)
                    {
                        // The rest of the blast radius is still worth showing; the protein numbers read n/a.
                        System.Diagnostics.Debug.WriteLine($"[ConditionsBrowserControl] Protein overlap failed: {ex.Message}");
                    }
                }

                // Another condition may have been selected while counting (or the list reloaded); its panel must not be
                // overwritten.
                if (request != _statsRequest || (ConditionsListBox.SelectedItem as ConditionListItem)?.Name != condition)
                    return;

                ConditionHeaderText.Text = $"Condition: {condition}";
                ConditionSubText.Text =
                    $"Deleting this condition removes its {CountText.Of(stats.RawFileCount, "run")} and everything stored for {(stats.RawFileCount == 1 ? "it" : "them")}.";
                ConditionSubText.Visibility = Visibility.Visible;

                _syncingNegativeControls = true;
                NegativeControlCheckBox.IsChecked = _draft.IsNegativeControl(condition);
                _syncingNegativeControls = false;
                NegativeControlCheckBox.Visibility = Visibility.Visible;

                StatRawFilesText.Text = stats.RawFileCount.ToString("N0");
                StatPlatesText.Text = stats.PlateCount.ToString("N0");
                ShowProteinsAfterRemoval(overlap, condition);
                StatClassificationsText.Text = stats.ClassificationCount.ToString("N0");
                StatExclusionsText.Text = stats.ExclusionCount.ToString("N0");
                StatOrphanImportsText.Text = stats.OrphanImportCount.ToString("N0");

                BuildOverlapChart(overlap, overlapData);
                PlateNamesList.ItemsSource = stats.PlateNames;

                StatsPanel.Visibility = Visibility.Visible;
                BlastRadiusTab.IsEnabled = true;
                DetailTabs.Visibility = Visibility.Visible;
                ShowStatsArea(true);
                DangerZonePanel.Visibility = Visibility.Visible;
                DeleteConditionButton.IsEnabled = stats.RawFileCount > 0;
            }
            catch (Exception ex)
            {
                if (request != _statsRequest)
                    return;   // the numbers of a condition no longer selected
                ConditionSubText.Text = "What depends on this condition could not be read. Select it again to retry.";
                MessageBox.Show(
                    $"Error loading condition statistics:\n\n{ex.Message}",
                    "Stats Error",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
        }

        /// <summary>
        /// The blast radius takes room under the plot only while a condition is selected; otherwise the plot has the
        /// whole area. A split the user dragged is restored the next time a condition is selected.
        /// </summary>
        private void ShowStatsArea(bool show)
        {
            bool shown = StatsSplitter.Visibility == Visibility.Visible;
            if (show == shown)
                return;
            if (show)
            {
                PlotRow.Height = _plotShare;
                StatsRow.Height = _statsShare;
                StatsRow.MinHeight = 80; // the blast radius scrolls, so a small window keeps more of the plot
                StatsSplitter.Visibility = Visibility.Visible;
            }
            else
            {
                if (PlotRow.Height.IsStar && StatsRow.Height.IsStar && StatsRow.Height.Value > 0)
                    (_plotShare, _statsShare) = (PlotRow.Height, StatsRow.Height);
                StatsRow.MinHeight = 0;
                StatsRow.Height = new GridLength(0);
                PlotRow.Height = new GridLength(1, GridUnitType.Star);
                StatsSplitter.Visibility = Visibility.Collapsed;
            }
        }

        /// <summary>
        /// Height the right pane needs: the condition header, the plot at its minimum plot area, and, while a condition
        /// is selected, the blast radius at its minimum (it scrolls inside) and the Danger Zone at full size. Also keeps
        /// the plot row's minimum at the plot's, so the blast radius gives up its room first.
        /// </summary>
        private double RequiredRightPaneHeight()
        {
            double plot = IdentificationsPlot.MinimumHeight() + IdentificationsPlot.Margin.Top + IdentificationsPlot.Margin.Bottom;
            if (Math.Abs(PlotRow.MinHeight - plot) > 0.5)
                PlotRow.MinHeight = plot;
            double required = ScrollingPaneLayout.OuterHeight(ConditionHeaderBorder) + plot
                + ScrollingPaneLayout.OuterHeight(DangerZonePanel);
            if (StatsSplitter.Visibility == Visibility.Visible)
                required += ScrollingPaneLayout.OuterHeight(StatsSplitter) + StatsRow.MinHeight;
            return required;
        }

        /// <summary>
        /// Forgets the open project: its conditions, runs, negative controls and their edits, plot and tables, so nothing
        /// of it is shown under the next one.
        /// </summary>
        public void ResetForProjectSwitch()
        {
            _numberDebounce.Stop();
            _statsRequest++;   // numbers still being read are the project's that goes
            _databasePath = string.Empty;
            _parquetService = null;
            _savedSettings = new NegativeControlSettings();
            _draft = new NegativeControlSettings();
            _allRawFiles = new List<RawFileInfo>();
            _plates = new List<PlateInfo>();
            _excludedRuns = new HashSet<string>(StringComparer.Ordinal);
            _blankProteins = new List<BlankProteinView>();
            InvalidateOverlap();
            BuildOverlapChart(null, null);
            NcSuggestText.Visibility = Visibility.Collapsed;
            BlankProteinFilterBox.Text = string.Empty;
            BlankProteinsGrid.ItemsSource = null;
            BlankProteinsSummaryText.Text = string.Empty;
            ConditionsListBox.ItemsSource = null;
            RefreshNegativeControls(rebuildPlot: false);
            IdentificationsPlot.SetData(_allRawFiles, _plates, null, new HashSet<string>());
            ResetDetailsPane();
        }

        private void ResetDetailsPane()
        {
            IdentificationsPlot.HighlightedKey = null;
            ConditionHeaderText.Text = "Select a condition";
            ConditionSubText.Text = string.Empty;
            ConditionSubText.Visibility = Visibility.Collapsed;
            NegativeControlCheckBox.Visibility = Visibility.Collapsed;
            StatsPanel.Visibility = Visibility.Collapsed;
            DangerZonePanel.Visibility = Visibility.Collapsed;
            PlateNamesList.ItemsSource = null;
            BlastRadiusTab.IsEnabled = false;

            // With negative controls marked, their tabs stay open without a selection, so a project with blanks shows
            // its settings and blank proteins without first clicking a condition. The blast radius needs one.
            bool showNegativeControls = _draft.Conditions.Count > 0;
            DetailTabs.Visibility = showNegativeControls ? Visibility.Visible : Visibility.Collapsed;
            if (showNegativeControls && (DetailTabs.SelectedItem == null || DetailTabs.SelectedItem == BlastRadiusTab))
                DetailTabs.SelectedItem = NegativeControlsTab;
            ShowStatsArea(showNegativeControls);
        }

        /// <summary>
        /// Reads the runs, their conditions and the runs excluded by hand again (after a filter pass), keeping the selected
        /// condition and tab and the negative-control changes not applied yet, which then act on the runs as they are now.
        /// </summary>
        public async Task ReloadRunsKeepingSelectionAsync()
        {
            if (string.IsNullOrEmpty(_databasePath))
                return;
            string? selected = (ConditionsListBox.SelectedItem as ConditionListItem)?.Name;
            var tab = DetailTabs.SelectedItem;
            await PopulateConditionsListAsync();
            if (selected != null)
            {
                SelectCondition(selected);
                DetailTabs.SelectedItem = tab;
            }
            else
                ResetDetailsPane();
        }

        /// <summary>
        /// Reloads the conditions and the saved negative-control settings, keeping the selected condition and tab.
        /// Called after the host applied new negative controls.
        /// </summary>
        public async Task ReloadKeepingSelectionAsync()
        {
            if (string.IsNullOrEmpty(_databasePath))
                return;
            string? selected = (ConditionsListBox.SelectedItem as ConditionListItem)?.Name;
            var tab = DetailTabs.SelectedItem;
            _savedSettings = await ReadSavedSettingsAsync(_databasePath);
            _draft = _savedSettings.Clone();
            NcSuggestText.Visibility = Visibility.Collapsed;
            await PopulateConditionsListAsync();
            if (selected != null)
            {
                SelectCondition(selected);
                DetailTabs.SelectedItem = tab;
            }
            else
                ResetDetailsPane();
        }

        // ------------------------------------------------------------------------------------------------------------
        // Proteins after removal
        // ------------------------------------------------------------------------------------------------------------

        private static readonly Brush KeptBrush = ColorMapper.FrozenBrush(Color.FromRgb(0x10, 0xb9, 0x81));
        private static readonly Brush LostBrush = ColorMapper.FrozenBrush(Color.FromRgb(0xdc, 0x26, 0x26));
        private static readonly Brush TrackBrush = ColorMapper.FrozenBrush(Color.FromRgb(0xe2, 0xe8, 0xf0));
        private static readonly Brush SelectedRowBrush = ColorMapper.FrozenBrush(Color.FromRgb(0xf1, 0xf5, 0xf9));
        private static readonly Brush ChartTextBrush = ColorMapper.FrozenBrush(Color.FromRgb(0x33, 0x41, 0x55));
        private static readonly Brush ChartCountBrush = ColorMapper.FrozenBrush(Color.FromRgb(0x47, 0x55, 0x69));
        private static readonly Brush ChartMutedBrush = ColorMapper.FrozenBrush(Color.FromRgb(0x94, 0xa3, 0xb8));

        /// <summary>
        /// The overlap for the data as loaded now and the current raw-file list: the cached task when both are the
        /// ones it counted, else a new count on a background thread. Null before the data is loaded.
        /// </summary>
        private Task<ConditionProteinOverlap>? GetOverlapTask()
        {
            var data = LoadedDataSource?.Invoke();
            if (data == null)
                return null;
            if (_overlapTask != null && !_overlapTask.IsFaulted && !_overlapTask.IsCanceled
                && ReferenceEquals(data, _overlapData) && ReferenceEquals(_allRawFiles, _overlapRawFiles))
                return _overlapTask;

            // The project's runs: every run of every condition (negative controls and excluded runs too), and runs with
            // no condition, which stay whatever is deleted. A run listed twice keeps its first condition.
            var runToCondition = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var rf in _allRawFiles)
                if (!string.IsNullOrEmpty(rf.RawFileName))
                    runToCondition.TryAdd(rf.RawFileName, rf.BiologicalCondition ?? string.Empty);
            var proteinsPerFile = data.ProteinsPerFile;

            _overlapData = data;
            _overlapRawFiles = _allRawFiles;
            _overlapTask = Task.Run(() => ConditionProteinOverlap.Compute(proteinsPerFile, runToCondition));
            return _overlapTask;
        }

        private void InvalidateOverlap()
        {
            _overlapTask = null;
            _overlapData = null;
            _overlapRawFiles = null;
        }

        private void ShowProteinsAfterRemoval(ConditionProteinOverlap? overlap, string condition)
        {
            if (overlap == null || !overlap.Conditions.TryGetValue(condition, out var s))
            {
                StatProteinsAfterText.Text = "n/a";
                StatProteinsDetailText.Visibility = Visibility.Collapsed;
                return;
            }
            StatProteinsAfterText.Text = $"{s.AfterRemoval:N0} / {overlap.Total:N0}";
            StatProteinsDetailText.Text = $"{s.InCondition:N0} in this condition, {s.Lost:N0} only here";
            StatProteinsDetailText.Visibility = Visibility.Visible;
        }

        /// <summary>
        /// One bar per condition, in the list's order, spanning the project's proteins: kept if the condition were
        /// deleted, then lost. The rows are rebuilt only when the overlap, the conditions or their negative-control
        /// flags change; otherwise only the selected row's highlight moves.
        /// </summary>
        private void BuildOverlapChart(ConditionProteinOverlap? overlap, ProteomicsData? data)
        {
            var items = (ConditionsListBox.ItemsSource as IEnumerable<ConditionListItem>)?
                .Where(i => overlap != null && overlap.Conditions.ContainsKey(i.Name))
                .ToList();
            if (overlap == null || data == null || items == null || items.Count == 0 || overlap.Total == 0)
            {
                OverlapChartSection.Visibility = Visibility.Collapsed;
                OverlapChartPanel.Children.Clear();
                _chartRows.Clear();
                _chartOverlap = null;
                _chartData = null;
                _chartKey = "";
                return;
            }

            string key = string.Join("\n", items.Select(i => (_draft.IsNegativeControl(i.Name) ? "1" : "0") + i.Name));
            if (!ReferenceEquals(overlap, _chartOverlap) || key != _chartKey)
            {
                _chartOverlap = overlap;
                _chartData = data;
                _chartKey = key;
                _chartRows.Clear();
                OverlapChartPanel.Children.Clear();
                OverlapTotalRun.Text = overlap.Total.ToString("N0");
                foreach (var item in items)
                    OverlapChartPanel.Children.Add(BuildOverlapRow(item.Name, overlap.Conditions[item.Name], overlap.Total));
            }
            OverlapChartSection.Visibility = Visibility.Visible;
            HighlightOverlapRow((ConditionsListBox.SelectedItem as ConditionListItem)?.Name);
        }

        private Border BuildOverlapRow(string condition, ConditionProteinStats s, int total)
        {
            var grid = new Grid();
            // Shared name and count columns line the bars up; the bar takes the rest of the width (star), so it follows
            // every resize without a SizeChanged handler.
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto, SharedSizeGroup = "OverlapName" });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = 40 });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto, SharedSizeGroup = "OverlapCounts" });

            var name = new TextBlock
            {
                FontSize = 11.5,
                Foreground = ChartTextBrush,
                MaxWidth = 260,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 10, 0),
                ToolTip = condition
            };
            name.Inlines.Add(new System.Windows.Documents.Run(condition));
            if (_draft.IsNegativeControl(condition))
                name.Inlines.Add(new System.Windows.Documents.Run(" (negative control)") { Foreground = ChartMutedBrush, FontWeight = FontWeights.Normal });
            Grid.SetColumn(name, 0);
            grid.Children.Add(name);

            var bar = new Grid { Height = 14, Background = TrackBrush, VerticalAlignment = VerticalAlignment.Center };
            // Kept and lost stack to the project total. A non-zero segment keeps 5 px so a small one can still be seen
            // and double-clicked.
            bar.ColumnDefinitions.Add(SegmentColumn(s.AfterRemoval));
            bar.ColumnDefinitions.Add(SegmentColumn(s.Lost));
            if (s.AfterRemoval > 0)
                bar.Children.Add(Segment(condition, lost: false, s.AfterRemoval, 0,
                    s.Lost > 0 ? new CornerRadius(2, 0, 0, 2) : new CornerRadius(2)));
            if (s.Lost > 0)
                bar.Children.Add(Segment(condition, lost: true, s.Lost, 1,
                    s.AfterRemoval > 0 ? new CornerRadius(0, 2, 2, 0) : new CornerRadius(2)));
            Grid.SetColumn(bar, 1);
            grid.Children.Add(bar);

            var counts = new TextBlock
            {
                Text = $"{s.AfterRemoval:N0} / {total:N0}  " + (s.Lost == 0 ? "(none lost)" : $"(-{s.Lost:N0})"),
                FontSize = 11,
                Foreground = ChartCountBrush,
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Right,
                Margin = new Thickness(10, 0, 0, 0)
            };
            Grid.SetColumn(counts, 2);
            grid.Children.Add(counts);

            var row = new Border
            {
                Child = grid,
                Background = Brushes.Transparent,   // hit-testable across the whole row
                CornerRadius = new CornerRadius(3),
                Padding = new Thickness(4, 3, 4, 3),
                Cursor = System.Windows.Input.Cursors.Hand
            };
            row.MouseLeftButtonDown += (s2, e) =>
            {
                if (e.ClickCount == 1)
                    SelectCondition(condition);
            };
            _chartRows[condition] = (row, name);
            return row;

            static ColumnDefinition SegmentColumn(int proteins) => proteins > 0
                ? new ColumnDefinition { Width = new GridLength(proteins, GridUnitType.Star), MinWidth = 5 }
                : new ColumnDefinition { Width = new GridLength(0) };
        }

        private Border Segment(string condition, bool lost, int proteins, int column, CornerRadius corners)
        {
            var segment = new Border
            {
                Background = lost ? LostBrush : KeptBrush,
                CornerRadius = corners,
                ToolTip = lost
                    ? $"Lost: {proteins:N0} proteins identified only in this condition. Double-click to list them."
                    : $"Kept: {proteins:N0} proteins still identified in other conditions. Double-click to list them."
            };
            Grid.SetColumn(segment, column);
            // A single click bubbles to the row, which selects the condition; the second click of a double-click lists.
            segment.MouseLeftButtonDown += (s, e) =>
            {
                if (e.ClickCount != 2)
                    return;
                e.Handled = true;
                // Opened after the click is processed, so the modal dialog does not start inside the mouse handler.
                Dispatcher.InvokeAsync(() => ShowOverlapProteins(condition, lost), DispatcherPriority.Input);
            };
            return segment;
        }

        private void HighlightOverlapRow(string? selected)
        {
            foreach (var (condition, (row, name)) in _chartRows)
            {
                bool isSelected = string.Equals(condition, selected, StringComparison.Ordinal);
                row.Background = isSelected ? SelectedRowBrush : Brushes.Transparent;
                name.FontWeight = isSelected ? FontWeights.Bold : FontWeights.Normal;
            }
        }

        /// <summary>Rebuilds the chart rows after a negative-control flag changed (their names say so).</summary>
        private void RefreshOverlapChart()
        {
            if (_chartOverlap != null)
                BuildOverlapChart(_chartOverlap, _chartData);
        }

        private void ShowOverlapProteins(string condition, bool lost)
        {
            var overlap = _chartOverlap;
            var data = _chartData;
            if (overlap == null || data == null || !overlap.Conditions.TryGetValue(condition, out var s))
                return;

            var geneMap = data.ProteinToGeneMap;
            var rows = overlap.ProteinRuns(condition, lost)
                .Select(r => new ProteinListRow
                {
                    Protein = r.Protein,
                    Genes = geneMap.TryGetValue(r.Protein, out var genes) ? genes ?? string.Empty : string.Empty,
                    Runs = r.RunsInCondition,
                    RunsTotal = s.Runs,
                    OtherRuns = r.RunsElsewhere
                })
                .ToList();
            string title = lost
                ? $"{condition}: {rows.Count:N0} proteins lost if removed"
                : $"{condition}: {rows.Count:N0} proteins kept after removal";
            string subtitle = lost
                ? $"Identified only in this condition's runs, in {IdentificationFilterText.AsLoaded(data)}, so deleting the condition removes them from the project."
                : $"Identified in at least one run outside this condition, in {IdentificationFilterText.AsLoaded(data)}, so they stay in the project if it is deleted. Runs in condition 0 means the condition never identified it.";
            var dialog = new ProteinListDialog(title, subtitle, rows, idHeader: data.IsGeneMatrix && !data.RowsAreProteinGroups ? "Gene" : "Protein")
            {
                Owner = Window.GetWindow(this)
            };
            dialog.ShowDialog();
        }

        // ------------------------------------------------------------------------------------------------------------
        // Negative controls
        // ------------------------------------------------------------------------------------------------------------

        private Dictionary<string, int> RunToPlate() => _allRawFiles
            .Where(rf => rf.PlateId.HasValue)
            .GroupBy(rf => rf.RawFileName, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First().PlateId!.Value, StringComparer.Ordinal);

        private Dictionary<int, string> PlateNames() => _plates
            .GroupBy(p => p.PlateId)
            .ToDictionary(g => g.Key, g => g.First().PlateName);

        private string PlateNameOf(string run)
        {
            var plateId = _allRawFiles.FirstOrDefault(rf => rf.RawFileName == run)?.PlateId;
            return plateId.HasValue ? _plates.FirstOrDefault(p => p.PlateId == plateId.Value)?.PlateName ?? $"Plate {plateId}" : "No plate";
        }

        /// <summary>
        /// Rebuilds everything that shows the draft: the plot's blank markings and after-removal counts, the rule
        /// controls, the blank-run checklist, the preview, and (when shown) the Blank Proteins table.
        /// </summary>
        private void RefreshNegativeControls(bool rebuildPlot = true)
        {
            _numberDebounce.Stop();
            var data = LoadedDataSource?.Invoke();
            _plan = null;
            _preview = null;
            _blankProteinsStale = true;

            SyncNegativeControlControls();

            if (data != null && _draft.Conditions.Count > 0)
            {
                // Removal is previewed even while it is switched off, so the effect can be judged before turning it on.
                var previewSettings = _draft.Clone();
                previewSettings.RemovalEnabled = true;
                _plan = BackgroundRemovalService.BuildPlan(data, previewSettings, RunToPlate(), PlateNames(), _excludedRuns);
                _preview = previewSettings.RemovesBackground && _plan.SelectedBlanks.Count > 0
                    ? BackgroundRemovalService.Summarize(data, _plan)
                    : null;
            }

            IdentificationsPlot.SetNegativeControls(_plan == null ? null : new NegativeControlOverlay
            {
                BlankRuns = _plan.BlankRuns,
                LeftOutBlanks = new HashSet<string>(_plan.BlankRuns.Where(r => !_plan.SelectedBlanks.Contains(r)), StringComparer.Ordinal),
                Removal = _preview?.Runs
            }, rebuildPlot, preferAfterRemoval: _savedSettings.RemovesBackground && _draft.SameAs(_savedSettings));

            BuildBlankRunsList(data);
            BuildPreview(data);
            UpdateNegativeControlStatus(data);
            if (DetailTabs.SelectedItem == BlankProteinsTab)
                RefreshBlankProteins();
        }

        private void SyncNegativeControlControls()
        {
            _syncingNegativeControls = true;
            try
            {
                RemovalEnabledCheckBox.IsChecked = _draft.RemovalEnabled;
                FrequencyCheckBox.IsChecked = _draft.UseFrequency;
                IntensityCheckBox.IsChecked = _draft.UseIntensity;
                // In full: the boxes are read back together at every edit, so a number shown rounded would become the rounded one.
                string fraction = (_draft.MinFraction * 100).ToString("0.##########", CultureInfo.CurrentCulture);
                if (!TryParseNumber(MinFractionBox.Text, out var shown) || Math.Abs(shown - _draft.MinFraction * 100) > 1e-9)
                    MinFractionBox.Text = fraction;
                if (!TryParseNumber(IntensityFactorBox.Text, out var factor) || Math.Abs(factor - _draft.IntensityFactor) > 1e-9)
                    IntensityFactorBox.Text = _draft.IntensityFactor.ToString("0.##########", CultureInfo.CurrentCulture);
                if (!int.TryParse(MinBlanksBox.Text, NumberStyles.Integer, CultureInfo.CurrentCulture, out var minBlanks) || minBlanks != _draft.MinBlanksPerScope)
                    MinBlanksBox.Text = _draft.MinBlanksPerScope.ToString(CultureInfo.CurrentCulture);
                BlankLevelCombo.SelectedIndex = _draft.BlankLevel == BlankLevelStatistic.Max ? 0 : 1;
                EitherRuleRadio.IsChecked = !_draft.RequireBothRules;
                BothRulesRadio.IsChecked = _draft.RequireBothRules;
                PerPlateRadio.IsChecked = _draft.PerPlate;
                WholeProjectRadio.IsChecked = !_draft.PerPlate;
                ExcludeBlanksCheckBox.IsChecked = _draft.ExcludeBlankRunsFromAnalysis;

                MinFractionBox.IsEnabled = _draft.UseFrequency;
                IntensityFactorBox.IsEnabled = _draft.UseIntensity;
                BlankLevelCombo.IsEnabled = _draft.UseIntensity;
                CombineRow.IsEnabled = _draft.UseFrequency && _draft.UseIntensity;
                MinBlanksRow.IsEnabled = _draft.PerPlate;

                if (ConditionsListBox.SelectedItem is ConditionListItem selected)
                    NegativeControlCheckBox.IsChecked = _draft.IsNegativeControl(selected.Name);
            }
            finally
            {
                _syncingNegativeControls = false;
            }
            // A box whose text was no number holds the draft's again: it is valid now, though nobody typed in it.
            ReadNumberBoxes();
        }

        private static readonly Brush ValidBoxBorder = ColorMapper.FrozenBrush(Color.FromRgb(0xab, 0xad, 0xb3));
        private static readonly Brush InvalidBoxBorder = ColorMapper.FrozenBrush(Color.FromRgb(0xdc, 0x26, 0x26));

        /// <summary>
        /// Reads the number boxes: a red border on each that holds no valid number, <see cref="_numbersValid"/> for them
        /// together, and each valid number into the draft. True when the draft changed.
        /// </summary>
        private bool ReadNumberBoxes()
        {
            bool Check(TextBox box, bool valid)
            {
                box.BorderBrush = valid ? ValidBoxBorder : InvalidBoxBorder;
                return valid;
            }

            bool changed = false;
            bool percentValid = Check(MinFractionBox, TryParseNumber(MinFractionBox.Text, out var percent) && percent > 0 && percent <= 100);
            if (percentValid && Math.Abs(_draft.MinFraction - percent / 100) > 1e-12) { _draft.MinFraction = percent / 100; changed = true; }

            bool factorValid = Check(IntensityFactorBox, TryParseNumber(IntensityFactorBox.Text, out var factor) && factor > 0);
            if (factorValid && Math.Abs(_draft.IntensityFactor - factor) > 1e-12) { _draft.IntensityFactor = factor; changed = true; }

            bool minBlanksValid = Check(MinBlanksBox, int.TryParse(MinBlanksBox.Text, NumberStyles.Integer, CultureInfo.CurrentCulture, out var minBlanks) && minBlanks >= 1);
            if (minBlanksValid && _draft.MinBlanksPerScope != minBlanks) { _draft.MinBlanksPerScope = minBlanks; changed = true; }

            _numbersValid = percentValid && factorValid && minBlanksValid;
            return changed;
        }

        private static bool TryParseNumber(string text, out double value) =>
            double.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out value)
            || double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value);

        private void BuildBlankRunsList(ProteomicsData? data)
        {
            bool any = _plan != null && _plan.BlankRuns.Count > 0;
            NcBody.Visibility = _draft.Conditions.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            SuggestOutliersButton.IsEnabled = any;
            UseAllBlanksButton.IsEnabled = any && _plan!.SelectedBlanks.Count < _plan.BlankRuns.Count;

            if (data == null || _draft.Conditions.Count == 0)
            {
                // The checklist is built from the loaded protein counts. Drop it here, or the previous load stays on screen.
                NcIntroText.Text = data == null
                    ? "Negative controls are available when the project data is loaded."
                    : "No condition is marked as a negative control. Select the condition that holds your blanks " +
                      "(runs with no cell) and tick \"Negative control (blanks)\" above. Several conditions can be marked.";
                BlankRunsPanel.Children.Clear();
                _blankListShown = "";
                return;
            }
            NcIntroText.Text = $"Negative controls: {string.Join(", ", _draft.Conditions.OrderBy(c => c, StringComparer.OrdinalIgnoreCase))}. " +
                               $"{_plan?.SelectedBlanks.Count ?? 0} of {_plan?.BlankRuns.Count ?? 0} blank runs are used for the estimate.";
            if (!any)
            {
                BlankRunsPanel.Children.Clear();
                _blankListShown = "";
                BlankRunsPanel.Children.Add(new TextBlock { Text = "These conditions have no loaded run.", Style = (Style)FindResource("NcText") });
                return;
            }

            // Same blanks as on screen: only the ticks change, so the list keeps its scroll position and focus.
            string shown = string.Join("|", _plan!.BlankRuns.OrderBy(r => r, StringComparer.Ordinal)) + "#" +
                           string.Join("|", _plan.ManuallyExcludedBlanks.OrderBy(r => r, StringComparer.Ordinal));
            if (shown == _blankListShown)
            {
                _syncingBlankList = true;
                foreach (var box in BlankRunsPanel.Children.OfType<CheckBox>())
                    box.IsChecked = _plan.SelectedBlanks.Contains((string)box.Tag);
                _syncingBlankList = false;
                return;
            }
            _blankListShown = shown;
            BlankRunsPanel.Children.Clear();

            foreach (var plateGroup in _plan!.BlankRuns
                         .OrderBy(r => PlateNameOf(r), StringComparer.OrdinalIgnoreCase)
                         .ThenBy(r => r, StringComparer.Ordinal)
                         .GroupBy(PlateNameOf))
            {
                BlankRunsPanel.Children.Add(new TextBlock
                {
                    Text = plateGroup.Key,
                    FontSize = 11,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = new SolidColorBrush(Color.FromRgb(0x64, 0x74, 0x8b)),
                    Margin = new Thickness(0, 4, 0, 1)
                });
                foreach (var run in plateGroup)
                {
                    int proteins = data.ProteinCountPerFile.TryGetValue(run, out var n) ? n : 0;
                    bool excluded = _plan.ManuallyExcludedBlanks.Contains(run);
                    var box = new CheckBox
                    {
                        IsChecked = _plan.SelectedBlanks.Contains(run),
                        IsEnabled = !excluded,
                        Tag = run,
                        Style = (Style)FindResource("NcCheckBox"),
                        Margin = new Thickness(6, 1, 0, 1),
                        Content = new TextBlock
                        {
                            Inlines =
                            {
                                new System.Windows.Documents.Run(run),
                                new System.Windows.Documents.Run($"   {proteins:N0} protein groups" + (excluded ? " (excluded in the Explorer)" : ""))
                                    { Foreground = new SolidColorBrush(Color.FromRgb(0x94, 0xa3, 0xb8)) }
                            },
                            TextTrimming = TextTrimming.CharacterEllipsis
                        },
                        ToolTip = excluded ? run + "\nExcluded in the Explorer: never used for the estimate. Restore it there to use it." : run
                    };
                    box.Checked += (s, e) => { if (!_syncingBlankList) SetBlankUsed((string)((CheckBox)s!).Tag, true); };
                    box.Unchecked += (s, e) => { if (!_syncingBlankList) SetBlankUsed((string)((CheckBox)s!).Tag, false); };
                    BlankRunsPanel.Children.Add(box);
                }
            }
        }

        private void SetBlankUsed(string run, bool used)
        {
            bool isLeftOut = _draft.LeftOutRuns.Contains(run, StringComparer.Ordinal);
            if (used == !isLeftOut)
                return;
            if (used)
                _draft.LeftOutRuns.RemoveAll(r => string.Equals(r, run, StringComparison.Ordinal));
            else
                _draft.LeftOutRuns.Add(run);
            NcSuggestText.Visibility = Visibility.Collapsed;
            RefreshNegativeControls();
        }

        private void BuildPreview(ProteomicsData? data)
        {
            PreviewPanel.Children.Clear();
            void Line(string text, Brush? color = null, bool bold = false) => PreviewPanel.Children.Add(new TextBlock
            {
                Text = text,
                Style = (Style)FindResource("NcText"),
                Margin = new Thickness(0, 1, 0, 1),
                Foreground = color ?? new SolidColorBrush(Color.FromRgb(0x33, 0x41, 0x55)),
                FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal
            });
            var warn = new SolidColorBrush(Color.FromRgb(0xb4, 0x53, 0x09));

            if (_unreadableSettings != null)
                Line(_unreadableSettings + " These are the defaults; set the negative controls again and press Apply.", warn, bold: true);
            if (data == null || _plan == null)
            {
                Line("Nothing to preview yet.");
                return;
            }
            if (!_draft.UseFrequency && !_draft.UseIntensity)
            {
                Line("No rule is ticked, so no background is removed.", warn);
            }
            else if (_plan.SelectedBlanks.Count == 0)
            {
                Line("No blank run is selected, so no background can be estimated.", warn);
            }
            else if (_preview != null)
            {
                Line(_draft.RemovalEnabled ? "With these settings:" : "If background removal were switched on:", bold: true);

                foreach (var scope in _plan.Scopes)
                {
                    string blanks = scope.SelectedBlanks.Count == 1 ? "1 blank" : $"{scope.SelectedBlanks.Count} blanks";
                    var parts = new List<string> { $"{scope.BlankProteins.Count:N0} proteins seen in {blanks}" };
                    if (_draft.UseFrequency)
                        parts.Add($"{scope.FrequentProteins.Count:N0} frequent");
                    // How strong the blanks are against the cells: strong blanks put more cell proteins below the blank level.
                    double blankSignal = MedianSignal(data, scope.SelectedBlanks);
                    double cellSignal = MedianSignal(data, scope.Runs.Where(r => !_plan.BlankRuns.Contains(r)));
                    if (blankSignal > 0 && cellSignal > 0)
                        parts.Add($"blank signal {RatioText(blankSignal / cellSignal)}");
                    Line($"{scope.Name}: {string.Join(", ", parts)}.");
                    if (_draft.UseFrequency && scope.SelectedBlanks.Count == 1)
                        Line($"   With a single blank, every protein in it is frequent, whatever the percentage.", warn);
                }
                if (_draft.PerPlate && _plan.PlatesUsingProjectBlanks.Count > 0)
                    Line($"{string.Join(", ", _plan.PlatesUsingProjectBlanks)}: fewer than {CountText.Of(_draft.MinBlanksPerScope, "selected blank")}, " +
                         $"so these runs use every selected blank of the project ({_plan.SelectedBlanks.Count}).");

                int removed = _preview.MeasurementsRemovedByFrequency + _preview.MeasurementsRemovedByIntensity;
                double share = _preview.MeasurementsTotal > 0 ? removed / (double)_preview.MeasurementsTotal : 0;
                string byRule = _draft.UseFrequency && _draft.UseIntensity && !_draft.RequireBothRules
                    ? $" ({_preview.MeasurementsRemovedByFrequency:N0} by frequency, {_preview.MeasurementsRemovedByIntensity:N0} by intensity)"
                    : "";
                Line($"Protein measurements removed from the analysed runs: {removed:N0} of {_preview.MeasurementsTotal:N0} ({ShareText(share)}){byRule}. " +
                     $"{_preview.ProteinsRemovedEverywhere:N0} proteins are left with no measurement.");

                // How much each condition loses: the share of a run's protein groups removed, over the condition's runs.
                var byCondition = _allRawFiles
                    .Where(rf => !string.IsNullOrEmpty(rf.BiologicalCondition) && !_draft.IsNegativeControl(rf.BiologicalCondition)
                                 && _preview.Runs.ContainsKey(rf.RawFileName))
                    .GroupBy(rf => rf.BiologicalCondition!)
                    .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase);
                foreach (var g in byCondition)
                {
                    var lost = g.Select(rf => _preview.Runs[rf.RawFileName])
                        .Where(s => s.RawProteins > 0)
                        .Select(s => 1.0 - s.KeptProteins / (double)s.RawProteins)
                        .OrderBy(x => x)
                        .ToList();
                    if (lost.Count == 0)
                        continue;
                    double median = RobustStats.Median(lost);
                    Line($"   {g.Key}: runs lose a median {median:P0} of their protein groups (range {lost[0]:P0} to {lost[^1]:P0}).",
                        median >= 0.5 ? warn : null);
                }
            }

            if (_draft.ExcludeBlankRunsFromAnalysis && _plan.BlankRuns.Count > 0)
                Line($"{CountText.Of(_plan.BlankRuns.Count, "blank run")} {(_plan.BlankRuns.Count == 1 ? "is" : "are")} left out of the cell analyses.");
            if (_plan.ManuallyExcludedBlanks.Count > 0)
                Line($"{CountText.Of(_plan.ManuallyExcludedBlanks.Count, "blank run")} excluded in the Explorer {(_plan.ManuallyExcludedBlanks.Count == 1 ? "is" : "are")} not used for the estimate.");
        }

        /// <summary>
        /// A share as a percentage with the digits it needs: 46%, 3.2%, 0.24%. A share above zero never reads 0%.
        /// </summary>
        internal static string ShareText(double share)
        {
            double percent = share * 100;
            if (percent > 0 && percent < 0.01)
                return "less than " + 0.01.ToString("0.##", CultureInfo.CurrentCulture) + "%";
            return percent.ToString(percent >= 10 ? "0" : percent >= 1 ? "0.#" : "0.##", CultureInfo.CurrentCulture) + "%";
        }

        /// <summary>The blanks' signal against the cells': a share of it below one, so many times it from there on.</summary>
        internal static string RatioText(double ratio) => ratio < 1
            ? $"{ShareText(ratio)} of the cells'"
            : $"{ratio.ToString("0.#", CultureInfo.CurrentCulture)} times the cells'";

        private static double MedianSignal(ProteomicsData data, IEnumerable<string> runs)
        {
            return RobustStats.Median(runs.Select(r => data.TotalIonCurrentPerFile.TryGetValue(r, out var v) ? v : double.NaN).Where(v => v > 0), ofNone: 0);
        }

        private void UpdateNegativeControlStatus(ProteomicsData? data)
        {
            bool pending = !_draft.SameAs(_savedSettings);
            ApplyNegativeControlsButton.IsEnabled = pending && data != null && _numbersValid;
            DiscardNegativeControlsButton.IsEnabled = pending;
            var applied = AppliedRemovalSource?.Invoke();
            string appliedText = applied != null && !string.IsNullOrEmpty(applied.Describe())
                ? $"Applied now: {applied.Describe()}."
                : _savedSettings.Conditions.Count > 0 ? "Applied now: no change to the analyses." : "";
            NcStatusText.Text = pending
                ? "These changes are a preview only. Apply and reprocess to use them in every analysis; cell type calls will change with them, and the present ones are kept." + (appliedText.Length > 0 ? " " + appliedText : "")
                : appliedText;
            NcStatusText.Foreground = new SolidColorBrush(pending ? Color.FromRgb(0xb4, 0x53, 0x09) : Color.FromRgb(0x47, 0x55, 0x69));
        }

        private void NegativeControlCheckBox_Changed(object sender, RoutedEventArgs e)
        {
            if (_syncingNegativeControls || ConditionsListBox.SelectedItem is not ConditionListItem selected)
                return;
            bool mark = NegativeControlCheckBox.IsChecked == true;
            if (mark && !_draft.IsNegativeControl(selected.Name))
                _draft.Conditions.Add(selected.Name);
            else if (!mark)
                _draft.Conditions.RemoveAll(c => string.Equals(c, selected.Name, StringComparison.Ordinal));
            selected.IsNegativeControl = mark;
            ConditionsListBox.Items.Refresh();
            ConditionsListBox.SelectedItem = selected;
            RefreshNegativeControls();
            RefreshOverlapChart();
            if (mark)
                DetailTabs.SelectedItem = NegativeControlsTab;
        }

        private void NcOption_Changed(object sender, RoutedEventArgs e)
        {
            if (_syncingNegativeControls || RemovalEnabledCheckBox == null || BlankLevelCombo == null || BothRulesRadio == null
                || ExcludeBlanksCheckBox == null)
                return;
            _draft.RemovalEnabled = RemovalEnabledCheckBox.IsChecked == true;
            _draft.UseFrequency = FrequencyCheckBox.IsChecked == true;
            _draft.UseIntensity = IntensityCheckBox.IsChecked == true;
            _draft.BlankLevel = BlankLevelCombo.SelectedIndex == 1 ? BlankLevelStatistic.Median : BlankLevelStatistic.Max;
            _draft.RequireBothRules = BothRulesRadio.IsChecked == true;
            _draft.PerPlate = PerPlateRadio.IsChecked == true;
            _draft.ExcludeBlankRunsFromAnalysis = ExcludeBlanksCheckBox.IsChecked == true;
            RefreshNegativeControls();
        }

        private void NcNumber_Changed(object sender, TextChangedEventArgs e)
        {
            if (_syncingNegativeControls || MinFractionBox == null || IntensityFactorBox == null || MinBlanksBox == null)
                return;
            if (ReadNumberBoxes())
            {
                _numberDebounce.Stop();
                _numberDebounce.Start();
            }
            UpdateNegativeControlStatus(LoadedDataSource?.Invoke());
        }

        /// <summary>
        /// Leaves out the blanks with far more protein groups than the others: above the median plus 3 robust standard
        /// deviations (1.4826 x MAD) and above 1.5 times the median. On a real project this picks the three blanks at
        /// 466 to 667 protein groups against a median of 166.
        /// </summary>
        private void SuggestOutliersButton_Click(object sender, RoutedEventArgs e)
        {
            var data = LoadedDataSource?.Invoke();
            // The blanks that can estimate the background: one excluded in the Explorer never does, and is no measure of the others.
            var blanks = _plan?.BlankRuns.Where(r => !_plan.ManuallyExcludedBlanks.Contains(r)).ToList();
            if (data == null || blanks == null || blanks.Count < 3)
            {
                NcSuggestText.Text = "Suggestions need at least 3 blank runs that are not excluded.";
                NcSuggestText.Visibility = Visibility.Visible;
                return;
            }
            var counts = blanks.ToDictionary(r => r, r => data.ProteinCountPerFile.TryGetValue(r, out var n) ? n : 0);
            var perBlank = counts.Values.Select(v => (double)v).ToList();
            double median = RobustStats.Median(perBlank);
            double bar = Math.Max(median + 3 * RobustStats.NormalScale * RobustStats.MedianAbsoluteDeviation(perBlank), 1.5 * median);
            var outliers = counts.Where(kv => kv.Value > bar).OrderBy(kv => kv.Key, StringComparer.Ordinal).ToList();

            _draft.LeftOutRuns = outliers.Select(kv => kv.Key).ToList();
            NcSuggestText.Text = outliers.Count == 0
                ? $"No outlier: every blank has at most {bar:N0} protein groups (median {median:N0}). All blanks are used."
                : OutlierText(outliers.Select(kv => kv.Value).Order().ToList(), counts.Where(kv => kv.Value <= bar).Select(kv => kv.Value).Order().ToList());
            NcSuggestText.Visibility = Visibility.Visible;
            RefreshNegativeControls();
        }

        /// <summary>What was left out and what the blanks that stay hold, each by its own numbers (both lists in ascending order).</summary>
        private static string OutlierText(IReadOnlyList<int> leftOut, IReadOnlyList<int> kept)
        {
            string groups = leftOut[0] == leftOut[^1] ? $"{leftOut[0]:N0}" : $"{leftOut[0]:N0} to {leftOut[^1]:N0}";
            double median = (kept[(kept.Count - 1) / 2] + kept[kept.Count / 2]) / 2.0;
            return $"Left out {leftOut.Count} {(leftOut.Count == 1 ? "blank" : "blanks")} with {groups} protein groups " +
                   $"(the {kept.Count} used have a median of {median:#,0.#}). Check {(leftOut.Count == 1 ? "it" : "them")} in the plot before applying.";
        }

        private void UseAllBlanksButton_Click(object sender, RoutedEventArgs e)
        {
            _draft.LeftOutRuns.Clear();
            NcSuggestText.Visibility = Visibility.Collapsed;
            RefreshNegativeControls();
        }

        private async void ApplyNegativeControlsButton_Click(object sender, RoutedEventArgs e) =>
            await ApplyNegativeControlsAsync();

        /// <summary>
        /// Saves the negative controls being edited and asks the host to rebuild the analyses. False when there was
        /// nothing valid to apply or the save failed.
        /// </summary>
        public async Task<bool> ApplyNegativeControlsAsync()
        {
            if (string.IsNullOrEmpty(_databasePath))
                return false;
            if (!_numbersValid)
            {
                DetailTabs.SelectedItem = NegativeControlsTab;
                MessageBox.Show("Nothing was applied: a box with a red border in the Negative Controls tab does not hold a valid number. Correct it and apply again.",
                    "Negative Controls", MessageBoxButton.OK, MessageBoxImage.Warning);
                return false;
            }
            try
            {
                ApplyNegativeControlsButton.IsEnabled = false;
                // Blanks no longer in the data are not worth keeping; the conditions are kept as marked.
                var known = new HashSet<string>(_allRawFiles.Select(rf => rf.RawFileName), StringComparer.Ordinal);
                _draft.LeftOutRuns = _draft.LeftOutRuns.Where(known.Contains).Distinct(StringComparer.Ordinal).ToList();
                await _draft.SaveAsync(new ProjectDatabaseService(_databasePath));
                _savedSettings = _draft.Clone();
                // The host reprocesses and then reloads this tab, which shows what was applied.
                DiscardNegativeControlsButton.IsEnabled = false;
                NcStatusText.Text = "Saved. Reprocessing the analyses...";
                NcStatusText.Foreground = new SolidColorBrush(Color.FromRgb(0x47, 0x55, 0x69));
                NegativeControlsApplied?.Invoke(this, EventArgs.Empty);
                return true;
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Could not save the negative controls:\n\n{ex.Message}", "Negative Controls",
                    MessageBoxButton.OK, MessageBoxImage.Error);
                UpdateNegativeControlStatus(LoadedDataSource?.Invoke());
                return false;
            }
        }

        private void DiscardNegativeControlsButton_Click(object sender, RoutedEventArgs e) => DiscardNegativeControlChanges();

        /// <summary>Drops the changes not applied: the tab shows the saved negative controls again.</summary>
        public void DiscardNegativeControlChanges()
        {
            _draft = _savedSettings.Clone();
            NcSuggestText.Visibility = Visibility.Collapsed;
            if (ConditionsListBox.ItemsSource is IEnumerable<ConditionListItem> items)
            {
                foreach (var item in items)
                    item.IsNegativeControl = _draft.IsNegativeControl(item.Name);
                var selected = ConditionsListBox.SelectedItem;
                ConditionsListBox.Items.Refresh();
                ConditionsListBox.SelectedItem = selected;
            }
            RefreshNegativeControls();
            RefreshOverlapChart();
        }

        private void DetailTabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            // The event bubbles from the combo box and the grid inside the tabs; only a tab change counts.
            if (!ReferenceEquals(e.OriginalSource, DetailTabs))
                return;
            // The negative-control tabs hold more than the blast radius: give them at least half of the area.
            if (DetailTabs.SelectedItem != BlastRadiusTab && StatsSplitter.Visibility == Visibility.Visible
                && PlotRow.Height.IsStar && StatsRow.Height.IsStar && StatsRow.Height.Value < PlotRow.Height.Value)
            {
                PlotRow.Height = new GridLength(1, GridUnitType.Star);
                StatsRow.Height = new GridLength(1, GridUnitType.Star);
            }
            if (DetailTabs.SelectedItem == BlankProteinsTab && _blankProteinsStale)
                RefreshBlankProteins();
        }

        private void RefreshBlankProteins()
        {
            var data = LoadedDataSource?.Invoke();
            _blankProteinsStale = false;
            if (data == null || _plan == null || _plan.Scopes.Count == 0)
            {
                _blankProteins = new List<BlankProteinView>();
                BlankProteinsGrid.ItemsSource = _blankProteins;
                BlankProteinsSummaryText.Text = _draft.Conditions.Count == 0
                    ? "Mark a condition as a negative control to list the proteins of its blanks."
                    : "No blank run is selected.";
                return;
            }
            _blankProteins = BackgroundRemovalService.DescribeBlankProteins(data, _plan)
                .OrderByDescending(r => r.BlankFraction)
                .ThenByDescending(r => r.BlankLevel)
                .Select(r => new BlankProteinView { Row = r })
                .ToList();
            ApplyBlankProteinFilter();
        }

        private void ApplyBlankProteinFilter()
        {
            string filter = BlankProteinFilterBox.Text.Trim();
            var shown = filter.Length == 0
                ? _blankProteins
                : _blankProteins.Where(v => v.Protein.Contains(filter, StringComparison.OrdinalIgnoreCase)
                                            || v.Genes.Contains(filter, StringComparison.OrdinalIgnoreCase)).ToList();
            BlankProteinsGrid.ItemsSource = shown;
            int removed = _blankProteins.Count(v => v.Status == "Removed");
            int partly = _blankProteins.Count(v => v.Status == "Partly removed");
            BlankProteinsSummaryText.Text =
                $"{CountText.Of(_blankProteins.Count, "protein row")} in the selected blanks ({CountText.Of(_plan?.Scopes.Count ?? 0, "group of runs", "groups of runs")}); " +
                $"{removed:N0} removed, {partly:N0} partly removed with these settings" + (_draft.RemovalEnabled ? "" : " (if switched on)") +
                (filter.Length > 0 ? $"; {shown.Count:N0} shown" : "") + ".";
        }

        private void BlankProteinFilterBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (BlankProteinFilterWatermark != null)
                BlankProteinFilterWatermark.Visibility = BlankProteinFilterBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            if (!_blankProteinsStale)
                ApplyBlankProteinFilter();
        }

        private async void ExportBlankProteinsButton_Click(object sender, RoutedEventArgs e)
        {
            if (_blankProteinsStale)
                RefreshBlankProteins();
            if (_blankProteins.Count == 0)
            {
                MessageBox.Show("There are no blank proteins to export.", "Export", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            var dialog = new SaveFileDialog
            {
                Filter = "CSV file|*.csv",
                FileName = SearchEngines.SuggestedFileName("negative_control_proteins.csv", await SearchEngines.DescribeForExportAsync(_databasePath))
            };
            if (!FilePicker.Show(dialog, Window.GetWindow(this)))
                return;
            try
            {
                File.WriteAllText(dialog.FileName, BackgroundRemovalService.BlankProteinsCsv(_blankProteins.Select(v => v.Row)),
                    new UTF8Encoding(false));
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Could not write the file:\n\n{ex.Message}", "Export", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        // ------------------------------------------------------------------------------------------------------------
        // Cascade delete
        // ------------------------------------------------------------------------------------------------------------

        /// <summary>
        /// Takes the hold of the window that hosts the browser for an operation that changes project data across awaits:
        /// while it is held no project can be opened, closed or reloaded, so the operation ends on the project it began
        /// on. Disposing it releases the window. Set by that window; null for a browser on its own.
        /// </summary>
        public Func<IDisposable>? HoldProjectForChange { get; set; }

        // Run once the backup of a condition delete has ended, before the delete itself; tests only.
        private Func<Task>? _afterDeleteBackupForTest;

        private async void DeleteConditionButton_Click(object sender, RoutedEventArgs e)
        {
            if (ConditionsListBox.SelectedItem is not ConditionListItem selected)
                return;

            try
            {
                await DeleteConditionAsync(selected.Name, ConfirmConditionDelete);
            }
            catch (Exception ex)
            {
                MessageBox.Show(
                    $"Unexpected error while deleting condition:\n\n{ex.Message}",
                    "Delete Error",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
                DeleteConditionButton.IsEnabled = true;
            }
        }

        /// <summary>
        /// Asks the user to confirm a condition delete, showing the project it is deleted from, what goes and where the
        /// backup will be.
        /// </summary>
        private bool ConfirmConditionDelete(string condition, string projectDbPath, ConditionStats stats, string backupPath, long projectSize)
        {
            var dialog = new DeleteConditionConfirmationDialog(condition, projectDbPath, stats, backupPath, projectSize)
            {
                Owner = Window.GetWindow(this)
            };
            return dialog.ShowDialog() == true && dialog.Confirmed;
        }

        /// <summary>
        /// Deletes <paramref name="condition"/> with everything that hangs on it, from the project the browser shows when
        /// this starts, after a backup of that same project. The database, its service and its path are taken once, here,
        /// and every step uses them: the backup can take minutes, and the browser may be bound to another project by the
        /// time it ends, which must neither lose the condition nor have it deleted without a backup. From here to the end
        /// of the delete, the confirmation included, the hosting window is held (<see cref="HoldProjectForChange"/>), so
        /// no project can be opened or closed meanwhile. The view is refreshed and <see cref="ConditionDeleted"/> raised
        /// only while the browser still shows that project. <paramref name="confirm"/> receives the condition, the
        /// project's database path, its counts, the backup folder and the project's size, and returns whether to go on.
        /// </summary>
        public async Task DeleteConditionAsync(string condition, Func<string, string, ConditionStats, string, long, bool> confirm)
        {
            var parquet = _parquetService;
            string databasePath = _databasePath;
            if (parquet == null || string.IsNullOrEmpty(databasePath))
                return;

            // Held from the start: sizing the project for the confirmation yields too, and the project must not
            // change before the user has confirmed which one loses the condition.
            using var hold = HoldProjectForChange?.Invoke();

            // Re-fetch stats fresh so the dialog never shows stale numbers.
            var stats = await parquet.GetConditionStatsAsync(condition);
            if (stats.RawFileCount == 0)
            {
                MessageBox.Show(
                    $"No runs are currently labeled '{condition}'. Nothing to delete.",
                    "Nothing To Delete",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
                if (Shows(databasePath))
                    await PopulateConditionsListAsync();
                return;
            }

            var backupService = new ProjectBackupService();
            string reason = $"before-delete-{condition}";
            // Build the backup path ONCE so the dialog and the actual backup folder match exactly.
            string backupPath = backupService.BuildBackupPath(databasePath, reason);
            long projectSize = await backupService.EstimateProjectSizeAsync(databasePath);

            if (!confirm(condition, databasePath, stats, backupPath, projectSize))
                return;

            // 1 and 2. The backup, then the cascade delete in a transaction, in the project that was backed up.
            DeleteConditionButton.IsEnabled = false;
            DeleteConditionResult deleteResult = new();
            string? backedUpTo = await BackedUpDelete.RunAsync(databasePath, backupPath,
                async () => deleteResult = await parquet.DeleteConditionCascadeAsync(condition), _afterDeleteBackupForTest);
            if (backedUpTo == null)
            {
                DeleteConditionButton.IsEnabled = true;
                return;
            }

            // 3. A deleted negative control is no longer one in that project: its reload must not look for its blanks.
            var projectDatabase = new ProjectDatabaseService(databasePath);
            var stored = await ReadSavedSettingsAsync(databasePath);   // unreadable ones stay as they are
            if (stored.IsNegativeControl(condition))
            {
                stored.Conditions.RemoveAll(c => string.Equals(c, condition, StringComparison.Ordinal));
                await stored.SaveAsync(projectDatabase);
            }

            bool shown = Shows(databasePath);
            if (shown)
            {
                // 4. Refresh local UI.
                _savedSettings.Conditions.RemoveAll(c => string.Equals(c, condition, StringComparison.Ordinal));
                _draft.Conditions.RemoveAll(c => string.Equals(c, condition, StringComparison.Ordinal));
                await PopulateConditionsListAsync();
                ResetDetailsPane();
            }

            // 5. Show summary BEFORE bubbling the event so the user sees confirmation
            //    before the parent's reload spinner takes over the screen.
            MessageBox.Show(
                $"Condition '{condition}' was deleted from the project at:\n{databasePath}\n\n" +
                $"Removed:\n" +
                $"  Runs: {deleteResult.DeletedRawFiles:N0}\n" +
                $"  Protein quant rows: {deleteResult.DeletedProteinQuantRows:N0}\n" +
                $"  Cell type classifications: {deleteResult.DeletedClassifications:N0}\n" +
                $"  Run exclusions: {deleteResult.DeletedExclusions:N0}\n" +
                $"  Orphan imports: {deleteResult.DeletedOrphanImports:N0}\n\n" +
                $"Backup saved to:\n{backedUpTo}",
                "Delete Complete",
                MessageBoxButton.OK,
                MessageBoxImage.Information);

            // 6. Tell parents to refresh their own dependent state (plate browser, analysis tabs), when they still show
            //    the project the condition was deleted from.
            if (shown)
                ConditionDeleted?.Invoke(this, new ConditionDeletedEventArgs
                {
                    Condition = condition,
                    DeleteResult = deleteResult,
                    BackupPath = backedUpTo
                });
        }

        /// <summary>Whether the browser is bound to the project at <paramref name="databasePath"/> now.</summary>
        private bool Shows(string databasePath) =>
            _parquetService != null && string.Equals(_databasePath, databasePath, StringComparison.OrdinalIgnoreCase);
    }
}
