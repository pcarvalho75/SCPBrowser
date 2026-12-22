// ExportPLPControl.xaml.cs
// Code-behind for the PLP export control.
// Location: SCPBrowser/Controls/ExportPLPControl.xaml.cs

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using SCPBrowser.Services;

namespace SCPBrowser
{
    /// <summary>
    /// View model for class breakdown items in the summary.
    /// </summary>
    public class ClassBreakdownItem
    {
        public string Label { get; set; }
        public int Count { get; set; }
        public string CountText => $"{Count} {Services.CountText.Noun(Count, "run")}";
        public double BarWidth { get; set; }
    }

    /// <summary>
    /// What the export panel is built from: the data the analyses use now and what goes with it, read by the window from
    /// the open project (see <see cref="ExportPLPControl.FollowSession"/>).
    /// </summary>
    public sealed record ExportPanelContent(
        ProteomicsData Data,
        HashSet<string> ExcludedRunNames,
        Dictionary<string, CellTypePredictionResult> CellTypePredictions,
        Dictionary<string, int> RawFileToPlateId,
        Dictionary<int, string> PlateIdToName,
        Dictionary<string, FastaParserService.ProteinAnnotation> FastaAnnotations,
        HashSet<string> CheckedBioConditions,
        HashSet<string> CheckedCellTypes,
        HashSet<string> CheckedPlates,
        List<string> SelectedRunNames,
        Dictionary<string, string> KMeansLabels,
        BackgroundRemovalResult BackgroundRemoval,
        Models.AnalysisCohort? Cohort,
        ConfidenceThresholds? Thresholds = null,
        AnalysisOutcome? Outcome = null,
        ProteinCutoffs? Cutoffs = null);

    /// <summary>The protein-count cutoffs the filter pass used: the fewest and the most protein groups a run may have.</summary>
    public sealed record ProteinCutoffs(int Minimum, int Maximum)
    {
        /// <summary>The upper cutoff as the report writes it: the number, or that there is none.</summary>
        public string MaximumText => Maximum >= DataFilterService.NoUpperProteinCutoff ? "none" : Maximum.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// What actually ran, beside what is set: the imports the project records that the last load did not find (none of
    /// their runs is in any number), and the UMAP engine the Explorer's last layout ran on, with the warning when it is not
    /// the engine the settings ask for. A null member is not known.
    /// </summary>
    public sealed record AnalysisOutcome(
        IReadOnlyCollection<string>? MissingImports,
        string? UmapEngineUsed,
        string? UmapEngineWarning);

    public partial class ExportPLPControl : UserControl
    {
        // Data references set by MainWindow
        private ProteomicsData _data;
        private HashSet<string> _excludedRunNames;
        private Dictionary<string, CellTypePredictionResult> _cellTypePredictions;
        private Dictionary<string, int> _rawFileToPlateId;
        private Dictionary<int, string> _plateIdToName;

        /// <summary>The cohort settings the panel was opened with; the analysis report states them.</summary>
        internal Models.AnalysisCohort? Cohort { get; set; }

        /// <summary>
        /// The confidence thresholds that made the labels the panel was given, so that the report states the one that
        /// acted on them. Null when the caller gave none: the report then prints the saved share threshold, as before.
        /// </summary>
        internal ConfidenceThresholds? Thresholds { get; set; }

        /// <summary>The protein cutoffs that made the panel's data. Null when the caller gave none: the report then prints the saved ones.</summary>
        internal ProteinCutoffs? Cutoffs { get; set; }

        /// <summary>What the last load and the last UMAP layout actually did; the report states it. Null: not known.</summary>
        internal AnalysisOutcome? Outcome { get; set; }
        private Dictionary<string, FastaParserService.ProteinAnnotation> _fastaAnnotations;
        private HashSet<string> _checkedBioConditions;
        private HashSet<string> _checkedCellTypes;
        private HashSet<string> _checkedPlates;

        // Single source of truth from the Explorer scatter: the runs currently in the selection (filters + lasso,
        // minus manual exclusions). When non-null this supersedes the checkbox/exclusion re-derivation in
        // GetSelectedRuns so the lasso constrains the export. Null only if the Explorer hasn't rendered a selection.
        private List<string> _selectedRunNames;

        // Persisted k-means cluster labels (run name → "Cluster N"); enables the "K-means cluster" export label mode.
        private Dictionary<string, string> _kmeansLabels;

        private bool _isInitialized = false;

        // Merge map: source cell type → target cell type
        private Dictionary<string, string> _cellTypeMergeMap = new Dictionary<string, string>();

        public ExportPLPControl()
        {
            InitializeComponent();
            _sessionSync = new SessionViewSync(this,
                SessionChange.Data | SessionChange.Predictions | SessionChange.Selection | SessionChange.View, StartRebuild);
        }

        // The panel follows the open project's session: when the data, the labels or the Explorer's selection change, it
        // is built again from _content, at once if it is open, otherwise when it is next opened. Rebuilds run one at a
        // time; a change during one runs one more after it. _generation tells a rebuild started for a project that went.
        private readonly SessionViewSync _sessionSync;
        private Func<Task<ExportPanelContent>> _content;
        private Task<bool> _rebuild = Task.FromResult(false);
        private string? _contentError;   // why the content could not be read at the last build; null when it was read
        private bool _rebuildAgain;
        private int _generation;

        /// <summary>
        /// Follows <paramref name="session"/>: the panel is built from <paramref name="content"/> (null: no data), now if
        /// it is open, and again whenever the session's data, labels or selection change while it is open, or when it
        /// is next opened after such a change. A closed panel costs nothing.
        /// </summary>
        public void FollowSession(ProjectSession session, Func<Task<ExportPanelContent>> content)
        {
            StartBinding();
            _content = content;
            _sessionSync.Follow(session);
            _sessionSync.SyncIfShown();
        }

        /// <summary>True when the session followed changed since the panel was last built.</summary>
        public bool IsBehindSession => _sessionSync.IsBehind || IsRebuilding;

        /// <summary>Why the panel has no data to export, for a message: none is loaded, or it could not be read.</summary>
        public string NoDataReason => _contentError == null
            ? "No data loaded. Import omic data first."
            : $"The project's data for the export could not be read:\n\n{_contentError}\n\nNothing is missing from the project; try again.";

        /// <summary>True while the panel is being built again.</summary>
        public bool IsRebuilding => !_rebuild.IsCompleted;

        /// <summary>
        /// Builds the panel from the session's content now, behind or not (it also holds what the session does not
        /// count, such as k-means labels), and opens it if there is data. False when there is none.
        /// </summary>
        public async Task<bool> OpenAsync()
        {
            if (!await RebuildNowAsync())
                return false;
            Show();
            return true;
        }

        /// <summary>Builds the panel from the session's content now, behind or not, open or not. False when there is no data.</summary>
        public Task<bool> RebuildNowAsync()
        {
            if (_sessionSync.IsBehind)
                _sessionSync.Sync();   // rebuilds and records the versions it was built from
            else
                StartRebuild();
            return _rebuild;
        }

        /// <summary>
        /// Waits until the panel holds the session's current content: for a rebuild under way, or for one started now
        /// when the session changed since the last. An export calls this first, so it never writes the earlier content
        /// as if it were current. False when there is no data.
        /// </summary>
        public async Task<bool> WhenUpToDateAsync()
        {
            int generation = _generation;
            while (generation == _generation)
            {
                if (_sessionSync.IsBehind)
                    _sessionSync.Sync();
                var rebuild = _rebuild;
                bool hasData = await rebuild;
                if (generation != _generation)
                    return false;
                if (!_sessionSync.IsBehind && ReferenceEquals(rebuild, _rebuild))
                    return hasData && _isInitialized && _data != null;
            }
            return false;
        }

        private void StartBinding()
        {
            _generation++;
            _contentError = null;
            _rebuild = Task.FromResult(false);
            _rebuildAgain = false;
        }

        private (int Generation, Task<bool> Rebuild, long Data, long Predictions, long Selection, long View) ExportVersion()
        {
            var session = _sessionSync.Session;
            return (_generation, _rebuild, session?.DataVersion ?? 0, session?.PredictionsVersion ?? 0,
                session?.SelectionVersion ?? 0, session?.ViewVersion ?? 0);
        }

