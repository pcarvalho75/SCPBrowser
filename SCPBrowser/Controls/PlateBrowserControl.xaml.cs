// PlateBrowserControl.xaml.cs
// Child control for browsing plate data and raw files
// Location: SCPBrowser/Controls/PlateBrowserControl.xaml.cs

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using SCPBrowser.Models;
using SCPBrowser.Services;

namespace SCPBrowser
{
    public partial class PlateBrowserControl : UserControl
    {
        private PlateService _plateService;
        private ParquetDataService _parquetService;
        private System.Collections.Generic.List<PlateInfo> _plates;
        private List<RawFileInfo> _allRawFiles = new();

        /// <summary>Every run the Plate Data tab lists (the project's registered runs), as last loaded.</summary>
        internal IReadOnlyList<RawFileInfo> ListedRuns => _allRawFiles;

        /// <summary>The plates the tab lists, as last loaded (empty before the first load).</summary>
        internal IReadOnlyList<PlateInfo> ListedPlates => (IReadOnlyList<PlateInfo>?)_plates ?? Array.Empty<PlateInfo>();

        // A dot clicked on the plot names a run; it is selected in the grid once its plate's runs are bound.
        private string? _pendingRunSelection;

        // Column headers plus two rows of the raw-file grid: what it keeps when the window is short.
        private const double RawFilesGridMinimum = 104;

        // The plot/grid split while a plate is selected, kept when the user drags the splitter.
        private GridLength _plotShare = new(2, GridUnitType.Star);
        private GridLength _gridShare = new(1, GridUnitType.Star);

        /// <summary>
        /// The data as loaded for analysis. Set by the host; the database stores only per-run counts, which cannot be
        /// combined into a plate's distinct proteins and peptides.
        /// </summary>
        public Func<ProteomicsData?>? LoadedDataSource { get; set; }

        /// <summary>
        /// What the applied negative controls did (null when none apply). Set by the host. The plot can switch to the
        /// counts after removal and the grid adds them next to the original columns; the plate summary stays as loaded.
        /// </summary>
        public Func<BackgroundRemovalResult?>? AppliedRemovalSource { get; set; }

        private string? _databasePath;

        /// <summary>Plate colors by plate id for the box plot (PlateFilterControl's, the single source).</summary>
        public Func<IReadOnlyDictionary<int, Color>?>? PlateColorSource
        {
            get => IdentificationsPlot.PlateColorSource;
            set => IdentificationsPlot.PlateColorSource = value;
        }

        public PlateBrowserControl()
        {
            InitializeComponent();
            IdentificationsPlot.CategoryClicked += IdentificationsPlot_CategoryClicked;
            IdentificationsPlot.RunClicked += IdentificationsPlot_RunClicked;
            IdentificationsPlot.BarClicked += (s, e) => ShowRunProteins(e.RunName, e.RemovedPart);
            ScrollingPaneLayout.Attach(RightPaneScroller, RightPane, RequiredRightPaneHeight);
        }

        /// <summary>Forgets the open project: its plates, runs, counts and plot, so nothing of it is shown under the next one.</summary>
        public void ResetForProjectSwitch()
        {
            _databasePath = null;
            _pendingRunSelection = null;
            _plates = new List<PlateInfo>();
            _allRawFiles = new List<RawFileInfo>();
            PlateListBox.ItemsSource = null;   // no plate selected: the header, grid and summary go with it
            TotalPlatesText.Text = TotalRawFilesText.Text = TotalConditionsText.Text = "0";
            ImportsList.ItemsSource = null;
            ImportsArea.Visibility = Visibility.Collapsed;
            IdentificationsPlot.SetNegativeControls(null, rebuild: false);
            IdentificationsPlot.SetData(_allRawFiles, _plates, null, new HashSet<string>());
        }

        /// <summary>
        /// Loads plate data from the database and populates the UI
        /// </summary>
        public async Task LoadDataAsync(string databasePath)
        {
            try
            {


                // Initialize services with the database path
                _databasePath = databasePath;
                _plateService = new PlateService(databasePath);
                _parquetService = new ParquetDataService(databasePath);

                // Load plates
                _plates = await _plateService.GetPlatesAsync();

                // Populate the UI
                await PopulatePlateUIAsync();


            }
            catch (Exception)
            {

                throw; // Let the parent handle the error display
            }
        }