        private void RefuseChangedExport()
        {
            const string message = "The project changed while preparing the export. Open the export again to use the current data.";
            if (!IsBehindSession)
                UpdateSummary();
            StatusText.Text = message;
            MessageBox.Show(message, "Export", MessageBoxButton.OK, MessageBoxImage.Warning);
        }

        private void StartRebuild()
        {
            if (!_rebuild.IsCompleted)
            {
                _rebuildAgain = true;
                return;
            }
            _rebuild = RebuildAsync(_generation);
        }

        private async Task<bool> RebuildAsync(int generation)
        {
            bool hasData = false;
            do
            {
                _rebuildAgain = false;
                if (_content == null)
                    return false;
                ExportButton.IsEnabled = false;
                StatusText.Text = "Updating to the project's current data...";
                ExportPanelContent content;
                string? error = null;
                try
                {
                    content = await _content();
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[ExportPLPControl] rebuild: {ex}");
                    content = null;
                    error = ex.Message;
                }
                if (generation != _generation)
                    return false;   // the project went while its content was read
                _contentError = error;
                hasData = content != null;
                if (hasData)
                    Initialize(content);
                else
                {
                    // No data now: the summary of the earlier build does not stay on screen as if it were current.
                    _isInitialized = false;
                    _data = null;
                    TotalRunsText.Text = "0";
                    TotalProteinsText.Text = "0";
                    SkippedRunsText.Text = "0";
                    UpdateProteinValuesText(null);
                    ClassBreakdownList.ItemsSource = null;
                    NoClassesText.Visibility = Visibility.Visible;
                    ExportButton.IsEnabled = false;
                    StatusText.Text = NoDataReason;
                }
            }
            while (_rebuildAgain && generation == _generation);
            return hasData;
        }

        /// <summary>Takes <paramref name="content"/> as the panel's data, as <see cref="Initialize"/> does.</summary>
        private void Initialize(ExportPanelContent content)
        {
            Initialize(content.Data, content.ExcludedRunNames, content.CellTypePredictions, content.RawFileToPlateId,
                content.PlateIdToName, content.FastaAnnotations, content.CheckedBioConditions, content.CheckedCellTypes,
                content.CheckedPlates, content.SelectedRunNames, content.KMeansLabels, content.BackgroundRemoval);
            Cohort = content.Cohort;
            Cutoffs = content.Cutoffs;
            Thresholds = content.Thresholds;
            Outcome = content.Outcome;
        }

        private BackgroundRemovalResult _backgroundRemoval;
        private string _autoDescription = "SCPBrowser Export";

        /// <summary>
        /// Initializes the control with all required data from MainWindow.
        /// </summary>
        public void Initialize(
            ProteomicsData data,
            HashSet<string> excludedRunNames,
            Dictionary<string, CellTypePredictionResult> cellTypePredictions,
            Dictionary<string, int> rawFileToPlateId,
            Dictionary<int, string> plateIdToName,
            Dictionary<string, FastaParserService.ProteinAnnotation> fastaAnnotations,
            HashSet<string> checkedBioConditions = null,
            HashSet<string> checkedCellTypes = null,
            HashSet<string> checkedPlates = null,
            List<string> selectedRunNames = null,
            Dictionary<string, string> kmeansLabels = null,
            BackgroundRemovalResult backgroundRemoval = null)
        {
            _data = data;
            // Captured with the data, so the provenance written next to an export describes the removal that produced
            // that data, not whatever was applied later.
            _backgroundRemoval = backgroundRemoval;
            string note = backgroundRemoval?.ShortNote() ?? string.Empty;
            string description = DescriptionTextBox.Text ?? string.Empty;
            if (description == "SCPBrowser Export" || description == _autoDescription)
            {
                _autoDescription = note.Length > 0 ? "SCPBrowser Export (" + note + ")" : "SCPBrowser Export";
                DescriptionTextBox.Text = _autoDescription;
            }
            _excludedRunNames = excludedRunNames ?? new HashSet<string>();
            _cellTypePredictions = cellTypePredictions;
            _rawFileToPlateId = rawFileToPlateId;
            _plateIdToName = plateIdToName;
            _fastaAnnotations = fastaAnnotations;
            _checkedBioConditions = checkedBioConditions;
            _checkedCellTypes = checkedCellTypes;
            _checkedPlates = checkedPlates;
            _selectedRunNames = selectedRunNames;
            _kmeansLabels = kmeansLabels;

            _isInitialized = true;

            DropMergesIntoMissingTypes();
            UpdateLabelModeAvailability();
            UpdateMergePanelVisibility();
            UpdateSummary();
        }

        /// <summary>
        /// Greys out the label modes whose backing data does not exist yet and moves the selection off them.
        /// Secondary defaults to Cell Type, so on a project with no classification every run was skipped for
        /// want of a label and the panel offered nothing but a skip count to explain it.
        /// </summary>
        private void UpdateLabelModeAvailability()
        {
            bool hasCellTypes = _cellTypePredictions != null &&
                                _cellTypePredictions.Values.Any(p => p != null && !string.IsNullOrEmpty(p.TopCellType));
            bool hasKMeans = _kmeansLabels != null &&
                             _kmeansLabels.Values.Any(v => !string.IsNullOrEmpty(v));
            bool hasPlates = _rawFileToPlateId != null && _rawFileToPlateId.Count > 0 &&
                             _plateIdToName != null && _plateIdToName.Count > 0;

            SetLabelModeState(PrimaryCellTypeItem, "Cell Type", hasCellTypes, "requires classification");
            SetLabelModeState(SecondaryCellTypeItem, "Cell Type", hasCellTypes, "requires classification");
            SetLabelModeState(PrimaryKMeansItem, "K-means cluster", hasKMeans, "requires k-means");
            SetLabelModeState(SecondaryKMeansItem, "K-means cluster", hasKMeans, "requires k-means");
            SetLabelModeState(PrimaryPlateItem, "Plate", hasPlates, "requires plate metadata");
            SetLabelModeState(SecondaryPlateItem, "Plate", hasPlates, "requires plate metadata");

            // If the current selection is one of the modes we just disabled, fall back to one that can
            // actually yield a label. Biological Condition is the last resort: it may still be empty, but
            // then the skip message names it, which is more than the disabled item could say.
            if (SecondaryLabelComboBox.SelectedItem is ComboBoxItem secondary && !secondary.IsEnabled)
                SecondaryLabelComboBox.SelectedItem = hasPlates ? SecondaryPlateItem : SecondaryBioConditionItem;

            if (PrimaryLabelComboBox.SelectedItem is ComboBoxItem primary && !primary.IsEnabled)
                PrimaryLabelComboBox.SelectedItem = PrimaryBioConditionItem;
        }

        private static void SetLabelModeState(ComboBoxItem item, string modeName, bool available, string requirement)
        {
            if (item == null)
                return;

            item.IsEnabled = available;
            // Tag drives ParseLabelMode, so annotating Content is safe.
            item.Content = available ? modeName : $"{modeName} ({requirement})";
        }

        /// <summary>
        /// Shows the control (called from MainWindow menu).
        /// </summary>
        public void Show()
        {
            this.Visibility = Visibility.Visible;
            if (_isInitialized)
                UpdateSummary();
        }

        /// <summary>
        /// Forgets the open project: hides the panel and drops the snapshot it was given (data, exclusions, predictions,
        /// plate maps, annotations, the Explorer's selection and legend sets, k-means labels, the background removal)
        /// and the cell-type merge map, so an export after a switch can only start from the new project. The legend sets
        /// belong to the Explorer and are let go, not cleared. Registered as the panel's reset for a project switch.
        /// </summary>
        public void ResetForProjectSwitch()
        {
            _sessionSync.Follow(null);
            _content = null;
            StartBinding();
            Visibility = Visibility.Collapsed;
            _isInitialized = false;
            _data = null;
            _excludedRunNames = null;
            _cellTypePredictions = null;
            _rawFileToPlateId = null;
            _plateIdToName = null;
            _fastaAnnotations = null;
            _checkedBioConditions = null;
            _checkedCellTypes = null;
            _checkedPlates = null;
            _selectedRunNames = null;
            _kmeansLabels = null;
            _backgroundRemoval = null;
            _cellTypeMergeMap.Clear();
            _droppedMerges = "";
            MergeCellTypesPanel.Children.Clear();
            MergeCellTypesExpander.Visibility = Visibility.Collapsed;
            UpdateProteinValuesText(null);
            DescriptionTextBox.Text = _autoDescription = "SCPBrowser Export";   // one typed for this project describes no other
        }

        /// <summary>
        /// What the export panel holds, as last initialised (it is a snapshot, filled when opened): the runs it would
        /// export, the runs excluded by hand, the Explorer selection it was given, its data and each run's plate. Reads only.
        /// </summary>
        public Models.ViewState DescribeState()
        {
            var inv = CultureInfo.InvariantCulture;
            var state = new Models.ViewState { View = "Export", HasData = _isInitialized && _data != null };
            state.Facts["open"] = (Visibility == Visibility.Visible).ToString();
            state.Facts["behind"] = IsBehindSession ? "true" : "false";
            state.Facts["predictions"] = (_cellTypePredictions?.Count ?? 0).ToString(inv);
            if (!state.HasData)
                return state;

            var inData = new HashSet<string>(_data.RawFileNames, StringComparer.Ordinal);
            state.RunsShown = Models.ViewState.Sorted(GetSelectedRuns());
            state.RunsExcluded = Models.ViewState.Sorted(_excludedRunNames?.Where(inData.Contains));
            state.RunsSelected = Models.ViewState.Sorted(_selectedRunNames);
            state.RunSets["excludedByHand"] = Models.ViewState.Sorted(_excludedRunNames);
            state.RunSets["data"] = Models.ViewState.Sorted(_data.RawFileNames);
            state.DataVersion = Models.ViewState.Fingerprint(_data);
            if (_rawFileToPlateId != null)
                foreach (string run in state.RunsShown)
                    if (_rawFileToPlateId.TryGetValue(run, out int plateId))
                        state.PlateOfRun[run] = _plateIdToName != null && _plateIdToName.TryGetValue(plateId, out var name)
                            ? name : $"Plate {plateId}";
            return state;
        }

        private PLPExportOptions BuildOptions()
        {
            var options = new PLPExportOptions
            {
                Description = DescriptionTextBox.Text ?? "SCPBrowser Export"
            };

            if (PrimaryLabelComboBox.SelectedItem is ComboBoxItem primaryItem)
                options.PrimaryLabelMode = ParseLabelMode(primaryItem.Tag?.ToString());

            if (SecondaryLabelComboBox.SelectedItem is ComboBoxItem secondaryItem)
                options.SecondaryLabelMode = ParseLabelMode(secondaryItem.Tag?.ToString());

            // Only include actual merges (where source != target) of cell types the cells have now
            var types = CurrentCellTypes();
            var activeMerges = _cellTypeMergeMap
                .Where(kvp => kvp.Key != kvp.Value && types.Contains(kvp.Key))
                .ToDictionary(kvp => kvp.Key, kvp => kvp.Value);

            if (activeMerges.Count > 0)
                options.CellTypeMergeMap = activeMerges;

            return options;
        }

        private static PLPLabelMode ParseLabelMode(string tag)
        {
            return tag switch
            {
                "CellType" => PLPLabelMode.CellType,
                "Plate" => PLPLabelMode.Plate,
                "KMeans" => PLPLabelMode.KMeans,
                _ => PLPLabelMode.BioCondition,
            };
        }

        private List<string> GetSelectedRuns()
        {
            if (_data == null || _data.RawFileNames == null)
                return new List<string>();

            // Prefer the Explorer's actual selection as the single source of truth — it already bakes in the
            // checkboxes, the contaminant-ratio cutoff, manual exclusions AND the lasso. Intersect with the runs that
            // actually carry quant data so a stale selection can't introduce phantom runs.
            if (_selectedRunNames != null)
            {
                var inData = new HashSet<string>(_data.RawFileNames);
                return _selectedRunNames.Where(r => inData.Contains(r)).ToList();
            }

            // Fallback (Explorer hasn't rendered a selection yet): re-derive from checkboxes + manual exclusions.
            return _data.RawFileNames
                .Where(r => !_excludedRunNames.Contains(r))
                .Where(r => IsRunChecked(r))
                .ToList();
        }

        private bool IsRunChecked(string runName)
        {
            // Filter by bio condition checkboxes
            if (_checkedBioConditions != null && _checkedBioConditions.Count > 0 &&
                _data.BiologicalConditionPerFile != null)
            {
                if (_data.BiologicalConditionPerFile.TryGetValue(runName, out var condition) &&
                    !string.IsNullOrEmpty(condition))
                {
                    if (!_checkedBioConditions.Contains(condition))
                        return false;
                }
            }

            // Filter by cell type checkboxes
            if (_checkedCellTypes != null && _checkedCellTypes.Count > 0 &&
                _cellTypePredictions != null)
            {
                if (_cellTypePredictions.TryGetValue(runName, out var prediction) &&
                    !string.IsNullOrEmpty(prediction.TopCellType))
                {
                    if (!_checkedCellTypes.Contains(prediction.TopCellType))
                        return false;
                }
            }

            // Filter by plate checkboxes
            if (_checkedPlates != null && _checkedPlates.Count > 0 &&
                _rawFileToPlateId != null && _plateIdToName != null)
            {
                if (_rawFileToPlateId.TryGetValue(runName, out var plateId) &&
                    _plateIdToName.TryGetValue(plateId, out var plateName) &&
                    !string.IsNullOrEmpty(plateName))
                {
                    if (!_checkedPlates.Contains(plateName))
                        return false;
                }
            }

            return true;
        }

        private void UpdateProteinValuesText(ProteomicsData data)
        {
            string caption = ProteinValues.Caption(data);
            ProteinValuesText.Text = caption;
            ProteinValuesText.Visibility = caption.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        private void UpdateSummary()
        {
            if (!_isInitialized || _data == null)
                return;

            UpdateProteinValuesText(_data);
            var options = BuildOptions();
            var selectedRuns = GetSelectedRuns();

            if (selectedRuns.Count == 0)
            {
                TotalRunsText.Text = "0";
                TotalProteinsText.Text = "0";
                SkippedRunsText.Text = "0";
                ClassBreakdownList.ItemsSource = null;
                NoClassesText.Visibility = Visibility.Visible;
                ExportButton.IsEnabled = false;
                StatusText.Text = "No runs selected. Check your filters in the Explorer.";
                return;
            }

            var summary = PLPExportService.GetExportSummary(
                selectedRuns, _data, options,
                _cellTypePredictions, _rawFileToPlateId, _plateIdToName, _kmeansLabels);

            TotalRunsText.Text = summary.TotalRuns.ToString();
            TotalProteinsText.Text = summary.TotalProteins.ToString();
            SkippedRunsText.Text = summary.SkippedRuns.ToString();

            if (summary.ClassBreakdown.Count > 0)
            {
                int maxCount = summary.ClassBreakdown.Values.Max();
                const double maxBarWidth = 200;

                var items = summary.ClassBreakdown
                    .OrderBy(kvp => kvp.Key, StringComparer.OrdinalIgnoreCase)
                    .Select(kvp => new ClassBreakdownItem
                    {
                        Label = $"[{kvp.Key}]",
                        Count = kvp.Value,
                        BarWidth = maxCount > 0 ? (kvp.Value / (double)maxCount) * maxBarWidth : 0
                    })
                    .ToList();

                ClassBreakdownList.ItemsSource = items;
                NoClassesText.Visibility = Visibility.Collapsed;
            }
            else
            {
                ClassBreakdownList.ItemsSource = null;
                NoClassesText.Visibility = Visibility.Visible;
            }

            ExportButton.IsEnabled = summary.TotalRuns > 0 && summary.ClassBreakdown.Count > 0;

            if (summary.ClassNameConflict != null)
                StatusText.Text = $"⚠ {summary.ClassNameConflict}";
            else if (summary.SkippedRuns > 0)
                // SkipReason already carries its own run counts per label mode, and the total sits in the
                // Skipped Runs row above, so repeating the total here would just read as two numbers.
                StatusText.Text = $"⚠ {summary.SkipReason}";
            else
                StatusText.Text = $"Ready to export {summary.TotalRuns} runs across {summary.ClassBreakdown.Count} classes.";
            if (_droppedMerges.Length > 0)
                StatusText.Text += "\n⚠ " + _droppedMerges;
        }

        private void LabelMode_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!_isInitialized)
                return;