        private async Task PopulatePlateUIAsync()
        {
            // Update summary statistics
            TotalPlatesText.Text = _plates.Count.ToString("N0");

            // Get all raw files to calculate totals using ParquetDataService
            var allRawFiles = await _parquetService.GetRawFilesAsync();
            TotalRawFilesText.Text = allRawFiles.Count.ToString("N0");

            // Count unique biological conditions
            var uniqueConditions = allRawFiles
                .Where(rf => !string.IsNullOrEmpty(rf.BiologicalCondition))
                .Select(rf => rf.BiologicalCondition)
                .Distinct()
                .Count();
            TotalConditionsText.Text = uniqueConditions.ToString("N0");

            var imports = await _parquetService.DescribeImportsAsync(LoadedDataSource?.Invoke());
            ImportsList.ItemsSource = imports.Select(import => new ImportItem(import.ImportId, import.Text)).ToList();
            ImportsArea.Visibility = imports.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

            // Each plate's count is its runs in raw_files. The plate record's own count is of the report files
            // imported under it, and a report whose runs were assigned to two plates belongs to only one of them.
            var runsPerPlate = allRawFiles
                .Where(rf => rf.PlateId.HasValue)
                .GroupBy(rf => rf.PlateId!.Value)
                .ToDictionary(g => g.Key, g => g.Count());
            foreach (var plate in _plates)
                plate.FileCount = runsPerPlate.TryGetValue(plate.PlateId, out int runs) ? runs : 0;

            // Populate plate list
            PlateListBox.ItemsSource = _plates;

            // Identifications per run of every plate, from the data as loaded for the Explorer
            _allRawFiles = allRawFiles;
            IdentificationsPlot.SetNegativeControls(AppliedOverlay(), rebuild: false);
            IdentificationsPlot.SetData(allRawFiles, _plates, LoadedDataSource?.Invoke(), await GetExcludedRunNamesAsync());
            IdentificationsPlot.HighlightedKey = (PlateListBox.SelectedItem as PlateInfo)?.PlateId.ToString(CultureInfo.InvariantCulture);
        }

        /// <summary>One import in the list above the plates: its id and the line that describes it.</summary>
        public sealed record ImportItem(int ImportId, string Text);

        /// <summary>
        /// Takes the hold of the window that hosts the browser while an import is deleted, as
        /// <see cref="ConditionsBrowserControl.HoldProjectForChange"/> does for a condition. Set by that window.
        /// </summary>
        public Func<IDisposable>? HoldProjectForChange { get; set; }

        /// <summary>Raised once an import has been deleted from the project shown, so the host reads the project again.</summary>
        public event EventHandler? ImportDeleted;

        // Run once the backup of an import delete has ended, before the delete itself; tests only.
        private Func<Task>? _afterDeleteBackupForTest;

        // The backup yields the screen while the button stays enabled, so a second click must not start another delete.
        private int _importDeleteRunning;

        private async void DeleteImport_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not FrameworkElement { DataContext: ImportItem import })
                return;
            try
            {
                await DeleteImportAsync(import.ImportId, question => MessageBox.Show(question, "Delete Import",
                    MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes);
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Unexpected error while deleting the import:\n\n{ex.Message}", "Delete Error",
                    MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        /// <summary>
        /// Deletes an import with everything the project stores for its runs, and its file, after a backup of the whole
        /// project and only when <paramref name="confirm"/>, given the question, says so. As for a condition
        /// (<see cref="ConditionsBrowserControl.DeleteConditionAsync"/>), every step stays on the project the browser shows
        /// when this starts, and the hosting window is held from before the question to the end of the delete. A second
        /// call while one is running is refused before it asks or backs the project up.
        /// </summary>
        public async Task DeleteImportAsync(int importId, Func<string, bool> confirm)
        {
            if (Interlocked.CompareExchange(ref _importDeleteRunning, 1, 0) != 0)
            {
                MessageBox.Show("A delete of an import is already running. Wait for it to finish.",
                    "Delete Import", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            try
            {
                var parquet = _parquetService;
                string? databasePath = _databasePath;
                if (parquet == null || string.IsNullOrEmpty(databasePath))
                    return;
                bool Shown() => string.Equals(_databasePath, databasePath, StringComparison.OrdinalIgnoreCase);

                using (HoldProjectForChange?.Invoke())
                {
                    var contents = await parquet.GetImportContentsAsync(importId);
                    if (contents == null)
                    {
                        MessageBox.Show("This import is no longer in the project: it was replaced or deleted in another window.",
                            "Delete Import", MessageBoxButton.OK, MessageBoxImage.Information);
                        if (Shown())
                            await ReloadKeepingSelectionAsync();
                        return;
                    }
                    var backups = new ProjectBackupService();
                    string backupPath = backups.BuildBackupPath(databasePath, $"before-delete-import-{contents.FileName}");
                    long size = await backups.EstimateProjectSizeAsync(databasePath);
                    if (!confirm(DeleteImportQuestion(contents, databasePath, backupPath, size)))
                        return;

                    bool fileErased = true;
                    string imports = Path.Combine(Path.GetDirectoryName(databasePath) ?? "", "imports");
                    string? backedUpTo = await BackedUpDelete.RunAsync(databasePath, backupPath,
                        async () => fileErased = await parquet.DeleteImportAsync(importId, imports), _afterDeleteBackupForTest);
                    if (backedUpTo == null)
                        return;
                    if (Shown())
                        await ReloadKeepingSelectionAsync();
                    MessageBox.Show(
                        $"The import '{contents.FileName}' and its {contents.Runs:N0} {(contents.Runs == 1 ? "run were" : "runs were")} deleted from the project at:\n{databasePath}\n\n" +
                        (fileErased ? "" : $"Its file could not be erased. It no longer belongs to the project and can be deleted by hand from:\n{imports}\n\n") +
                        $"Backup saved to:\n{backedUpTo}",
                        "Delete Complete", MessageBoxButton.OK, MessageBoxImage.Information);
                }
                if (Shown())
                    ImportDeleted?.Invoke(this, EventArgs.Empty);
            }
            finally
            {
                Interlocked.Exchange(ref _importDeleteRunning, 0);
            }
        }

        /// <summary>The question before an import is deleted: which one, from which project, what goes, what stays, and the backup.</summary>
        internal static string DeleteImportQuestion(ImportContents import, string databasePath, string backupPath, long projectSize)
        {
            static string Count(int count, string one, string many) => $"{count:N0} {(count == 1 ? one : many)}";
            var goes = new List<string>
            {
                Count(import.Runs, "run", "runs") + $" with {Count(import.Quantities, "stored protein value", "stored protein values")}",
            };
            if (import.Labels > 0) goes.Add(Count(import.Labels, "cell-type label", "cell-type labels"));
            if (import.Exclusions > 0) goes.Add(Count(import.Exclusions, "run exclusion", "run exclusions"));
            goes.Add("its file in the project's imports folder");
            var notes = new List<string>();
            if (import.ConditionsLeftEmpty.Count > 0)
                notes.Add($"No other run has the condition{(import.ConditionsLeftEmpty.Count == 1 ? "" : "s")} {string.Join(", ", import.ConditionsLeftEmpty)}.");
            if (import.LinkedCells > 0)
                notes.Add($"{Count(import.LinkedCells, "cellenONE cell stays and loses its link to a run", "cellenONE cells stay and lose their links to the runs")}.");
            notes.Add("The plates stay.");
            string folder = Path.GetFileName(Path.GetDirectoryName(databasePath) ?? "");
            return $"Delete the import '{import.FileName}' from the project '{folder}'?\n{databasePath}\n\n" +
                   $"This removes:\n{string.Join("\n", goes.Select(line => "    " + line))}\n\n{string.Join(" ", notes)}\n\n" +
                   $"The whole project is backed up first{(projectSize > 0 ? $" (about {Math.Max(1, projectSize / (1024 * 1024)):N0} MB)" : "")}, to:\n{backupPath}";
        }

        /// <summary>
        /// What the plate's distinct protein and peptide counts include: the data as loaded with the reader's
        /// identification filter, every run of the plate, before the plate bar and the Explorer's cutoffs.
        /// </summary>
        public static (string Proteins, string Peptides) DistinctCountTooltips(ProteomicsData? loadedData)
        {
            if (loadedData == null)
                return ("n/a until the project data is loaded.", "n/a until the project data is loaded.");
            string cohort = $"in the data as loaded ({loadedData.DescribeIdentifications()}), over every run of this plate; "
                          + "the plate bar and the Explorer's cutoffs do not apply here.";
            string proteins = $"Protein groups identified in at least one of this plate's runs, each counted once, {cohort}";
            string peptides = loadedData.IsGeneMatrix
                ? "n/a: a gene matrix has no peptides."
                : $"Peptide sequences identified in at least one of this plate's runs, each counted once, {cohort}";
            return (proteins, peptides);
        }

        /// <summary>The proteins of one run as the analyses see them (the applied negative controls, if any).</summary>
        private void ShowRunProteins(string run, bool removedPart) => CreateRunProteinsWindow(run, removedPart)?.Show();

        /// <summary>
        /// The window listing one run's proteins as the analyses see them, not shown yet. It stays current while the
        /// loaded data and the applied removal are the ones it was made from; a new removal applied, new data or a closed
        /// project make it out of date. Null when no data is loaded.
        /// </summary>
        public RunProteinsWindow? CreateRunProteinsWindow(string run, bool removedPart)
        {
            var data = LoadedDataSource?.Invoke();
            if (data == null)
                return null;
            var applied = AppliedRemovalSource?.Invoke();
            var plan = applied?.Plan ?? BackgroundRemovalService.BuildPlan(data, new NegativeControlSettings(), null, null);
            string note = applied == null ? "No negative control is applied."
                : applied.Plan.Settings.RemovesBackground ? "As applied to the analyses." : "Background removal is not switched on.";
            note = ProteinValues.WithIntensity(note, data);
            return new RunProteinsWindow(run, BackgroundRemovalService.DescribeRun(data, plan, run), removedPart, note,
                stillCurrent: () => ReferenceEquals(LoadedDataSource?.Invoke(), data) && ReferenceEquals(AppliedRemovalSource?.Invoke(), applied))
            {
                Owner = Window.GetWindow(this),
                SearchEnginesSource = () => SearchEngines.DescribeForExportAsync(_databasePath),
            };
        }

        /// <summary>The applied negative controls as the plot shows them: blanks, blanks left out, and counts after removal.</summary>
        private NegativeControlOverlay? AppliedOverlay()
        {
            var applied = AppliedRemovalSource?.Invoke();
            if (applied == null || applied.Plan.BlankRuns.Count == 0)
                return null;
            var plan = applied.Plan;
            return new NegativeControlOverlay
            {
                BlankRuns = plan.BlankRuns,
                LeftOutBlanks = new HashSet<string>(plan.BlankRuns.Where(r => !plan.SelectedBlanks.Contains(r)), StringComparer.Ordinal),
                Removal = plan.Settings.RemovesBackground && plan.SelectedBlanks.Count > 0 ? applied.Runs : null
            };
        }

        /// <summary>
        /// Reloads the plates and their runs, keeping the selected plate: after the negative controls were applied the
        /// counts after removal changed.
        /// </summary>
        public async Task ReloadKeepingSelectionAsync()
        {
            if (string.IsNullOrEmpty(_databasePath))
                return;
            int? selected = (PlateListBox.SelectedItem as PlateInfo)?.PlateId;
            await LoadDataAsync(_databasePath);
            if (selected.HasValue)
                PlateListBox.SelectedItem = _plates.FirstOrDefault(p => p.PlateId == selected.Value);
        }

        /// <summary>Raised with a sentence for the user when the tab shows less than it should, such as after a failed read.</summary>
        public event EventHandler<string>? ProblemFound;

        /// <summary>The excluded runs (excluded_runs); empty, and said (<see cref="ProblemFound"/>), if the table cannot be read.</summary>
        private async Task<HashSet<string>> GetExcludedRunNamesAsync()
        {
            try
            {
                return await _parquetService.GetExcludedRunNamesAsync();
            }
            catch (Exception ex)
            {
                ProblemFound?.Invoke(this, $"The runs excluded from the analyses could not be read ({ex.Message.TrimEnd('.')}): the plot of the Plate Data tab counts them as included.");
                return new HashSet<string>();
            }
        }

        private void IdentificationsPlot_CategoryClicked(object? sender, string plateKey)
        {
            var plate = _plates?.FirstOrDefault(p => p.PlateId.ToString(CultureInfo.InvariantCulture) == plateKey);
            if (plate == null)
                return;
            PlateListBox.SelectedItem = plate;
            PlateListBox.ScrollIntoView(plate);
        }

        private void IdentificationsPlot_RunClicked(object? sender, string runName)
        {
            var run = _allRawFiles.FirstOrDefault(rf => rf.RawFileName == runName);
            var plate = run?.PlateId is int plateId ? _plates?.FirstOrDefault(p => p.PlateId == plateId) : null;
            if (plate == null)
                return;

            if (ReferenceEquals(PlateListBox.SelectedItem, plate))
            {
                SelectRunInGrid(runName);
                return;
            }
            _pendingRunSelection = runName;
            PlateListBox.SelectedItem = plate;
            PlateListBox.ScrollIntoView(plate);
        }

        /// <summary>
        /// Height the right pane needs: the plate header, the plot at its minimum plot area, and, while a plate is
        /// selected, the raw-file grid at two rows and the summary bar. Also keeps the plot row's minimum at the
        /// plot's, so the grid gives up its room first.
        /// </summary>
        private double RequiredRightPaneHeight()
        {
            double plot = IdentificationsPlot.MinimumHeight() + IdentificationsPlot.Margin.Top + IdentificationsPlot.Margin.Bottom;
            if (Math.Abs(PlotRow.MinHeight - plot) > 0.5)
                PlotRow.MinHeight = plot;
            double required = ScrollingPaneLayout.OuterHeight(PlateHeaderBorder) + plot
                + ScrollingPaneLayout.OuterHeight(SelectedPlateStatsPanel);
            if (PlotGridSplitter.Visibility == Visibility.Visible)
                required += ScrollingPaneLayout.OuterHeight(PlotGridSplitter) + RawFilesRow.MinHeight;
            return required;
        }

        /// <summary>
        /// The raw-file grid takes room under the plot only while a plate is selected (it is empty otherwise); the plot
        /// has the whole area until then. A split the user dragged is restored the next time a plate is selected.
        /// </summary>
        private void ShowGridArea(bool show)
        {
            bool shown = PlotGridSplitter.Visibility == Visibility.Visible;
            if (show == shown)
                return;
            if (show)
            {
                PlotRow.Height = _plotShare;
                RawFilesRow.Height = _gridShare;
                RawFilesRow.MinHeight = RawFilesGridMinimum;
                PlotGridSplitter.Visibility = Visibility.Visible;
            }
            else
            {
                if (PlotRow.Height.IsStar && RawFilesRow.Height.IsStar && RawFilesRow.Height.Value > 0)
                    (_plotShare, _gridShare) = (PlotRow.Height, RawFilesRow.Height);
                RawFilesRow.MinHeight = 0;
                RawFilesRow.Height = new GridLength(0);
                PlotRow.Height = new GridLength(1, GridUnitType.Star);
                PlotGridSplitter.Visibility = Visibility.Collapsed;
            }
        }

        private void SelectRunInGrid(string runName)
        {
            if (RawFilesGrid.ItemsSource is not IEnumerable<RawFileInfo> rows)
                return;
            var row = rows.FirstOrDefault(rf => rf.RawFileName == runName);
            if (row == null)
                return;
            RawFilesGrid.SelectedItem = row;
            RawFilesGrid.ScrollIntoView(row);
        }

        private async void PlateListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (PlateListBox.SelectedItem is PlateInfo selectedPlate)
            {
                IdentificationsPlot.HighlightedKey = selectedPlate.PlateId.ToString(CultureInfo.InvariantCulture);
                ShowGridArea(true);
                // Nothing of the plate shown before stays under this one's name while its runs are read.
                RawFilesGrid.ItemsSource = null;
                SelectedPlateRawFilesText.Text = SelectedPlateProteinsText.Text = SelectedPlatePeptidesText.Text = SelectedPlateTICText.Text = "\u2026";
                try
                {
                    await ShowPlateRawFilesAsync(selectedPlate);
                }
                catch (Exception ex)
                {
                    ProblemFound?.Invoke(this, $"The runs of plate {selectedPlate.PlateName} could not be read ({ex.Message.TrimEnd('.')}). Select it again to retry.");
                }
            }
            else
            {
                // Back to the pane as it is before any plate is chosen, so no stale summary takes the plot's room.
                IdentificationsPlot.HighlightedKey = null;
                RawFilesHeaderText.Text = "Select a plate to view raw files";
                PlateDetailsText.Visibility = Visibility.Collapsed;
                RawFilesGrid.ItemsSource = null;
                SelectedPlateStatsPanel.Visibility = Visibility.Collapsed;
                ShowGridArea(false);
            }
        }

        private async Task ShowPlateRawFilesAsync(PlateInfo plate)
        {
            // Update header
            RawFilesHeaderText.Text = $"Plate: {plate.PlateName}";

            // Show plate details
            var detailsParts = new System.Collections.Generic.List<string>();
            if (!string.IsNullOrEmpty(plate.RunDate))
                detailsParts.Add($"Run Date: {plate.RunDate}");
            if (!string.IsNullOrEmpty(plate.InstrumentName))
                detailsParts.Add($"Instrument: {plate.InstrumentName}");
            if (!string.IsNullOrEmpty(plate.OperatorName))
                detailsParts.Add($"Operator: {plate.OperatorName}");
            if (!string.IsNullOrEmpty(plate.Description))
                detailsParts.Add($"Description: {plate.Description}");

            if (detailsParts.Count > 0)
            {
                PlateDetailsText.Text = string.Join(" • ", detailsParts);
                PlateDetailsText.Visibility = Visibility.Visible;
            }
            else
            {
                PlateDetailsText.Visibility = Visibility.Collapsed;
            }

            // Get raw files for this plate using ParquetDataService
            var rawFiles = await _parquetService.GetRawFilesAsync(plateId: plate.PlateId);

            // Another plate may have been selected while these runs were read; its grid must not be overwritten.
            if (!ReferenceEquals(PlateListBox.SelectedItem, plate))
                return;

            // The counts of the data as loaded, which every other view shows; a run it does not hold is marked below.
            var loadedData = LoadedDataSource?.Invoke();
            var asStored = loadedData == null ? new HashSet<string>() : RegisteredRuns.TakeLoadedCounts(rawFiles, loadedData);

            // The applied negative controls: each run's counts after removal, and the blanks left out of the analyses.
            var applied = AppliedRemovalSource?.Invoke();
            bool removing = applied != null && applied.Plan.Settings.RemovesBackground && applied.Plan.SelectedBlanks.Count > 0;
            foreach (var rf in rawFiles)
            {
                rf.ProteinsAfterRemoval = removing && applied!.Runs.TryGetValue(rf.RawFileName, out var kept) ? kept.KeptProteins : null;
                rf.PeptidesAfterRemoval = removing && applied!.Runs.TryGetValue(rf.RawFileName, out var keptQ) ? keptQ.KeptPeptides : null;
                rf.AnalysisNote = asStored.Contains(rf.RawFileName) ? "Not loaded, counts of the import"
                    : applied == null || !applied.Plan.BlankRuns.Contains(rf.RawFileName) ? string.Empty
                    : applied.ExcludedBlankRuns.Contains(rf.RawFileName) ? "Blank, left out"
                    : applied.Plan.SelectedBlanks.Contains(rf.RawFileName) ? "Blank" : "Blank, not in the estimate";
            }
            ProteinsAfterRemovalColumn.Visibility = removing ? Visibility.Visible : Visibility.Collapsed;
            PeptidesAfterRemovalColumn.Visibility = removing ? Visibility.Visible : Visibility.Collapsed;
            AnalysisNoteColumn.Visibility = (applied != null && applied.Plan.BlankRuns.Count > 0) || asStored.Count > 0
                ? Visibility.Visible : Visibility.Collapsed;

            bool geneMatrix = LoadedDataSource?.Invoke()?.IsGeneMatrix == true;
            SignalColumn.Header = SummedSignal.ColumnName(geneMatrix);
            SelectedPlateSignalLabel.Text = SummedSignal.Name(geneMatrix) + ": ";

            // Bind to DataGrid
            RawFilesGrid.ItemsSource = rawFiles;
            if (_pendingRunSelection != null)
            {
                SelectRunInGrid(_pendingRunSelection);
                _pendingRunSelection = null;
            }

            // Calculate and show statistics
            if (rawFiles.Count > 0)
            {
                // A protein or peptide identified in several runs is still one protein or peptide, so the plate's
                // totals are distinct counts across its runs. Summing the per-run counts in the grid counts each one
                // once for every run that saw it.
                var runNames = rawFiles.Select(rf => rf.RawFileName).ToList();
                var (distinctProteins, distinctPeptides) = loadedData == null
                    ? (null, null)
                    : await Task.Run(() => loadedData.CountDistinctAcrossRuns(runNames));

                // Another plate may have been selected while counting; its summary must not be overwritten.
                if (!ReferenceEquals(PlateListBox.SelectedItem, plate))
                    return;

                SelectedPlateRawFilesText.Text = rawFiles.Count.ToString("N0");
                SelectedPlateProteinsText.Text = distinctProteins?.ToString("N0") ?? "n/a";
                SelectedPlatePeptidesText.Text = distinctPeptides?.ToString("N0") ?? "n/a";
                (SelectedPlateProteinsLabel.ToolTip, SelectedPlatePeptidesLabel.ToolTip) = DistinctCountTooltips(loadedData);
                SelectedPlateTICText.Text = rawFiles.Sum(rf => rf.TotalIonCurrent).ToString("N0");
                SelectedPlateStatsPanel.Visibility = Visibility.Visible;
            }
            else
            {
                SelectedPlateStatsPanel.Visibility = Visibility.Collapsed;
            }


        }
    }
}