            UpdateMergePanelVisibility();
            UpdateSummary();
        }

        private bool IsCellTypeInUse()
        {
            var options = BuildOptions();
            return options.PrimaryLabelMode == PLPLabelMode.CellType || options.SecondaryLabelMode == PLPLabelMode.CellType;
        }

        private void UpdateMergePanelVisibility()
        {
            if (MergeCellTypesExpander == null)
                return;

            if (IsCellTypeInUse())
            {
                MergeCellTypesExpander.Visibility = Visibility.Visible;
                PopulateMergeCellTypes();
            }
            else
            {
                MergeCellTypesExpander.Visibility = Visibility.Collapsed;
            }
        }

        /// <summary>The cell types the labels hold, in the order the merge rows list them; empty without labels.</summary>
        private List<string> CurrentCellTypes() =>
            (_cellTypePredictions?.Values ?? Enumerable.Empty<CellTypePredictionResult>())
                .Where(p => !string.IsNullOrEmpty(p?.TopCellType))
                .Select(p => p.TopCellType)
                .Distinct()
                .OrderBy(ct => ct, StringComparer.OrdinalIgnoreCase)
                .ToList();

        // Said in the status line until the user changes a merge: merges undone because their target has no cell left.
        private string _droppedMerges = "";

        /// <summary>
        /// Undoes a merge whose target is no cell type any more (after another classification): it would name classes after
        /// a type no cell has, while its row shows an empty box. Labels cleared for a while change nothing: the merges are
        /// checked when there are labels again.
        /// </summary>
        private void DropMergesIntoMissingTypes()
        {
            var types = CurrentCellTypes();
            if (types.Count == 0)
                return;
            var gone = _cellTypeMergeMap.Where(merge => merge.Key != merge.Value && !types.Contains(merge.Value)).ToList();
            if (gone.Count == 0)
                return;
            foreach (var merge in gone)
                _cellTypeMergeMap[merge.Key] = merge.Key;
            _droppedMerges = string.Join(" ", gone.OrderBy(merge => merge.Key, StringComparer.OrdinalIgnoreCase)
                .Select(merge => $"The merge of {merge.Key} into {merge.Value} was undone: no cell is {merge.Value} any more."));
        }

        private void PopulateMergeCellTypes()
        {
            MergeCellTypesPanel.Children.Clear();

            var cellTypes = CurrentCellTypes();
            if (cellTypes.Count == 0)
                return;

            // Initialize merge map entries for any new cell types
            foreach (var ct in cellTypes)
            {
                if (!_cellTypeMergeMap.ContainsKey(ct))
                    _cellTypeMergeMap[ct] = ct;
            }

            foreach (var ct in cellTypes)
            {
                var row = new Grid { Margin = new Thickness(0, 2, 0, 2) };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(20, GridUnitType.Pixel) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

                var sourceLabel = new TextBlock
                {
                    Text = ct,
                    FontSize = 12,
                    FontWeight = FontWeights.Normal,
                    VerticalAlignment = VerticalAlignment.Center
                };
                Grid.SetColumn(sourceLabel, 0);

                var arrow = new TextBlock
                {
                    Text = "→",
                    FontSize = 12,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    Foreground = System.Windows.Media.Brushes.Gray
                };
                Grid.SetColumn(arrow, 1);

                var combo = new ComboBox
                {
                    FontSize = 12,
                    Tag = ct,
                    VerticalAlignment = VerticalAlignment.Center
                };

                foreach (var target in cellTypes)
                    combo.Items.Add(target);

                // Set current selection from merge map
                combo.SelectedItem = _cellTypeMergeMap.ContainsKey(ct) ? _cellTypeMergeMap[ct] : ct;

                combo.SelectionChanged += MergeCombo_SelectionChanged;
                Grid.SetColumn(combo, 2);

                row.Children.Add(sourceLabel);
                row.Children.Add(arrow);
                row.Children.Add(combo);
                MergeCellTypesPanel.Children.Add(row);
            }
        }

        private void MergeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (sender is ComboBox combo && combo.Tag is string sourceCellType && combo.SelectedItem is string targetCellType)
            {
                _cellTypeMergeMap[sourceCellType] = targetCellType;
                _droppedMerges = "";
                UpdateSummary();
            }
        }

        private async void ExportButton_Click(object sender, RoutedEventArgs e) => await ExportPlpAsync(ChoosePlpPath);

        /// <summary>The PLP file the user names in the Save dialog; null when the dialog is cancelled.</summary>
        private static Task<string> ChoosePlpPath()
        {
            var saveDialog = new SaveFileDialog
            {
                Filter = "PatternLab Project (*.plp)|*.plp",
                DefaultExt = ".plp",
                FileName = "SCPBrowser_Export.plp",
                Title = "Save PLP File"
            };
            return Task.FromResult(FilePicker.Show(saveDialog) ? saveDialog.FileName : null);
        }

        /// <summary>
        /// Writes the PLP file and its settings file to the path <paramref name="choosePath"/> gives (null: cancelled),
        /// from the panel's current content. The content is brought up to date first, and checked again after the path
        /// is chosen and after the settings are read: if the project changed meanwhile, nothing is written and the user
        /// is told. True when the files were written.
        /// </summary>
        public async Task<bool> ExportPlpAsync(Func<Task<string>> choosePath)
        {
            try
            {
                // Reload items such as saved cluster labels that do not advance a session version.
                if (!await RebuildNowAsync() || !await WhenUpToDateAsync())
                {
                    MessageBox.Show(NoDataReason, "Export",
                        MessageBoxButton.OK, MessageBoxImage.Warning);
                    return false;
                }
                var version = ExportVersion();
                var options = BuildOptions();
                var selectedRuns = GetSelectedRuns();

                if (selectedRuns.Count == 0)
                {
                    MessageBox.Show("No runs selected for export.", "Export", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return false;
                }

                string fileName = await choosePath();
                if (fileName == null)
                    return false;

                if (version != ExportVersion())
                {
                    RefuseChangedExport();
                    return false;
                }

                ExportButton.IsEnabled = false;
                StatusText.Text = "Exporting...";

                string sidecarText = null;
                Exception sidecarError = null;
                try { sidecarText = await BuildAnalysisReportForSelectionAsync(options, selectedRuns); }
                catch (Exception ex) { sidecarError = ex; }

                string databasePath = _sessionSync.Session?.ReferenceDatabasePath
                    ?? (Window.GetWindow(this) as MainWindow)?.ProjectReferenceDatabasePath;
                options.SearchEngine = await SearchEngines.DescribeForExportAsync(databasePath);

                if (version != ExportVersion())
                {
                    RefuseChangedExport();
                    return false;
                }

                PLPExportService.Export(
                    selectedRuns, _data, options,
                    _cellTypePredictions, _rawFileToPlateId, _plateIdToName,
                    _fastaAnnotations, fileName, _kmeansLabels);

                var summary = PLPExportService.GetExportSummary(
                    selectedRuns, _data, options,
                    _cellTypePredictions, _rawFileToPlateId, _plateIdToName, _kmeansLabels);

                // Provenance sidecar. The .plp itself records no filter, seed, classifier or selection, so
                // write the settings block beside it. A failed sidecar must never read as a failed export.
                string sidecarLine;
                string sidecarPath = System.IO.Path.ChangeExtension(fileName, ".settings.txt");
                try
                {
                    if (sidecarError != null)
                        sidecarLine = $"Settings file could not be prepared: {sidecarError.Message}";
                    else
                    {
                        System.IO.File.WriteAllText(sidecarPath, sidecarText);
                        sidecarLine = $"Settings: {System.IO.Path.GetFileName(sidecarPath)}";
                    }
                }
                catch (Exception sidecarEx)
                {
                    sidecarLine = $"Settings file could not be written: {sidecarEx.Message}";
                }

                StatusText.Text = $"✅ Exported {summary.TotalRuns} runs, {summary.TotalProteins} proteins to {System.IO.Path.GetFileName(fileName)}";
                ExportButton.IsEnabled = true;

                MessageBox.Show(
                    $"PLP file saved successfully!\n\n" +
                    $"Runs: {summary.TotalRuns}\n" +
                    $"Proteins: {summary.TotalProteins}\n" +
                    $"Classes: {summary.ClassBreakdown.Count}\n\n" +
                    $"File: {fileName}\n" +
                    sidecarLine,
                    "Export Complete",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
                return true;
            }
            catch (Exception ex)
            {
                StatusText.Text = $"❌ Export failed: {ex.Message}";
                ExportButton.IsEnabled = true;

                MessageBox.Show(
                    $"Error exporting PLP file:\n\n{ex.Message}",
                    "Export Error",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
                return false;
            }
        }

        private void PatternLabLink_Click(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            try
            {
                AppShell.Open("https://patternlabforproteomics.org");
            }
            catch { }
        }

        // --- Analysis report ---------------------------------------------------------------------------
        // Parameters live in three disconnected stores (per-project DB keys, global user settings, and
        // session-only UI state) and no screen shows them together, so "what settings produced this figure?"
        // had no answer. This block gathers everything that can be stated truthfully and names the rest as
        // not captured rather than printing a default that was never actually used.

        /// <summary>
        /// Writes the analysis report (the settings behind the current figures). Public so the same feature is
        /// reachable from the Utils menu, not only from this panel - reproducibility documentation that a reviewer
        /// may ask for should not be hidden inside the PLP export tab.
        /// </summary>
        public Task<bool> ExportAnalysisReportAsync() => ExportReportAsync(ChooseReportPath);

        private async void ExportReportButton_Click(object sender, RoutedEventArgs e) => await ExportAnalysisReportAsync();

        /// <summary>The report file the user names in the Save dialog; null when the dialog is cancelled.</summary>
        private static Task<string> ChooseReportPath()
        {
            var saveDialog = new SaveFileDialog
            {
                Filter = "HTML report (*.html)|*.html|Text report (*.txt)|*.txt",
                DefaultExt = ".html",
                FileName = "SCPBrowser_AnalysisReport.html",
                Title = "Save Analysis Report"
            };
            return Task.FromResult(FilePicker.Show(saveDialog) ? saveDialog.FileName : null);
        }

        /// <summary>
        /// Writes the analysis report to the path <paramref name="choosePath"/> gives (null: cancelled), from the panel's
        /// current content, rebuilt first so a newly completed layout is recorded, and checked again after the path is
        /// chosen and after the settings are read: if the project changed meanwhile, nothing is written and the user is
        /// told. True when the report was written.
        /// </summary>
        public async Task<bool> ExportReportAsync(Func<Task<string>> choosePath)
        {
            if (!await RebuildNowAsync() || !await WhenUpToDateAsync() || !_isInitialized || _data == null)
            {
                MessageBox.Show(_contentError != null ? NoDataReason : "Load a project with omic data before writing an analysis report.",
                    "Analysis Report", MessageBoxButton.OK, MessageBoxImage.Warning);
                return false;
            }

            var version = ExportVersion();
            string fileName = await choosePath();
            if (fileName == null)
                return false;

            try
            {
                ExportReportButton.IsEnabled = false;

                if (version != ExportVersion())
                {
                    RefuseChangedExport();
                    return false;
                }

                bool asHtml = fileName.EndsWith(".html", StringComparison.OrdinalIgnoreCase) ||
                              fileName.EndsWith(".htm", StringComparison.OrdinalIgnoreCase);
                string report = asHtml ? await BuildAnalysisHtmlReportAsync() : await BuildAnalysisReportAsync();
                if (version != ExportVersion())
                {
                    RefuseChangedExport();
                    return false;
                }

                System.IO.File.WriteAllText(fileName, report);

                StatusText.Text = $"Analysis report written to {System.IO.Path.GetFileName(fileName)}";
                return true;
            }
            catch (Exception ex)
            {
                StatusText.Text = $"Analysis report failed: {ex.Message}";

                MessageBox.Show(
                    $"Error writing the analysis report:\n\n{ex.Message}",
                    "Analysis Report",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
                return false;
            }
            finally
            {
                ExportReportButton.IsEnabled = true;
            }
        }

        /// <summary>
        /// The blanks, the rules and their effect, as applied to the data this report describes (the settings saved and
        /// applied on the last load; changes previewed in the Conditions tab but not applied are not in effect).
        /// </summary>
        private static void AppendNegativeControls(StringBuilder sb, BackgroundRemovalResult? applied, ProteomicsData data, CultureInfo inv)
        {
            if (applied == null)
            {
                sb.AppendLine("    None applied: the data are as loaded (no condition is marked as a negative control, or one is");
                sb.AppendLine("    marked with background removal off and its blank runs kept in the analyses).");
                return;
            }
            var plan = applied.Plan;
            var s = plan.Settings;
            sb.AppendLine(ReportLine("Negative-control conditions", string.Join(", ", s.Conditions)));
            sb.AppendLine(ReportLine("Blank runs", $"{plan.BlankRuns.Count.ToString(inv)} ({plan.SelectedBlanks.Count.ToString(inv)} used for the estimate, " +
                                                   $"{(plan.BlankRuns.Count - plan.SelectedBlanks.Count).ToString(inv)} not)"));
            foreach (var run in plan.BlankRuns.Where(r => !plan.SelectedBlanks.Contains(r)).OrderBy(r => r, StringComparer.Ordinal))
                sb.AppendLine((plan.ManuallyExcludedBlanks.Contains(run) ? "    excluded in the Explorer: " : "    left out of the estimate: ") + run);
            sb.AppendLine(ReportLine("Blank runs in the analyses", s.ExcludeBlankRunsFromAnalysis ? "left out" : "kept"));
            if (!s.RemovesBackground)
            {
                sb.AppendLine(ReportLine("Background removal", "off"));
                return;
            }
            sb.AppendLine(ReportLine("Background removal", "on"));
            sb.AppendLine(ReportLine("Frequency rule", s.UseFrequency
                ? $"a protein found in at least {(s.MinFraction * 100).ToString("0.##", inv)}% of the selected blanks" : "off"));
            sb.AppendLine(ReportLine("Intensity rule", s.UseIntensity
                ? $"a measurement below {s.IntensityFactor.ToString("0.##", inv)} x the {(s.BlankLevel == Models.BlankLevelStatistic.Max ? "max" : "median")} blank level" : "off"));
            if (s.UseFrequency && s.UseIntensity)
                sb.AppendLine(ReportLine("Rules combined", s.RequireBothRules
                    ? "removed only when both apply (a frequent protein is kept where it reaches the bar)"
                    : "removed when either applies"));
            sb.AppendLine(ReportLine("Blanks apply to", s.PerPlate
                ? $"their own plate (a plate with fewer than {s.MinBlanksPerScope.ToString(inv)} selected blanks uses all of them)"
                : "the whole project"));
            foreach (var scope in plan.Scopes)
                sb.AppendLine($"    {scope.Name}: {scope.SelectedBlanks.Count.ToString(inv)} {Services.CountText.Noun(scope.SelectedBlanks.Count, "blank")}, " +
                              $"{scope.BlankProteins.Count.ToString(inv)} proteins in them, {scope.FrequentProteins.Count.ToString(inv)} frequent");
            if (plan.PlatesUsingProjectBlanks.Count > 0)
                sb.AppendLine("    using all selected blanks: " + string.Join(", ", plan.PlatesUsingProjectBlanks));
            int removed = applied.MeasurementsRemovedByFrequency + applied.MeasurementsRemovedByIntensity;
            string byRule = s.UseFrequency && s.UseIntensity && !s.RequireBothRules
                ? $" ({applied.MeasurementsRemovedByFrequency.ToString(inv)} by frequency, {applied.MeasurementsRemovedByIntensity.ToString(inv)} by intensity)"
                : "";
            sb.AppendLine(ReportLine("Measurements removed", $"{removed.ToString(inv)} of {applied.MeasurementsTotal.ToString(inv)} protein measurements{byRule}"));
            sb.AppendLine(ReportLine("Proteins with no measurement left", applied.ProteinsRemovedEverywhere.ToString(inv)));
            sb.AppendLine();
            sb.AppendLine($"    Applied to {IdentificationFilterText.AsLoaded(data)},");
            sb.AppendLine("    before every filter and analysis" + (data?.IsGeneMatrix == true ? "."
                : "; the peptides seen only under a removed protein are removed with it.") + " The imported data are not changed.");
        }

        /// <summary>
        /// The report's statement of the confidence threshold that acted on <paramref name="labels"/>, one line per scale
        /// among them (each once, in this order): the margin percentile for Profile labels read on their reference's
        /// scale, the share across classes for QScore, Standard and marker labels, and none for Profile labels that keep
        /// their raw decision margin. With no labels, both thresholds and their scales.
        /// </summary>
        public static IReadOnlyList<string> ThresholdLines(ConfidenceThresholds thresholds, IEnumerable<CellTypePredictionResult?> labels)
        {
            var inv = CultureInfo.InvariantCulture;
            string percentile = thresholds.Percentile.ToString("0.###", inv) + (thresholds.Percentile <= 0 ? " (off)" : "")
                + " on the margin percentile (Profile labels, read on their reference's scale)";
            string share = thresholds.Share.ToString("0.###", inv) + " as a share across classes (QScore, Standard and marker labels)";
            const string none = "none (Profile labels that keep their raw decision margin)";

            bool onPercentile = false, onShare = false, onNone = false;
            foreach (var label in labels)
            {
                if (label == null)
                    continue;
                if (!ClassifierMethods.ConfidenceThresholdAppliesTo(label))
                    onNone = true;
                else if (ClassifierMethods.ConfidenceThresholdApplies(label.ScorerMethod))
                    onShare = true;
                else
                    onPercentile = true;
            }

            var lines = new List<string>();
            if (onPercentile) lines.Add(percentile);
            if (onShare) lines.Add(share);
            if (onNone) lines.Add(none);
            if (lines.Count == 0)
            {
                lines.Add(percentile);
                lines.Add(share);
            }
            return lines;
        }

        /// <summary>
        /// Builds the plain-text provenance block shared by the report file and the PLP sidecar.
        /// </summary>
        private Task<string> BuildAnalysisReportAsync() =>
            BuildAnalysisReportForSelectionAsync(BuildOptions(), GetSelectedRuns());

        private async Task<string> BuildAnalysisHtmlReportAsync()
        {
            var selectedRuns = GetSelectedRuns();
            var methods = ProteinFilterText.LinesForRuns(_data, selectedRuns);
            string report = await BuildAnalysisReportForSelectionAsync(BuildOptions(), selectedRuns, includeProteinFilters: false);
            return WrapReportInHtml(report, methods);
        }

        private async Task<string> BuildAnalysisReportForSelectionAsync(PLPExportOptions options, List<string> selectedRuns,
            bool includeProteinFilters = true)
        {
            var summary = PLPExportService.GetExportSummary(
                selectedRuns, _data, options,
                _cellTypePredictions, _rawFileToPlateId, _plateIdToName, _kmeansLabels);

            var inv = CultureInfo.InvariantCulture;
            var sb = new StringBuilder();

            sb.AppendLine("SCPBrowser analysis report");
            sb.AppendLine("==========================");
            sb.AppendLine();
            sb.AppendLine(ReportLine("Generated", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", inv)));
            sb.AppendLine(ReportLine("SCPBrowser version", GetApplicationVersion()));

            // The project database is the only per-project store; without it the DB-backed sections below
            // are unavailable and are reported as such instead of falling back to factory defaults.
            string databasePath = _sessionSync.Session?.ReferenceDatabasePath
                ?? (Window.GetWindow(this) as MainWindow)?.ProjectReferenceDatabasePath;
            ProjectDatabaseService db = null;
            if (!string.IsNullOrEmpty(databasePath))
            {
                try { db = new ProjectDatabaseService(databasePath); }
                catch (Exception ex) { Debug.WriteLine($"[BuildAnalysisReportAsync] project DB unavailable: {ex}"); }
            }

            sb.AppendLine(ReportLine("Project file", databasePath));

            if (db != null)
            {
                try
                {
                    var projectInfo = await db.GetProjectInfoAsync();
                    if (projectInfo != null)
                    {
                        sb.AppendLine(ReportLine("Project name", projectInfo.ProjectName));
                        sb.AppendLine(ReportLine("Project created", projectInfo.CreatedDate.ToString("yyyy-MM-dd HH:mm:ss", inv)));
                    }
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[BuildAnalysisReportAsync] project info: {ex}");
                }
            }

            // --- Data ---
            sb.AppendLine();
            sb.AppendLine("Data");
            sb.AppendLine("----");

            if (db != null && !string.IsNullOrEmpty(databasePath))
            {
                try
                {
                    var importedFiles = await new ParquetDataService(databasePath).GetAllImportedParquetFilesAsync();
                    // Each import the project records, and whether the last load read it: the numbers below come from
                    // the loaded ones only.
                    var missing = Outcome?.MissingImports;
                    int missingCount = missing == null ? 0 : importedFiles?.Count(f => IsMissingImport(f, missing)) ?? 0;
                    int importCount = importedFiles?.Count ?? 0;
                    sb.AppendLine(ReportLine("Imported files", missing == null
                        ? importCount.ToString(inv)
                        : string.Format(inv, "{0} ({1} loaded, {2} not found at the last load)", importCount, importCount - missingCount, missingCount)));
                    if (importedFiles != null)
                    {
                        foreach (var file in importedFiles)
                            sb.AppendLine("    " + file + (missing == null ? ""
                                : IsMissingImport(file, missing) ? "    not found at the last load: none of its runs is in this report"
                                : "    loaded"));
                    }
                    if (missing == null)
                        sb.AppendLine(ReportLine("Imports loaded", NotRecorded));
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[BuildAnalysisReportAsync] imported files: {ex}");
                    sb.AppendLine(ReportLine("Imported files", "(could not be read from the project)"));
                }

                await AppendSearchRecordAsync(sb, db, databasePath);
            }

            sb.AppendLine(ReportLine("Runs available to export", (_data.RawFileNames?.Count ?? 0).ToString(inv)));
            sb.AppendLine(ReportLine("Runs in this selection", selectedRuns.Count.ToString(inv)));
            sb.AppendLine(ReportLine("Proteins in this selection", summary.TotalProteins.ToString(inv)));
            sb.AppendLine();
            sb.AppendLine("    Runs reaching this panel have already passed the plate filter, the protein-count");
            sb.AppendLine("    cutoff and the contaminant-ratio cutoff, so \"runs available to export\" is a filtered");
            sb.AppendLine("    count, not the number of runs imported. Per-import file hash and quantity-column");
            sb.AppendLine("    mapping are stored in the project database but are not surfaced here.");

            // --- Filters ---
            sb.AppendLine();
            sb.AppendLine("Filters");
            sb.AppendLine("-------");

            if (includeProteinFilters)
            {
                foreach (string method in ProteinFilterText.LinesForRuns(_data, selectedRuns))
                    sb.AppendLine(ReportLine("Protein filters", method));
            }

            if (Cutoffs is { } cutoffs)
            {
                sb.AppendLine(ReportLine("Min. proteins per cell", cutoffs.Minimum.ToString(inv)));
                sb.AppendLine(ReportLine("Max. proteins per cell", cutoffs.MaximumText));
            }
            else if (db != null)
            {
                sb.AppendLine(ReportLine("Min. proteins per cell", await ReadSettingAsync(db, "ProteinCutoff")));
                sb.AppendLine(ReportLine("Max. proteins per cell", await ReadSettingAsync(db, "UpperProteinCutoff")));
            }

            sb.AppendLine(ReportLine("Biological conditions kept", DescribeSet(_checkedBioConditions)));
            sb.AppendLine(ReportLine("Cell types kept", DescribeSet(_checkedCellTypes)));
            sb.AppendLine(ReportLine("Plates kept", DescribeSet(_checkedPlates)));
            foreach (var (label, value) in Cohort?.ReportLines() ?? [])
                sb.AppendLine(ReportLine(label, value));
            foreach (string line in Cohort?.ExclusionLines() ?? [])
                sb.AppendLine("    " + line);

            sb.AppendLine(ReportLine("Selection source", _selectedRunNames != null
                ? "Explorer selection (filters + lasso, minus exclusions)"
                : "re-derived from the filter checkboxes (Explorer had not rendered a selection)"));
            sb.AppendLine();
            sb.AppendLine("    The lasso outline is session-only state and is not saved with the project; the run list");
            sb.AppendLine("    at the end of this report is the only durable record of which cells this selection contained.");

            // --- Negative controls ---
            sb.AppendLine();
            sb.AppendLine("Negative controls (background removal)");
            sb.AppendLine("--------------------------------------");
            AppendNegativeControls(sb, _backgroundRemoval, _data, inv);

            // --- Dimensionality reduction ---
            sb.AppendLine();
            sb.AppendLine("Dimensionality reduction (as stored in the project)");
            sb.AppendLine("---------------------------------------------------");

            if (db != null)
            {
                var dimRed = await Models.DimensionReductionSettings.LoadAsync(db);
                sb.AppendLine(ReportLine("Z-score scaling", dimRed.ZScoreScale.ToString()));
                sb.AppendLine(ReportLine("Clip max value", dimRed.ClipMaxValue.ToString("R", inv)));
                sb.AppendLine(ReportLine("PCA components", dimRed.NumPcaComponents.ToString(inv)));
                sb.AppendLine(ReportLine("PCs used for UMAP", dimRed.NumPcsForUmap.ToString(inv)));
                sb.AppendLine(ReportLine("UMAP neighbours", dimRed.UmapNeighbors.ToString(inv)));
                sb.AppendLine(ReportLine("UMAP seed", dimRed.UmapSeed.ToString(inv)));
                sb.AppendLine(ReportLine("Guided embedding", $"{dimRed.UseGuidedEmbedding} (weight {dimRed.GuidedWeight.ToString("R", inv)})"));
                sb.AppendLine(ReportLine("HVP filter", $"{dimRed.UseHvpFilter} (top {dimRed.HvpCount.ToString(inv)})"));
                sb.AppendLine(ReportLine("Batch correction", dimRed.ApplyBatchCorrection.ToString()));
                // Everything below changes what the embedding shows, so a methods section written from this report
                // is incomplete without it.
                sb.AppendLine(ReportLine("Scale on measured values", dimRed.ScaleOnObservedValues.ToString()));
                sb.AppendLine(ReportLine("ComBat on measured values", dimRed.CombatOnObservedValues.ToString()));
                sb.AppendLine(ReportLine("Other steps on measured values", dimRed.AllStepsOnMeasuredValues.ToString()));
                sb.AppendLine(ReportLine("Fast PCA", dimRed.FastPca.ToString()));
                sb.AppendLine(ReportLine("Classified labels only", dimRed.ClassifiedLabelsOnly.ToString()));
                sb.AppendLine(ReportLine("Per-cell normalisation", dimRed.Normalization.ToString()));
                sb.AppendLine(ReportLine("Missing values", dimRed.MissingValues.ToString()));
                sb.AppendLine(ReportLine("Detection floor", dimRed.MinDetectionRate > 0
                    ? dimRed.MinDetectionRate.ToString("P0", inv) + " of cells" : "none"));
                sb.AppendLine(ReportLine("Depth regression", dimRed.RegressDepth.ToString()));
                sb.AppendLine(ReportLine("kNN smoothing", dimRed.SmoothingNeighbors > 0
                    ? $"k = {dimRed.SmoothingNeighbors.ToString(inv)}, {dimRed.SmoothingSteps.ToString(inv)} {Services.CountText.Noun(dimRed.SmoothingSteps, "step")}" : "none"));
                sb.AppendLine(ReportLine("UMAP engine", dimRed.UmapEngine == Models.UmapEngineKind.Uwot
                    ? $"uwot (min_dist {dimRed.UmapMinDist.ToString("0.###", inv)}, spread {dimRed.UmapSpread.ToString("0.###", inv)})"
                    : "legacy managed UMAP"));
                sb.AppendLine();
                sb.AppendLine("    These are the values currently stored in the project. If they were changed after");
                sb.AppendLine("    the embedding on screen was computed, the plot still reflects the earlier values;");
                sb.AppendLine("    re-run the embedding to make the two agree.");
            }
            else
            {
                sb.AppendLine("    Not available: the project database could not be read.");
            }

            // The engine that drew the layout, which differs from the setting above when uwot could not run here.
            sb.AppendLine();
            sb.AppendLine(ReportLine("UMAP engine that ran", Outcome == null ? NotRecorded
                : Outcome.UmapEngineUsed ?? "none (the Explorer's current embedding has no UMAP layout)"));
            if (!string.IsNullOrEmpty(Outcome?.UmapEngineWarning))
                sb.AppendLine(ReportLine("UMAP engine warning", Outcome.UmapEngineWarning));

            // --- Classification ---
            sb.AppendLine();
            sb.AppendLine("Classification");
            sb.AppendLine("--------------");

            // The method of the labels this export carries (those of the selected runs), never the project's preferred
            // profile method: a project classified by its marker panels exports marker labels, and says so. The setting
            // is named beside it when it names another method; it is the method only when no label is exported.
            string setting = db != null ? await ReadSettingAsync(db, "classification_method") : null;
            if (setting == NotRecorded) setting = null;
            var exportedMethods = selectedRuns
                .Select(run => _cellTypePredictions != null && _cellTypePredictions.TryGetValue(run, out var p) ? p : null)
                .Where(p => p != null && !string.IsNullOrEmpty(p.ScorerMethod))
                .Select(p => ProjectClassificationMethod.StoredRowMethod(p.ScorerMethod))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(m => m, StringComparer.OrdinalIgnoreCase)
                .ToList();
            string classificationMethod;
            if (exportedMethods.Count > 0)
            {
                classificationMethod = string.Join(", ", exportedMethods) + " (the method of the exported labels)";
                if (!string.IsNullOrEmpty(setting) && !exportedMethods.Contains(setting, StringComparer.OrdinalIgnoreCase))
                    classificationMethod += $"; the project's classifier setting is {setting}";
            }
            else
            {
                classificationMethod = string.IsNullOrEmpty(setting) ? NotRecorded : setting;
            }

            sb.AppendLine(ReportLine("Classifier method", classificationMethod));
            string earlier = ClassifierMethods.EarlierCalculationNote(selectedRuns.Select(run => _cellTypePredictions?.GetValueOrDefault(run)));
            if (earlier.Length > 0)
                sb.AppendLine(ReportLine("Classifier calculation", earlier));
            string panel = MarkerPanel.Note(selectedRuns.Select(run => _cellTypePredictions?.GetValueOrDefault(run)));
            if (panel.Length > 0)
                sb.AppendLine(ReportLine("Marker panel", panel));

            if (Thresholds is ConfidenceThresholds thresholds)
            {
                var labels = selectedRuns.Select(run => _cellTypePredictions != null && _cellTypePredictions.TryGetValue(run, out var p) ? p : null);
                foreach (string line in ThresholdLines(thresholds, labels))
                    sb.AppendLine(ReportLine("Confidence threshold", line));
            }
            else if (db != null)
                sb.AppendLine(ReportLine("Confidence threshold", await ReadSettingAsync(db, "ClassificationConfidenceThreshold")));

            int classifiedInSelection = selectedRuns.Count(r =>
                _cellTypePredictions != null &&
                _cellTypePredictions.TryGetValue(r, out var p) &&
                p != null && !string.IsNullOrEmpty(p.TopCellType));

            sb.AppendLine(ReportLine("Classified in this selection", $"{classifiedInSelection.ToString(inv)} of {selectedRuns.Count.ToString(inv)}"));
            sb.AppendLine(ReportLine("K-means labels available", (_kmeansLabels?.Count ?? 0).ToString(inv)));


            // --- Export ---
            sb.AppendLine();
            sb.AppendLine("PLP export");
            sb.AppendLine("----------");
            sb.AppendLine(ReportLine("Description", options.Description));
            sb.AppendLine(ReportLine("Primary label", PLPExportService.DescribeLabelMode(options.PrimaryLabelMode)));
            sb.AppendLine(ReportLine("Secondary label", PLPExportService.DescribeLabelMode(options.SecondaryLabelMode)));
            sb.AppendLine(ReportLine("Runs exported", summary.TotalRuns.ToString(inv)));
            sb.AppendLine(ReportLine("Runs skipped", summary.SkippedRuns.ToString(inv)));

            if (summary.SkippedRuns > 0)
                sb.AppendLine(ReportLine("Skip reason", summary.SkipReason));

            if (options.CellTypeMergeMap != null && options.CellTypeMergeMap.Count > 0)
            {
                sb.AppendLine(ReportLine("Cell type merges", options.CellTypeMergeMap.Count.ToString(inv)));
                foreach (var merge in options.CellTypeMergeMap.OrderBy(m => m.Key, StringComparer.OrdinalIgnoreCase))
                    sb.AppendLine($"    {merge.Key} -> {merge.Value}");
            }

            if (summary.ClassNameConflict != null)
                sb.AppendLine(ReportLine("Class names", summary.ClassNameConflict));

            // Each class name with the label pair it stands for, so a name whose labels hold "_" reads back to one pair.
            sb.AppendLine(ReportLine("Classes", summary.ClassBreakdown.Count.ToString(inv)));
            foreach (var cls in summary.ClassBreakdown.OrderBy(c => c.Key, StringComparer.OrdinalIgnoreCase))
            {
                var labels = summary.ClassLabels[cls.Key];
                sb.AppendLine($"    [{cls.Key}]    {cls.Value.ToString(inv)} {Services.CountText.Noun(cls.Value, "run")}    primary: {labels.Primary}    secondary: {labels.Secondary}");
            }

            // --- Run list ---
            sb.AppendLine();
            sb.AppendLine("Runs in this selection");
            sb.AppendLine("----------------------");
            sb.AppendLine("Run\tPrimary\tSecondary\tPlate\tBiological condition\tCell type");

            var labelPairs = PLPExportService.GetRunLabelPairs(
                selectedRuns, _data, options,
                _cellTypePredictions, _rawFileToPlateId, _plateIdToName, _kmeansLabels);

            foreach (var pair in labelPairs.OrderBy(p => p.Run, StringComparer.OrdinalIgnoreCase))
            {
                string plate = null;
                if (_rawFileToPlateId != null && _plateIdToName != null &&
                    _rawFileToPlateId.TryGetValue(pair.Run, out int plateId))
                    _plateIdToName.TryGetValue(plateId, out plate);

                string condition = null;
                if (_data.BiologicalConditionPerFile != null)
                    _data.BiologicalConditionPerFile.TryGetValue(pair.Run, out condition);

                string cellType = null;
                if (_cellTypePredictions != null && _cellTypePredictions.TryGetValue(pair.Run, out var prediction))
                    cellType = prediction?.TopCellType;

                sb.AppendLine(string.Join("\t", new[]
                {
                    pair.Run,
                    pair.Primary ?? "",
                    pair.Secondary ?? "",
                    plate ?? "",
                    condition ?? "",
                    cellType ?? ""
                }));
            }

            return sb.ToString();
        }

        /// <summary>
        /// Where the numbers came from: the search engine and its version, the q limit and the protein filter the data
        /// was read with, the project's FASTA and its SHA-256, the identifications Parallax added and whether they were
        /// kept, and what the protein values are. Two or more Orion results also say that their protein values were not
        /// normalised together. A value the project does not record is marked as such, never filled in.
        /// </summary>
        private async Task AppendSearchRecordAsync(StringBuilder sb, ProjectDatabaseService db, string databasePath)
        {
            string engine = null;
            int orionResults = 0;
            try
            {
                var service = new ParquetDataService(databasePath);
                var records = await service.GetImportRecordsAsync();
                engine = await service.DescribeSearchEnginesAsync();
                orionResults = records.Count(r => string.Equals(r.Engine, SearchEngines.Orion, StringComparison.Ordinal));
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[BuildAnalysisReportAsync] search engines: {ex}");
            }

            sb.AppendLine(ReportLine("Search engine", engine));
            sb.AppendLine(ReportLine("Identification filter", _data.IdentificationFilter));
            await AppendFastaAsync(sb, db);
            sb.AppendLine(ReportLine("Parallax", _data.DescribeParallax()));
            sb.AppendLine(ReportLine("Protein values", _data.ProteinQuantityLabel));
            if (orionResults >= 2)
                sb.AppendLine(ReportLine("Separate searches", OrionSearches.SeparateSearchesNote));
        }

        /// <summary>The FASTA the project reads, by its file name and the SHA-256 of that file. Neither is invented.</summary>
        private static async Task AppendFastaAsync(StringBuilder sb, ProjectDatabaseService db)
        {
            string fastaName = null, sha = null;
            try
            {
                string path = await db.GetFastaPathAsync();
                if (!string.IsNullOrWhiteSpace(path))
                {
                    fastaName = Path.GetFileName(path.Replace('\\', '/').TrimEnd('/'));
                    if (!File.Exists(path))
                        sha = "(file not found)";
                    else
                    {
                        await using var stream = File.OpenRead(path);
                        sha = Convert.ToHexString(await SHA256.HashDataAsync(stream));
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[BuildAnalysisReportAsync] FASTA: {ex}");
                if (fastaName != null) sha = "(could not be read)";
                else fastaName = sha = "(could not be read from the project)";
            }

            sb.AppendLine(ReportLine("FASTA", fastaName));
            sb.AppendLine(ReportLine("FASTA SHA-256", sha));
        }

        /// <summary>Marker for values the app genuinely does not know, so no default is mistaken for a used value.</summary>
        private const string NotRecorded = "(not recorded)";

        /// <summary>
        /// Whether the last load did not read <paramref name="file"/>. The load looks an import up by its file name alone in
        /// the imports folder and lists the names it did not find, or the stored name itself when it has no file name.
        /// </summary>
        private static bool IsMissingImport(string file, IReadOnlyCollection<string> missing) =>
            string.IsNullOrWhiteSpace(file) || missing.Contains(file) || missing.Contains(System.IO.Path.GetFileName(file));

        private static string ReportLine(string name, string value)
        {
            return name.PadRight(30) + (string.IsNullOrWhiteSpace(value) ? NotRecorded : value);
        }

        private static async Task<string> ReadSettingAsync(ProjectDatabaseService db, string key)
        {
            try
            {
                return await db.GetSettingAsync(key) ?? NotRecorded;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[ReadSettingAsync] {key}: {ex}");
                return NotRecorded;
            }
        }

        /// <summary>
        /// An empty or absent checkbox set means "no restriction" everywhere in IsRunChecked, so it must not
        /// be reported as "nothing kept".
        /// </summary>
        private static string DescribeSet(HashSet<string> values)
        {
            if (values == null || values.Count == 0)
                return "all (no restriction)";

            return string.Join(", ", values.OrderBy(v => v, StringComparer.OrdinalIgnoreCase));
        }

        private static string GetApplicationVersion()
        {
            return Environment.GetEnvironmentVariable("ClickOnce_CurrentVersion")
                ?? System.Reflection.Assembly.GetExecutingAssembly().GetName().Version?.ToString()
                ?? "?";
        }

        private static string WrapReportInHtml(string reportText, IReadOnlyList<string> proteinFilterMethods)
        {
            string escaped = TextEscape.Markup(reportText);

            var sb = new StringBuilder();
            sb.AppendLine("<!DOCTYPE html>");
            sb.AppendLine("<html><head><meta charset=\"utf-8\" />");
            sb.AppendLine("<title>SCPBrowser analysis report</title>");
            sb.AppendLine("<style>body{background:#f8fafc;color:#1e293b;font-family:'Segoe UI',Arial,sans-serif;margin:24px;}"
                + "pre{background:#ffffff;border:1px solid #e2e8f0;border-radius:6px;padding:20px;"
                + "font-family:Consolas,'Courier New',monospace;font-size:13px;line-height:1.45;white-space:pre-wrap;}</style>");
            sb.AppendLine("</head><body>");
            foreach (string method in proteinFilterMethods)
                sb.AppendLine("<p class=\"protein-filters\">" + TextEscape.Markup(method) + "</p>");
            sb.AppendLine("<pre>" + escaped + "</pre>");
            sb.AppendLine("</body></html>");

            return sb.ToString();
        }

        private void CloseButton_Click(object sender, RoutedEventArgs e)
        {
            this.Visibility = Visibility.Collapsed;
        }
    }
}
