using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Controls;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using BioTessera.Core.Generation;

namespace SCPBrowser
{
    public partial class PeptideTicControl : UserControl
    {
        private ProteomicsData _currentData;
        private bool _isInitialized = false;
        // The labels as shown: derived from _storedPredictions at the current confidence threshold, never edited in place.
        private Dictionary<string, CellTypePredictionResult> _cellTypePredictions;
        // The labels as classified, handed in by SetCellTypePredictions and never changed here.
        private Dictionary<string, CellTypePredictionResult> _storedPredictions;
        private Dictionary<string, Color> _cellTypeColorMap;
        // The selection the plot last told (see ScatterPlot_SelectionChanged); null until it told one for the data shown.
        private List<DataPoint> _currentSelectedPoints;
        private Dictionary<string, int> _runNameToRawFileId = new Dictionary<string, int>();
        private HashSet<string> _excludedRunNames = new HashSet<string>();
        private Dictionary<string, Color> _plateColorMap;
        private Dictionary<string, Color> _bioConditionColorMap;

        private HashSet<string> _checkedBioConditions = new HashSet<string>();
        private HashSet<string> _checkedCellTypes = new HashSet<string>();
        private bool _suppressCheckboxEvents = false;
        private bool _suppressSettingsSave = false;
        // The confidence thresholds the labels are shown under; the slider shows and saves the one of the scale they are read on.
        private ConfidenceThresholds _thresholds;
        private bool _sliderOnPercentile;

        /// <summary>The confidence thresholds the labels are shown under: the share threshold and the Profile margin-percentile one.</summary>
        public ConfidenceThresholds ConfidenceThresholds => _thresholds;

        public event EventHandler CellTypePredictionsRequested;
        public event EventHandler SelectionChangedForBioTessera;
        public event EventHandler<string> BioTesseraCellClicked;
        private bool _bioTesseraUsesKMeans;
        private string? _moduleName;
        public event EventHandler<RunInclusionChangedEventArgs> RunInclusionChanged;
        public event EventHandler<double> ContaminantRatioCutoffChanged;
        public event EventHandler ClearAllExclusionsRequested;
        public event EventHandler ExportDiagnosticsRequested;
        private bool _isLassoActive = false;
        private List<HvpResult> _hvpResults;

        /// <summary>
        /// Set when the HVP filter was requested but no protein could be scored (VST did not run), so the filter
        /// was bypassed and ALL proteins were used. Surfaced in the plot header — otherwise the plot would claim a
        /// highly-variable selection that is really just the full protein set.
        /// </summary>
        private bool _hvpUnscored;
        private Dictionary<string, int> _plateMappingPerFile;
        private readonly Dictionary<int, string> _plateIdToName = new Dictionary<int, string>();

        /// <summary>Reason the last automatic classification failed; shown in the header until predictions arrive.</summary>
        private string _classificationFailure;
        /// <summary>Reason the last redraw failed; shown in the header until a redraw succeeds.</summary>
        private string _drawFailure;
        /// <summary>Options of the last header, so a failure reported later can rebuild it.</summary>
        private ScatterPlotOptions _lastHeaderOptions;
        private HashSet<string> _checkedPlates = new HashSet<string>();
        private ProjectDatabaseService _databaseService;
        private DimensionReductionSettings? _dimRedSettings;
        private HashSet<string> _contaminantRatioExcludedRuns = new HashSet<string>();
        private double _lastAppliedContaminantCutoff = 1.0;

        public HashSet<string> CheckedBioConditions => _checkedBioConditions;
        public HashSet<string> CheckedCellTypes => _checkedCellTypes;
        public HashSet<string> CheckedPlates => _checkedPlates;

        // The values the user has unticked, per legend category. Every other value is ticked, including values that
        // appear later (a condition imported afterwards, a cell type from a new classification), so "all ticked" is an
        // empty unticked set: stated, never inferred from an empty ticked set. The ticked sets above are derived from
        // these on every refresh and are what the plot applies; an empty ticked set means none is ticked.
        private readonly HashSet<string> _untickedCellTypes = new(StringComparer.Ordinal);
        private readonly HashSet<string> _untickedBioConditions = new(StringComparer.Ordinal);
        private readonly HashSet<string> _untickedPlates = new(StringComparer.Ordinal);

        // A project saved before the unticked values were kept stored the ticked values instead. Those lists wait here
        // until the category's values are known, and are then turned into unticked values and saved in the new form.
        private HashSet<string> _restoredTickedCellTypes;
        private HashSet<string> _restoredTickedBioConditions;
        private HashSet<string> _restoredTickedPlates;

        /// <summary>Setting keys of the unticked values (escaped lists, see <see cref="SerializeLegendValues"/>).</summary>
        public const string UntickedCellTypesKey = "UntickedCellTypes";
        public const string UntickedBioConditionsKey = "UntickedBioConditions";
        public const string UntickedPlatesKey = "UntickedPlates";

        private HashSet<string> UntickedOf(HashSet<string> ticked) =>
            ReferenceEquals(ticked, _checkedCellTypes) ? _untickedCellTypes
            : ReferenceEquals(ticked, _checkedPlates) ? _untickedPlates
            : _untickedBioConditions;

        private HashSet<string> RestoredTickedOf(HashSet<string> ticked) =>
            ReferenceEquals(ticked, _checkedCellTypes) ? _restoredTickedCellTypes
            : ReferenceEquals(ticked, _checkedPlates) ? _restoredTickedPlates
            : _restoredTickedBioConditions;

        private void SetRestoredTicked(HashSet<string> ticked, HashSet<string> value)
        {
            if (ReferenceEquals(ticked, _checkedCellTypes)) _restoredTickedCellTypes = value;
            else if (ReferenceEquals(ticked, _checkedPlates)) _restoredTickedPlates = value;
            else _restoredTickedBioConditions = value;
        }

        private IEnumerable<HashSet<string>> TickedSets => new[] { _checkedCellTypes, _checkedBioConditions, _checkedPlates };

        /// <summary>Every value of every category ticked (new data, Select All).</summary>
        private void TickAll()
        {
            foreach (var ticked in TickedSets)
            {
                UntickedOf(ticked).Clear();
                SetRestoredTicked(ticked, null);
            }
        }

        /// <summary>Every value shown in every category unticked (Clear Selection, an emptied selection).</summary>
        private void UntickAllShown()
        {
            foreach (var ticked in TickedSets)
            {
                UntickedOf(ticked).UnionWith(LegendValues(ticked));
                SetRestoredTicked(ticked, null);
            }
        }

        /// <summary>The values a legend category can show now.</summary>
        private List<string> LegendValues(HashSet<string> set)
        {
            // A label on a run that the colours do not name has no box: nobody can have unticked it, so it counts as shown.
            if (ReferenceEquals(set, _checkedCellTypes))
                return (_cellTypeColorMap?.Keys ?? Enumerable.Empty<string>())
                    .Union((_cellTypePredictions?.Values ?? Enumerable.Empty<CellTypePredictionResult>()).Select(p => p?.TopCellType).Where(t => !string.IsNullOrEmpty(t)))
                    .ToList();
            if (ReferenceEquals(set, _checkedPlates))
                return _plateMappingPerFile != null ? GeneratePlateColorMap().Keys.ToList() : new List<string>();
            return _currentData?.BiologicalConditionPerFile?.Values
                .Where(c => !string.IsNullOrEmpty(c)).Distinct().ToList() ?? new List<string>();
        }

        /// <summary>
        /// Makes each ticked set hold the values its category can show now, less the unticked ones. The sets are shared
        /// with the plot's options, so they are filled in place. A ticked list restored from an older project becomes
        /// unticked values here, once the category has values, and the new form is saved: the task returned is that save
        /// (a completed one when nothing was converted).
        /// </summary>
        private Task SyncTickedSets()
        {
            var migrated = new List<HashSet<string>>();
            foreach (var ticked in TickedSets)
            {
                var values = LegendValues(ticked);
                var unticked = UntickedOf(ticked);
                var restored = RestoredTickedOf(ticked);
                if (restored != null && values.Count > 0)
                {
                    unticked.Clear();
                    unticked.UnionWith(values.Where(v => !restored.Contains(v)));
                    SetRestoredTicked(ticked, null);
                    migrated.Add(ticked);
                }

                ticked.Clear();
                foreach (var value in values)
                    if (!unticked.Contains(value))
                        ticked.Add(value);
            }
            return migrated.Count > 0 ? SaveLegendCategoriesAsync(migrated) : Task.CompletedTask;
        }

        /// <summary>The setting keys of one legend category: its unticked values, and the ticked list older versions read.</summary>
        private (string Unticked, string OldTicked) LegendKeysOf(HashSet<string> ticked) =>
            ReferenceEquals(ticked, _checkedCellTypes) ? (UntickedCellTypesKey, "CheckedCellTypes")
            : ReferenceEquals(ticked, _checkedPlates) ? (UntickedPlatesKey, "CheckedPlates")
            : (UntickedBioConditionsKey, "CheckedBioConditions");

        /// <summary>
        /// Writes the legend keys of the given categories and nothing else: a category whose older ticked list is still
        /// waiting for its values is skipped, so neither its new key nor its old list is written over before it has
        /// been converted.
        /// </summary>
        private async Task SaveLegendKeysAsync(IEnumerable<HashSet<string>> categories)
        {
            if (_databaseService == null) return;
            // The project and the texts are taken before the first wait: another project opened during one would otherwise
            // get this one's ticks, or this one the ticks of the other.
            var database = _databaseService;
            var texts = new List<KeyValuePair<string, string>>();
            foreach (var ticked in categories.ToList())
            {
                if (RestoredTickedOf(ticked) != null)
                    continue;
                var (untickedKey, oldKey) = LegendKeysOf(ticked);
                texts.Add(new(untickedKey, SerializeLegendValues(UntickedOf(ticked))));
                // The ticked list in the form older versions of the app read.
                texts.Add(new(oldKey, string.Join(",", ticked)));
            }
            foreach (var (key, text) in texts)
                await database.SetSettingAsync(key, text);
        }

        /// <summary>
        /// Saves the categories an older project's lists were just converted for; no other setting. A failure is logged:
        /// the lists are converted again at the next open.
        /// </summary>
        private async Task SaveLegendCategoriesAsync(IEnumerable<HashSet<string>> categories)
        {
            try
            {
                await SaveLegendKeysAsync(categories);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[SaveLegendCategoriesAsync] {ex}");
            }
        }

        /// <summary>After the user ticks or unticks one value in the legend.</summary>
        private void NoteLegendTick(HashSet<string> ticked, string value, bool isTicked)
        {
            if (isTicked)
                UntickedOf(ticked).Remove(value);
            else
                UntickedOf(ticked).Add(value);
        }

        /// <summary>A list of legend values for a setting: each value escaped, so a name holding a comma stays one value.</summary>
        public static string SerializeLegendValues(IEnumerable<string> values) =>
            string.Join(",", values.OrderBy(v => v, StringComparer.Ordinal).Select(Uri.EscapeDataString));

        /// <summary>Reads a list written by <see cref="SerializeLegendValues"/>.</summary>
        public static HashSet<string> ParseLegendValues(string text) =>
            new(string.IsNullOrEmpty(text)
                    ? Enumerable.Empty<string>()
                    : text.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(Uri.UnescapeDataString),
                StringComparer.Ordinal);

        /// <summary>
        /// Restores the legend saved with the project: the unticked values when the project has them, otherwise the
        /// ticked lists older versions wrote (an empty list meant all ticked), which are converted once the values are
        /// known. Values imported after the save are therefore ticked.
        /// </summary>
        public async Task RestoreLegendStateAsync(ProjectDatabaseService db)
        {
            if (db == null) return;

            // Each category on its own: its unticked values when they were saved, otherwise the ticked list an older
            // version wrote (comma separated and unescaped), otherwise nothing (all ticked).
            var saved = new List<(HashSet<string> Ticked, string Unticked, string OldTicked)>();
            foreach (var ticked in TickedSets.ToList())
            {
                var (untickedKey, oldKey) = LegendKeysOf(ticked);
                string unticked = await db.GetSettingAsync(untickedKey);
                string old = unticked == null ? await db.GetSettingAsync(oldKey) : null;
                saved.Add((ticked, unticked, old));
            }

            Task conversionSaved;
            _suppressCheckboxEvents = true;
            try
            {
                foreach (var (ticked, untickedText, oldText) in saved)
                {
                    var unticked = UntickedOf(ticked);
                    if (untickedText != null)
                    {
                        SetRestoredTicked(ticked, null);
                        unticked.Clear();
                        unticked.UnionWith(ParseLegendValues(untickedText));
                    }
                    else if (oldText != null)
                    {
                        // An empty list meant "all ticked"; a non-empty one is exactly what was ticked, converted once
                        // the category's values are known.
                        var oldList = new HashSet<string>(oldText.Split(',').Where(v => !string.IsNullOrEmpty(v)), StringComparer.Ordinal);
                        unticked.Clear();
                        SetRestoredTicked(ticked, oldList.Count == 0 ? null : oldList);
                    }
                    else
                    {
                        // Nothing saved for this category in this project: all ticked, whatever an earlier project left.
                        SetRestoredTicked(ticked, null);
                        unticked.Clear();
                    }
                }
                conversionSaved = SyncTickedSets();
            }
            finally
            {
                _suppressCheckboxEvents = false;
            }
            ScatterPlot.UpdateSelectionWithFilters(_checkedCellTypes, _checkedBioConditions, _checkedPlates, userInteraction: false);
            await conversionSaved;
        }

        /// <summary>Saves the legend's ticks and Hide grey dots with the project. A failure is logged.</summary>
        private async Task SaveCheckedStatesAsync()
        {
            try
            {
                if (_databaseService == null) return;
                var database = _databaseService;
                string hideGrey = (HideGreyDotsCheckBox.IsChecked == true).ToString();
                await SaveLegendKeysAsync(TickedSets);
                // Persisted with the checked sets because it belongs to the same decision: together they define
                // WHICH cells the embedding is built from, so restoring one without the other would reopen the
                // project showing a different cohort than the user left it in.
                await database.SetSettingAsync("HideGreyDots", hideGrey);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[SaveCheckedStatesAsync] {ex}");
            }
        }

        /// <summary>Saves the legend colours of the three categories with the project. A failure is logged.</summary>
        private async Task SaveColorMapsAsync()
        {
            try
            {
                if (_databaseService == null) return;

                var database = _databaseService;
                string cellTypes = ColorMapper.FormatSavedColors(_cellTypeColorMap), conditions = ColorMapper.FormatSavedColors(_bioConditionColorMap),
                    plates = ColorMapper.FormatSavedColors(_plateColorMap);
                await database.SetSettingAsync("CellTypeColors", cellTypes);
                await database.SetSettingAsync("BioConditionColors", conditions);
                await database.SetSettingAsync("PlateColors", plates);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[SaveColorMapsAsync] {ex}");
            }
        }

        public void RestoreColorMaps(string cellTypeColors, string bioConditionColors, string plateColors)
        {
            var ct = ColorMapper.ParseSavedColors(cellTypeColors);
            var bc = ColorMapper.ParseSavedColors(bioConditionColors);
            var pl = ColorMapper.ParseSavedColors(plateColors);

            // Merge saved colors over generated defaults - only override keys that exist in both
            if (ct.Count > 0 && _cellTypeColorMap != null)
                foreach (var kvp in ct)
                    if (_cellTypeColorMap.ContainsKey(kvp.Key))
                        _cellTypeColorMap[kvp.Key] = kvp.Value;

            if (bc.Count > 0)
            {
                // Ensure bio condition map is initialized before merging
                GenerateBioConditionColorMap();
                if (_bioConditionColorMap != null)
                    foreach (var kvp in bc)
                        if (_bioConditionColorMap.ContainsKey(kvp.Key))
                            _bioConditionColorMap[kvp.Key] = kvp.Value;
            }

            if (pl.Count > 0 && _plateColorMap != null)
                foreach (var kvp in pl)
                    if (_plateColorMap.ContainsKey(kvp.Key))
                        _plateColorMap[kvp.Key] = kvp.Value;
        }

        public void RefreshCheckboxUI()
        {
            var selectedItem = ColorModeComboBox.SelectedItem as ComboBoxItem;
            string colorMode = selectedItem?.Tag?.ToString() ?? "TargetRatio";

            _suppressCheckboxEvents = true;
            try
            {
                switch (colorMode)
                {
                    case "CellType":
                        PopulateCellTypeCheckboxes();
                        break;
                    case "Plate":
                        PopulatePlateCheckboxes();
                        break;
                    case "BioCondition":
                        PopulateBioConditionCheckboxes();
                        break;
                }
            }
            finally
            {
                _suppressCheckboxEvents = false;
            }
        }

        /// <summary>Rebuilds the legend and redraws the Explorer with everything a project restore set on it; called once, at the end of the restore.</summary>
        public void RefreshAfterRestore()
        {
            RefreshCheckboxUI();
            if (_currentData != null && _isInitialized)
                RefreshChart();
        }

        /// <summary>
        /// Restores the "Hide Grey Dots" state saved with the project. Applied without firing the change handler,
        /// because the caller restores this during project load and the chart is drawn afterwards anyway -
        /// letting the handler run here would kick off a redundant embedding recompute mid-load.
        /// </summary>
        /// <summary>
        /// Restores the view mode (Peptides vs TIC / PCA / UMAP) and the Color-by mode saved with the project.
        ///
        /// Without this the Explorer always reopened on Peptides vs TIC coloured by biological condition, so a
        /// project saved showing a UMAP came back looking like a completely different analysis and the user had
        /// to rebuild the view by hand every session.
        /// </summary>
        public void RestoreViewState(string viewMode, string colorMode)
        {
            _suppressCheckboxEvents = true;
            try
            {
                if (!string.IsNullOrEmpty(viewMode))
                    SelectComboByTag(ViewModeComboBox, viewMode);
                if (!string.IsNullOrEmpty(colorMode))
                {
                    // Only adopt a mode whose item is actually usable; cell-type colouring stays disabled until
                    // classifications exist, and silently selecting a disabled item would strand the Explorer.
                    foreach (var obj in ColorModeComboBox.Items)
                        if (obj is ComboBoxItem it && string.Equals(it.Tag?.ToString(), colorMode,
                                StringComparison.OrdinalIgnoreCase) && it.IsEnabled)
                        {
                            ColorModeComboBox.SelectedItem = it;
                            break;
                        }
                }
            }
            finally
            {
                _suppressCheckboxEvents = false;
            }
        }

        /// <summary>Writes the current view and colour mode to the project so the session can be resumed.</summary>
        public async Task PersistViewStateAsync()
        {
            if (_databaseService == null) return;
            var database = _databaseService;
            string vm = (ViewModeComboBox?.SelectedItem as ComboBoxItem)?.Tag?.ToString();
            string cm = CurrentColoringMode();
            if (!string.IsNullOrEmpty(vm)) await database.SetSettingAsync("ViewMode", vm);
            if (!string.IsNullOrEmpty(cm)) await database.SetSettingAsync("ColorMode", cm);
        }

        /// <summary>
        /// Shows the contaminant-ratio cutoff saved with the project on the slider as the cutoff already in force: the load
        /// sets it on the filter service before its one filter pass, so moving the slider here starts no pass of its own.
        /// 1.0 (100%) means no cutoff.
        /// </summary>
        public void RestoreContaminantCutoff(double cutoff)
        {
            double percent = Math.Clamp(cutoff, 0.0, 1.0) * 100.0;
            // Recorded as applied first, so the slider's change handler finds nothing to apply and starts no debounced pass.
            _lastAppliedContaminantCutoff = percent / 100.0;
            if (Math.Abs(ContaminantCutoffSlider.Value - percent) > 0.01)
                ContaminantCutoffSlider.Value = percent;
        }

        public void RestoreHideGreyDots(bool hide)
        {
            _suppressCheckboxEvents = true;
            try
            {
                HideGreyDotsCheckBox.IsChecked = hide;
                ScatterPlot.SetHideUnselected(hide);
            }
            finally
            {
                _suppressCheckboxEvents = false;
            }
        }

        public PeptideTicControl()
        {
            InitializeComponent();
            // A click outside closes this popup without Apply. Put the values in force back, so the next open
            // does not show a number that was never applied.
            DimRedSettingsPopup.Closed += (_, _) =>
                ApplySettingsToUI(_dimRedSettings ?? Models.DimensionReductionSettings.CreateDefaults());
            PlotGroupBox.SizeChanged += (_, e) => PlotHeaderPanel.MaxWidth = Math.Max(120, e.NewSize.Width - 32);

            ScatterPlot.SelectionChanged += ScatterPlot_SelectionChanged;
            ScatterPlot.PointClicked += ScatterPlot_PointClicked;
            ScatterPlot.RedrawRequested += (_, _) => RefreshChart();
            ScatterPlot.ExportInfoProvider = BuildExportInfo;
            SelectedPointsGridPanel.GridSelectionChanged += SelectedPointsGridPanel_GridSelectionChanged;

            SelectedPointsGridPanel.RunInclusionChanged += SelectedPointsGridPanel_RunInclusionChanged;
            SelectedPointsGridPanel.ClearAllExclusionsRequested += SelectedPointsGridPanel_ClearAllExclusionsRequested;

            GuidedWeightSlider.ValueChanged += (s, e) =>
                GuidedWeightLabel.Text = GuidedWeightSlider.Value.ToString("F2");
            GuidedEmbeddingCheckBox.Checked += (s, e) =>
                GuidedWeightSlider.IsEnabled = true;
            GuidedEmbeddingCheckBox.Unchecked += (s, e) =>
                GuidedWeightSlider.IsEnabled = false;

            _thresholds = ConfidenceThresholds.WithShare(Settings.Default.ClassificationConfidenceThreshold);
            ConfidenceThresholdSlider.Value = _thresholds.Share;
            ConfidenceThresholdLabel.Text = ConfidenceThresholds.Format(_thresholds.Share, percentile: false);
            _confidenceSliderDebounce = new SliderDebouncer(
                ConfidenceThresholdSlider, TimeSpan.FromMilliseconds(250), CommitConfidenceThreshold);

            // One source for the limits: what the tooltips say is what Apply does, and every k offered has its colours.
            var standard = DimensionReductionSettings.CreateDefaults();
            foreach (var box in SettingsBoxes)
                box.Box.ToolTip = $"{box.Box.ToolTip}\nRange: {box.Range}. Default: {SettingsBox.Write(box.Get(standard))}.".TrimStart();
            KValueBox.Maximum = _clusterPalette.Length;

            _isInitialized = true;
        }

        public void SetPlateColorMap(Dictionary<string, Color> colorMap)
        {
            _plateColorMap = colorMap;
        }

        /// <summary>
        /// Updates the plate color map and refreshes the chart and legend.
        /// Called when the user changes a plate color via the PlateFilterControl.
        /// </summary>
        /// <summary>Takes the plates' colours, redraws with them, and saves them; the task ends once they are saved.</summary>
        public async Task UpdatePlateColors(Dictionary<string, Color> colorMap)
        {
            _plateColorMap = colorMap;

            if (_currentData == null || !_isInitialized)
                return;

            // Rebuild legend checkboxes with updated colors
            var selectedColorItem = ColorModeComboBox.SelectedItem as ComboBoxItem;
            string colorMode = selectedColorItem?.Tag?.ToString() ?? "TargetRatio";
            if (colorMode == "Plate")
            {
                PopulatePlateCheckboxes();
            }

            RefreshChart();
            await SaveColorMapsAsync();
        }

        private void ViewModeComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!_suppressCheckboxEvents)
            {
                _ = PersistViewStateAsync();
                AskForClustersOnNewAxes();
            }
            if (!_isInitialized)
                return;

            var selectedItem = ViewModeComboBox.SelectedItem as ComboBoxItem;
            if (selectedItem == null)
                return;

            string mode = selectedItem.Tag?.ToString() ?? "PeptideTic";

            bool isPcaMode = mode == "PCA";
            bool isUmapMode = mode == "UMAP";
            bool isDimensionalityReduction = isPcaMode || isUmapMode;
            UpdateModuleScoreLegend(isUmapMode);

            // Hide Log-Log scale for PCA/UMAP (doesn't apply)
            LogLogCheckBox.Visibility = isDimensionalityReduction ? Visibility.Collapsed : Visibility.Visible;

            // Batch Correction stays enabled regardless of view mode (sticky toggle)

            // Enable dim reduction settings button always (controls view modes & feature selection)
            DimRedSettingsButton.IsEnabled = true;

            // Enable guided embedding only if cell type predictions exist
            bool hasClassifications = _cellTypePredictions != null && _cellTypePredictions.Count > 0;
            // Guidance saved with a project whose labels are gone can still be turned off.
            GuidedEmbeddingCheckBox.IsEnabled = hasClassifications || GuidedEmbeddingCheckBox.IsChecked == true;
            GuidedWeightSlider.IsEnabled = hasClassifications && GuidedEmbeddingCheckBox.IsChecked == true;

            // Show Loadings button only in PCA mode
            ShowLoadingsButton.Visibility = isPcaMode ? Visibility.Visible : Visibility.Collapsed;
            ShowLoadingsButton.IsEnabled = isPcaMode;

            // Update header text
            if (isPcaMode)
            {
                PlotGroupBoxHeader.Text = "PCA - Principal Component Analysis";
            }
            else if (isUmapMode)
            {
                PlotGroupBoxHeader.Text = "UMAP - Uniform Manifold Approximation and Projection";
            }
            else
            {
                PlotGroupBoxHeader.Text = XyAxisLabel();
            }

            if (_currentData != null)
            {
                RefreshChart();
            }
        }

        /// <summary>
        /// Sets the HVP results for use in PCA/UMAP dimensionality reduction
        /// </summary>
        public void SetHvpResults(List<HvpResult> hvpResults)
        {
            _hvpResults = hvpResults;
        }

        /// <summary>
        /// Sets each run's plate id (batch correction uses it as the batch) and each plate id's name, both taken from
        /// the filter service, so the Explorer puts a run on the same plate as the histogram does.
        /// </summary>
        public void SetPlateMapping(Dictionary<string, int> plateMapping, IReadOnlyDictionary<int, string> plateIdToName)
        {
            _plateMappingPerFile = plateMapping ?? new Dictionary<string, int>();
            _plateIdToName.Clear();
            if (plateIdToName != null)
                foreach (var kvp in plateIdToName)
                    _plateIdToName[kvp.Key] = kvp.Value;
        }

        /// <summary>The plate name of each run, as the Explorer colours, filters and lists it.</summary>
        public Dictionary<string, string> GetPlateNamePerRun() => GeneratePlatePerFile();

        /// <summary>
        /// Name shown for a plate id: its registered name, or "Plate {id}" when the id has none (the rule the
        /// histogram legend uses).
        /// </summary>
        public static string PlateDisplayName(int plateId, IReadOnlyDictionary<int, string> plateIdToName) =>
            plateIdToName != null && plateIdToName.TryGetValue(plateId, out var name) ? name : $"Plate {plateId}";

        public void SetContaminantRatioExcludedRuns(HashSet<string> excludedRuns)
        {
            _contaminantRatioExcludedRuns = excludedRuns ?? new HashSet<string>();
        }

        /// <summary>
        /// Sets the excluded run names (loaded from database on project open). The labels shown are those of the runs not
        /// excluded, so they are derived again.
        /// </summary>
        public void SetExcludedRuns(HashSet<string> excludedRunNames)
        {
            _exclusionReasons = null;
            _excludedRunNames = excludedRunNames ?? new HashSet<string>();
            if (_storedPredictions != null && _cellTypePredictions != null)
                ShowLabels();
        }

        /// <summary>As above, with the reason the project holds for each run, for the tooltip and the Excluded Runs tab.</summary>
        public void SetExcludedRuns(IReadOnlyDictionary<string, string> storedExclusions)
        {
            SetExcludedRuns(storedExclusions == null
                ? new HashSet<string>()
                : new HashSet<string>(storedExclusions.Keys, StringComparer.Ordinal));
            _exclusionReasons = storedExclusions;
        }

        private IReadOnlyDictionary<string, string> _exclusionReasons;

        /// <summary>
        /// Derives the labels shown from three inputs, in this order: the stored labels, the confidence thresholds (a cell
        /// below the one that acts on it shown as such, see ConfidenceThresholdView), and the runs not excluded (an
        /// excluded run keeps its stored label but is not counted).
        /// </summary>
        private void ShowLabels()
        {
            var shown = ConfidenceThresholdView.Apply(_storedPredictions, _thresholds);
            _cellTypePredictions = shown?.Where(p => !_excludedRunNames.Contains(p.Key)).ToDictionary(p => p.Key, p => p.Value, shown.Comparer);
        }

        /// <summary>
        /// Sets the mapping from run names to raw file IDs for exclusion tracking
        /// </summary>
        public void SetRawFileIdMapping(Dictionary<string, int> mapping)
        {
            _runNameToRawFileId = mapping ?? new Dictionary<string, int>();
        }

        /// <summary>How a project's embedding settings are read; a test replaces it on its own control to hold a read back.</summary>
        private Func<ProjectDatabaseService, Task<DimensionReductionSettings>> _loadEmbeddingSettings = DimensionReductionSettings.LoadAsync;

        /// <summary>
        /// Sets the database service for loading/saving dim reduction settings, and applies the settings, confidence
        /// threshold and cluster labels it holds. Call this after project open, before UpdateChart, and await it: the
        /// task ends once all of them are in place, and a read that fails fails the task, for the caller to report.
        /// Every write after a wait first checks that <paramref name="db"/> is still the Explorer's database: when
        /// another project came in, or this one was reset, while a read ran, what was read belongs to the project that
        /// went and is dropped.
        /// </summary>
        public async Task SetDatabaseService(ProjectDatabaseService db)
        {
            if (!ReferenceEquals(_databaseService, db))
                _persistedClusterLabels = null;
            _databaseService = db;
            var settings = await _loadEmbeddingSettings(db);
            if (!ReferenceEquals(_databaseService, db))
                return;
            _dimRedSettings = settings;
            ApplySettingsToUI(_dimRedSettings);

            if (db != null)
            {
                var confStr = await db.GetSettingAsync("ClassificationConfidenceThreshold");
                double percentile = await ConfidenceThresholds.ReadPercentileAsync(db);
                bool showUnassigned = await ConfidenceThresholds.ReadShowUnassignedAsync(db);
                if (!ReferenceEquals(_databaseService, db))
                    return;
                double share = confStr != null && PersistedNumber.TryRead(confStr, out double conf) ? conf : _thresholds.Share;
                bool choiceChanged = _thresholds.ShowUnassigned != showUnassigned;
                _thresholds = new ConfidenceThresholds(share, percentile, showUnassigned);
                ShowUnassignedChoice(showUnassigned);
                ShowThresholdScale(_storedPredictions);
                // Labels already on screen when the project's choice arrives are shown again under it.
                if (choiceChanged && _storedPredictions is { Count: > 0 })
                    ApplyConfidenceThreshold(ConfidenceThresholdSlider.Value);

                // Load any persisted k-means classification so the Selected Points "Cluster" column is populated
                // on reopen, before the user re-runs k-means.
                var clusterLabels = await db.LoadKMeansLabelsAsync();
                var clusterBasis = await db.LoadKMeansBasisAsync();
                string savedK = await db.GetSettingAsync(KMeansKKey);
                if (ReferenceEquals(_databaseService, db))
                {
                    _persistedClusterLabels = clusterLabels;
                    _clusterBasis = clusterBasis?.Basis ?? "";
                    // A project from before k was saved has the k its clusters were made with.
                    ShowK(PersistedNumber.TryRead(savedK, out int k) ? k : clusterBasis?.K ?? DefaultK);
                    if (CurrentColoringMode() == "KMeans" && !_clusteringAsked)
                        ShowStoredClusters();
                    if (CurrentColoringMode() == "KMeans")
                        SelectionChangedForBioTessera?.Invoke(this, EventArgs.Empty);
                }
            }
        }

        /// <summary>
        /// Initializes the Protein Coverage panel with the data sources it needs.
        /// </summary>
        public void InitializeProteinCoverage(
            string fastaPath,
            List<string> parquetPaths,
            Dictionary<string, FastaParserService.ProteinAnnotation> annotations,
            string? projectDbPath = null)
        {
            if (_currentData == null)
                return;

            ProteinCoveragePanel.Initialize(
                fastaPath,
                parquetPaths,
                _currentData,
                annotations,
                () => GetSelectedRunNames(),
                projectDbPath);
        }

        /// <summary>
        /// Fills the boxes of the settings card, and nothing else: what they show is in force only once Apply or Refresh
        /// takes it (<see cref="TakeSettingsFromPopup"/>), the number of highly variable proteins included.
        /// </summary>
        private void FillSettingsCard(DimensionReductionSettings s)
        {
            ZScaleCheckBox.IsChecked = s.ZScoreScale;
            ObservedScalingCheckBox.IsChecked = s.ScaleOnObservedValues;
            ObservedCombatCheckBox.IsChecked = s.CombatOnObservedValues;
            MeasuredStepsCheckBox.IsChecked = s.AllStepsOnMeasuredValues;
            FastPcaCheckBox.IsChecked = s.FastPca;
            foreach (var box in SettingsBoxes)
                box.Box.Text = SettingsBox.Write(box.Get(s));
            ShowSettingsProblem("");
            SelectComboByTag(UmapEngineComboBox, ((int)s.UmapEngine).ToString());
            UpdateUmapEngineControls();
            GuidedEmbeddingCheckBox.IsChecked = s.UseGuidedEmbedding;
            GuidedWeightSlider.Value = s.GuidedWeight;
            GuidedWeightLabel.Text = s.GuidedWeight.ToString("F2");
            ShowPcaViewCheckBox.IsChecked = s.ShowPcaView;
            UseHvpCheckBox.IsChecked = s.UseHvpFilter;
            RegressDepthCheckBox.IsChecked = s.RegressDepth;
            SelectComboByTag(NormalizationComboBox, ((int)s.Normalization).ToString());
            SelectComboByTag(MissingValuesComboBox, ((int)s.MissingValues).ToString());

            // Enable/disable HVP count controls
            bool hvpActive = s.UseHvpFilter;
            HvpCountTextBox.IsEnabled = hvpActive;
            HvpCountUp.IsEnabled = hvpActive;
            HvpCountDown.IsEnabled = hvpActive;
        }

        /// <summary>
        /// Shows settings that are in force: in the boxes of the settings card, and outside it in the list of views and the
        /// Batch Correction box, which act at once when the user changes them and must not when they are set from here.
        /// </summary>
        private void ApplySettingsToUI(DimensionReductionSettings s)
        {
            if (s == null) return;
            FillSettingsCard(s);
            PcaViewItem.Visibility = s.ShowPcaView ? Visibility.Visible : Visibility.Collapsed;
            _settingBatchCorrection = true;
            try { BatchCorrectionCheckBox.IsChecked = s.ApplyBatchCorrection; }
            finally { _settingBatchCorrection = false; }
        }

        private bool _settingBatchCorrection;

        /// <summary>Selects the item whose Tag matches, leaving the selection unchanged if none does.</summary>
        private static void SelectComboByTag(System.Windows.Controls.ComboBox combo, string tag)
        {
            if (combo == null) return;
            foreach (var obj in combo.Items)
                if (obj is System.Windows.Controls.ComboBoxItem item &&
                    string.Equals(item.Tag?.ToString(), tag, StringComparison.Ordinal))
                {
                    combo.SelectedItem = item;
                    return;
                }
        }

        private static int ReadComboTag(System.Windows.Controls.ComboBox combo, int fallback)
        {
            if (combo?.SelectedItem is System.Windows.Controls.ComboBoxItem item &&
                int.TryParse(item.Tag?.ToString(), out int v))
                return v;
            return fallback;
        }

        /// <summary>
        /// A box of the settings card that holds a number: its name on the card, the limits Apply keeps it within, whether
        /// it takes whole numbers only, and the setting it shows.
        /// </summary>
        private sealed record SettingsBox(TextBox Box, string Name, bool Whole, double Minimum, double? Maximum,
            Func<DimensionReductionSettings, double> Get, Action<DimensionReductionSettings, double> Set)
        {
            public string Range => Maximum is double maximum ? $"{Write(Minimum)} to {Write(maximum)}" : $"{Write(Minimum)} or more";

            /// <summary>In full: Apply reads the box back, so a value shown rounded would become the rounded one.</summary>
            public static string Write(double value) => value.ToString("0.##########", CultureInfo.InvariantCulture);

            /// <summary>
            /// The number typed. A decimal has a comma or a point, by the program's one rule for typed numbers. False, with
            /// what is wrong with it, for a text that is no number.
            /// </summary>
            public bool TryRead(out double value, out string problem)
            {
                problem = "";
                if (string.IsNullOrWhiteSpace(Box.Text))
                {
                    value = 0;
                    problem = "the box is empty";
                    return false;
                }
                if (Whole)
                {
                    bool read = int.TryParse(Box.Text, out int whole);
                    value = whole;
                    if (!read) problem = $"\"{Box.Text.Trim()}\" is not a whole number this box can take";
                    return read;
                }
                if (TypedNumber.TryRead(Box.Text, CultureInfo.CurrentCulture, out value, out string why))
                    return true;
                problem = why ?? $"\"{Box.Text.Trim()}\" is not a number";
                return false;
            }
        }

        private const int MinHvpCount = 10, MaxHvpCount = 5000;

        private SettingsBox[] SettingsBoxes => _settingsBoxes ??= new SettingsBox[]
        {
            new(MinDetectionTextBox, "Min detection", false, 0, 99, s => s.MinDetectionRate * 100, (s, v) => s.MinDetectionRate = v / 100.0),
            new(SmoothingKTextBox, "kNN smoothing k", true, 0, 200, s => s.SmoothingNeighbors, (s, v) => s.SmoothingNeighbors = (int)v),
            new(SmoothingStepsTextBox, "kNN smoothing steps", true, 1, 5, s => s.SmoothingSteps, (s, v) => s.SmoothingSteps = (int)v),
            new(ClipMaxTextBox, "Clip max", false, 1, null, s => s.ClipMaxValue, (s, v) => s.ClipMaxValue = v),
            new(HvpCountTextBox, "Top HVPs", true, MinHvpCount, MaxHvpCount, s => s.HvpCount, (s, v) => s.HvpCount = (int)v),
            new(PcaComponentsTextBox, "Components", true, 2, 100, s => s.NumPcaComponents, (s, v) => s.NumPcaComponents = (int)v),
            new(PcsForUmapTextBox, "PCs for UMAP", true, 2, 100, s => s.NumPcsForUmap, (s, v) => s.NumPcsForUmap = (int)v),
            new(UmapNeighborsTextBox, "Neighbors", true, 2, 200, s => s.UmapNeighbors, (s, v) => s.UmapNeighbors = (int)v),
            new(UmapSeedTextBox, "Seed", true, 0, null, s => s.UmapSeed, (s, v) => s.UmapSeed = (int)v),
            new(UmapSpreadTextBox, "Spread", false, 0.1, 10, s => s.UmapSpread, (s, v) => s.UmapSpread = v),
            new(UmapMinDistTextBox, "Min dist", false, 0, null, s => s.UmapMinDist, (s, v) => s.UmapMinDist = v),
        };
        private SettingsBox[] _settingsBoxes;

        private void ShowSettingsProblem(string text)
        {
            SettingsProblemText.Text = text;
            SettingsProblemText.Visibility = text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        /// <summary>
        /// The settings the card shows. <paramref name="refused"/> tells the texts that are no number, whose settings stay as
        /// they are in force, and <paramref name="limited"/> the values that were brought within their limits.
        /// </summary>
        private DimensionReductionSettings ReadSettingsFromUI(out List<(SettingsBox Box, string Problem)> refused, out List<string> limited)
        {
            refused = new List<(SettingsBox, string)>();
            limited = new List<string>();

            // Start from the settings currently in force, NOT from factory defaults, for whatever the card does not show.
            var s = _dimRedSettings?.Clone() ?? DimensionReductionSettings.CreateDefaults();
            s.ZScoreScale = ZScaleCheckBox.IsChecked == true;
            s.ScaleOnObservedValues = ObservedScalingCheckBox.IsChecked == true;
            s.CombatOnObservedValues = ObservedCombatCheckBox.IsChecked == true;
            s.AllStepsOnMeasuredValues = MeasuredStepsCheckBox.IsChecked == true;
            s.FastPca = FastPcaCheckBox.IsChecked == true;
            s.Normalization = (Models.CellNormalization)ReadComboTag(NormalizationComboBox, (int)s.Normalization);
            s.MissingValues = (Models.MissingValueMode)ReadComboTag(MissingValuesComboBox, (int)s.MissingValues);
            foreach (var box in SettingsBoxes)
            {
                if (!box.TryRead(out double typed, out string problem))
                {
                    refused.Add((box, problem));
                    continue;
                }
                double within = Math.Min(Math.Max(typed, box.Minimum), box.Maximum ?? double.MaxValue);
                if (within != typed)
                    limited.Add($"{box.Name}: {SettingsBox.Write(within)} ({box.Range})");
                box.Set(s, within);
            }
            s.UmapEngine = (Models.UmapEngineKind)ReadComboTag(UmapEngineComboBox, (int)s.UmapEngine);
            // min_dist must stay below spread or the layout curve is undefined; clamp rather than reject.
            double belowSpread = Math.Clamp(s.UmapMinDist, 0.0, s.UmapSpread * 0.99);
            if (belowSpread != s.UmapMinDist)
                limited.Add($"Min dist: {SettingsBox.Write(belowSpread)} (below Spread)");
            s.UmapMinDist = belowSpread;
            s.UseGuidedEmbedding = GuidedEmbeddingCheckBox.IsChecked == true;
            s.GuidedWeight = GuidedWeightSlider.Value;
            s.ShowPcaView = ShowPcaViewCheckBox.IsChecked == true;
            s.UseHvpFilter = UseHvpCheckBox.IsChecked == true;
            s.ApplyBatchCorrection = BatchCorrectionCheckBox.IsChecked == true;

            // Embedding-only preprocessing, as the detection floor and the smoothing. None of these reach the classifier,
            // which reads raw per-run abundances straight from ProteomicsData.
            s.RegressDepth = RegressDepthCheckBox.IsChecked == true;

            // Ensure PCs for UMAP doesn't exceed total PCA components
            if (s.NumPcsForUmap > s.NumPcaComponents)
            {
                s.NumPcsForUmap = s.NumPcaComponents;
                limited.Add($"PCs for UMAP: {s.NumPcsForUmap} (no more than Components)");
            }

            return s;
        }

        private void DimRedSettingsButton_Click(object sender, RoutedEventArgs e)
        {
            DimRedSettingsPopup.IsOpen = !DimRedSettingsPopup.IsOpen;
        }

        /// <summary>
        /// Puts the popup's settings in force and shows them in its boxes, a value out of range as the one applied, so the
        /// boxes never claim what is not in force; <paramref name="limited"/> names those values. A text that is no number
        /// stops it: nothing is put in force, its box goes back to the value that stays, and the card, which stays open
        /// with the rest as typed, says so. (In the card: a message box would close it.)
        /// </summary>
        private bool TakeSettingsFromPopup(out List<string> limited)
        {
            var read = ReadSettingsFromUI(out var refused, out limited);
            if (refused.Count > 0)
            {
                _dimRedSettings ??= DimensionReductionSettings.CreateDefaults();   // no project open yet
                foreach (var (box, _) in refused)
                    box.Box.Text = SettingsBox.Write(box.Get(_dimRedSettings));
                ShowSettingsProblem("Nothing was applied. " + string.Join("\n", refused.Select(r => $"{r.Box.Name}: {r.Problem}. It is back at {r.Box.Box.Text}."))
                                    + "\nCorrect it, or press Apply again to use the values shown.");
                return false;
            }
            _dimRedSettings = read;
            ApplySettingsToUI(_dimRedSettings);
            AskForClustersOnNewAxes();
            return true;
        }

        /// <summary>Tells which typed values were out of range and what was applied for them; called once the card is closed and the plot asked for.</summary>
        private static void TellLimitedSettings(List<string> limited)
        {
            if (limited.Count > 0)
                MessageBox.Show("These values were out of range, so the nearest ones allowed were applied:\n\n" + string.Join("\n", limited),
                    "Dimensionality Reduction", MessageBoxButton.OK, MessageBoxImage.Information);
        }

        private async void DimRedApplyButton_Click(object sender, RoutedEventArgs e)
        {
            if (!TakeSettingsFromPopup(out var limited))
                return;
            await _dimRedSettings.SaveAsync(_databaseService);
            DimRedSettingsPopup.IsOpen = false;

            // Show/hide PCA in the view mode dropdown
            PcaViewItem.Visibility = _dimRedSettings.ShowPcaView ? Visibility.Visible : Visibility.Collapsed;

            // If user hid PCA while it was selected, switch to UMAP
            if (!_dimRedSettings.ShowPcaView && ViewModeComboBox.SelectedItem == PcaViewItem)
                ViewModeComboBox.SelectedIndex = 0; // PeptideTic

            if (_currentData != null)
                RefreshChart();
            TellLimitedSettings(limited);
        }

        private void UmapEngineComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateUmapEngineControls();

        /// <summary>min_dist and spread only exist in uwot; grey them out for the legacy engine so they cannot look active.</summary>
        private void UpdateUmapEngineControls()
        {
            if (UmapMinDistTextBox == null || UmapSpreadTextBox == null) return;
            bool uwot = ReadComboTag(UmapEngineComboBox, 0) == (int)Models.UmapEngineKind.Uwot;
            UmapMinDistTextBox.IsEnabled = uwot;
            UmapSpreadTextBox.IsEnabled = uwot;
        }

        private void DimRedResetButton_Click(object sender, RoutedEventArgs e)
        {
            FillSettingsCard(DimensionReductionSettings.CreateDefaults());
        }

        private async void DimRedRefreshButton_Click(object sender, RoutedEventArgs e)
        {
            if (!TakeSettingsFromPopup(out var limited))
                return;
            await _dimRedSettings.SaveAsync(_databaseService);
            DimRedSettingsPopup.IsOpen = false;

            PcaViewItem.Visibility = _dimRedSettings.ShowPcaView ? Visibility.Visible : Visibility.Collapsed;
            if (!_dimRedSettings.ShowPcaView && ViewModeComboBox.SelectedItem == PcaViewItem)
                ViewModeComboBox.SelectedIndex = 0;

            // Force invalidation so caches are rebuilt (useful for random seed)
            ScatterPlot.InvalidateCaches();

            if (_currentData != null)
                RefreshChart();
            TellLimitedSettings(limited);
        }

        /// <summary>A decimal box takes digits and either decimal separator. A key that types nothing arrives with an empty text.</summary>
        private void DecimalTextBox_PreviewTextInput(object sender, System.Windows.Input.TextCompositionEventArgs e)
        {
            e.Handled = !e.Text.All(c => char.IsDigit(c) || c == '.' || c == ',');
        }

        private void SelectedPointsGridPanel_RunInclusionChanged(object? sender, RunInclusionChangedEventArgs e)
        {
            // Bubble up to MainWindow for database persistence
            RunInclusionChanged?.Invoke(this, e);

            // Trigger BioTessera update
            SelectionChangedForBioTessera?.Invoke(this, EventArgs.Empty);
        }

        /// <summary>
        /// Passthrough: tells the grid the exclusions really were deleted, so it can update. Kept as an explicit
        /// confirmation rather than an optimistic update because the host's delete is async and can fail.
        /// </summary>
        public void ConfirmExclusionsCleared() => SelectedPointsGridPanel?.ConfirmExclusionsCleared();

        private void SelectedPointsGridPanel_ClearAllExclusionsRequested(object? sender, EventArgs e)
        {
            // Bubble up to MainWindow for database persistence
            ClearAllExclusionsRequested?.Invoke(this, e);

            // Trigger BioTessera update
            SelectionChangedForBioTessera?.Invoke(this, EventArgs.Empty);
        }

        /// <summary>The project the Explorer reads and writes: the path of the database it was given; null after a reset.</summary>
        public string? ProjectPath => _databaseService?.DatabasePath;

        /// <summary>
        /// Forgets everything the Explorer holds of the project that is going, so that none of it reaches the next one:
        /// the lasso and the legend state, the predictions and every colour map with what was drawn from them, the module
        /// overlay, the three sliders (back where a new project starts, a change still waiting to be applied dropped),
        /// the view, the colour mode, k, log-log and Hide Grey Dots (back where a new Explorer starts, until the next
        /// project's own are restored) and the database handle. It is the Explorer's project reset: it runs when another
        /// project opens, before that project's session exists (a project without data never sends any, so new data alone
        /// cannot be the signal), and when a project is closed. It applies nothing and redraws nothing; the next project's
        /// data does.
        /// </summary>
        public void ResetForNewProject()
        {
            // The database handle and the data first, so that nothing below can write to the project that is going or draw
            // it again; a redraw of it still running stops at its next wait.
            _databaseService = null;
            _currentData = null;
            _refreshGeneration++;

            ScatterPlot.ClearLasso();
            ScatterPlot.HighlightPoints(null);
            _isLassoActive = false;
            _currentSelectedPoints = null;
            _excludedRunNames = new HashSet<string>();
            _exclusionReasons = null;
            _contaminantRatioExcludedRuns = new HashSet<string>();
            ProteinCoveragePanel.ResetForProjectSwitch();
            // The legend state, including an older list still waiting to be converted, belongs to the old project.
            TickAll();

            // The predictions and the colour maps, and what came from them: cluster labels and colours, GO terms, plate
            // names, a classification failure still noted in the header, the module overlay.
            _cellTypePredictions = null;
            _storedPredictions = null;
            _cellTypeColorMap = null;
            _bioConditionColorMap = null;
            _plateColorMap = null;
            _clusterColorsById.Clear();
            _clusterColorMap.Clear();
            _persistedClusterLabels = null;
            _clusterBasis = "";
            ScatterPlot.ClearClusterColors();
            _plateIdToName.Clear();
            _plateMappingPerFile = null;
            _classificationFailure = null;
            ShowBioTesseraModuleScores(null, null);

            // The three sliders. The confidence threshold: no predictions are left, so moving it applies nothing; a
            // commit still waiting is dropped. The contaminant cutoff: off, and recorded as applied, so no filter pass
            // starts. The guided weight, with the other embedding settings: the defaults, until the next project's own
            // settings arrive with its database.
            _confidenceSliderDebounce?.Cancel();
            _thresholds = ConfidenceThresholds.WithShare(Settings.Default.ClassificationConfidenceThreshold);
            ShowUnassignedChoice(false);
            _sliderOnPercentile = false;
            ConfidenceThresholdSlider.IsEnabled = true;
            ConfidenceThresholdCaption.Text = ConfidenceThresholds.Caption(false);
            ConfidenceThresholdSlider.Value = _thresholds.Share;
            ConfidenceThresholdLabel.Text = ConfidenceThresholds.Format(_thresholds.Share, percentile: false);
            _contaminantCutoffDebounce?.Stop();
            _lastAppliedContaminantCutoff = 1.0;
            _pendingContaminantCutoff = 1.0;
            ContaminantCutoffSlider.Value = ContaminantCutoffSlider.Maximum;
            _dimRedSettings = DimensionReductionSettings.CreateDefaults();
            ApplySettingsToUI(_dimRedSettings);

            // How it was shown. A k still waiting for its clustering is dropped, and none of this is saved or told as a
            // user's choice.
            _kmeansDebounce?.Stop();
            _clusteringAsked = false;
            _bioTesseraUsesKMeans = false;
            ShowK(DefaultK);
            RestoreHideGreyDots(false);
            LogLogCheckBox.IsChecked = true;
            _suppressCheckboxEvents = true;
            try
            {
                SelectComboByTag(ViewModeComboBox, "PeptideTic");
                ColorModeComboBox.SelectedItem = ColorByBioConditionItem;
            }
            finally
            {
                _suppressCheckboxEvents = false;
            }
        }

        public void UpdateChart(ProteomicsData data)
        {
            UpdateChart(data, clearSelections: true);
        }

        public void UpdateChart(ProteomicsData data, bool clearSelections)
        {
            if (clearSelections)
            {
                // Clear old selections when loading new data
                _checkedCellTypes.Clear();
                _checkedBioConditions.Clear();
                _checkedPlates.Clear();
                TickAll();
                _currentSelectedPoints = null;   // the plot tells the selection of the new data when it draws it
                _bioConditionColorMap = null;
                // The lasso is a selection too: its cells may not exist in the new data.
                ScatterPlot.ClearLasso();
            }

            _currentData = data;

            // A gene matrix has no peptide dimension — hide the redundant "Peptides" column in the selected-points grid.
            SelectedPointsGridPanel.SetGeneMatrixMode(data?.IsGeneMatrix == true);

            // Keep coverage panel in sync with current data
            ProteinCoveragePanel.UpdateProteomicsData(data);

            RefreshChart();
        }

        public void SetCellTypePredictions(Dictionary<string, CellTypePredictionResult> predictions, Dictionary<string, Color> colorMap, bool selectCellTypeMode = false)
        {
            _storedPredictions = predictions;
            ShowLabels();
            _cellTypeColorMap = colorMap;
            ShowThresholdScale(predictions);
            bool hasPredictions = predictions != null && predictions.Count > 0;
            if (hasPredictions && _classificationFailure != null)
            {
                _classificationFailure = null;
                RewriteHeader();
            }
            ColorByCellTypeItem.IsEnabled = hasPredictions;
            UpdateCellTypeItemAppearance(hasPredictions);

            // Re-apply confidence threshold from slider to sync with current UI state
            if (hasPredictions)
            {
                double threshold = ConfidenceThresholdSlider.Value;
                ApplyConfidenceThreshold(threshold);
            }

            // Show/hide the export diagnostics button
            ExportDiagnosticsButton.Visibility = (predictions != null && predictions.Count > 0) 
                ? Visibility.Visible 
                : Visibility.Collapsed;

            if (_currentData != null)
            {
                // Auto-select Cell Type mode if requested and predictions are available
                if (selectCellTypeMode && predictions != null && predictions.Count > 0)
                {
                    ColorModeComboBox.SelectedIndex = 3; // Cell Type
                    // ColorModeComboBox_SelectionChanged will be triggered automatically, which populates checkboxes
                }

                // If cell type mode is already selected, populate the checkboxes
                var selectedItem = ColorModeComboBox.SelectedItem as ComboBoxItem;
                string colorMode = selectedItem?.Tag?.ToString() ?? "TargetRatio";
                if (colorMode == "CellType" && _cellTypeColorMap != null && _cellTypeColorMap.Count > 0)
                {
                    PopulateCellTypeCheckboxes();
                    BioConditionPanel.Visibility = Visibility.Visible;
                    ConfidenceThresholdPanel.Visibility = Visibility.Visible;
                }

                RefreshChart();
            }
            if (!hasPredictions && CurrentColoringMode() != "KMeans")
                SelectionChangedForBioTessera?.Invoke(this, EventArgs.Empty);
        }

        public void EnableCellTypeClassification(bool isAvailable)
        {
            ColorByCellTypeItem.IsEnabled = isAvailable;
            UpdateCellTypeItemAppearance(isAvailable);
        }

        private void UpdateCellTypeItemAppearance(bool isAvailable)
        {
            if (isAvailable)
            {
                ColorByCellTypeItem.Background = null;
                ColorByCellTypeItem.ToolTip = "Color data points by predicted cell type";
            }
            else
            {
                ColorByCellTypeItem.Background = new SolidColorBrush(Color.FromRgb(0xFF, 0xEC, 0xEC));
                // There is no "Reference" menu - the importer is Import → Omic Profile.... This tooltip is the only
                // instruction a user gets for the step that unlocks cell type classification, so it has to name a
                // path that exists.
                ColorByCellTypeItem.ToolTip = "Import a transcriptomic or proteomic reference via Import → Omic Profile... to enable cell type classification.";
            }
        }

        private SliderDebouncer _confidenceSliderDebounce;

        private void ConfidenceThresholdSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (!_isInitialized || _cellTypePredictions == null || _cellTypePredictions.Count == 0)
                return;

            double threshold = ConfidenceThresholdSlider.Value;
            ConfidenceThresholdLabel.Text = ConfidenceThresholds.Format(threshold, _sliderOnPercentile);

            if (_suppressSettingsSave)
            {
                // Set from code (project open, settings restore): applied at once, as before, and it supersedes a user
                // change still waiting to be committed.
                _confidenceSliderDebounce.Cancel();
                ApplyConfidenceThreshold(threshold);
                return;
            }

            // A user change. Each apply rebuilds the legend and the pie and redraws the Explorer, and a drag across the
            // snapped ticks used to apply (and save) once per tick. Commit once per drag, or once the slider has been
            // quiet for a moment after arrow keys or track clicks.
            _confidenceSliderDebounce.Schedule();
        }

        private void CommitConfidenceThreshold()
        {
            if (!ConfidenceThresholdSlider.IsEnabled || _cellTypePredictions == null || _cellTypePredictions.Count == 0)
                return;

            double threshold = ConfidenceThresholdSlider.Value;
            if (_sliderOnPercentile)
            {
                // The margin-percentile threshold belongs to the project; the share threshold of the other methods stays.
                if (_databaseService != null)
                    _ = _databaseService.SetSettingAsync(ConfidenceThresholds.PercentileKey, PersistedNumber.Write(threshold));
            }
            else
            {
                Settings.Default.ClassificationConfidenceThreshold = threshold;
                Settings.Default.Save();
                if (_databaseService != null)
                    _ = _databaseService.SetSettingAsync("ClassificationConfidenceThreshold", PersistedNumber.Write(threshold));
            }

            ApplyConfidenceThreshold(threshold);
        }

        /// <summary>Shows the project's choice in its check box, set from code: nothing is saved and nothing is applied.</summary>
        private void ShowUnassignedChoice(bool showUnassigned)
        {
            _suppressSettingsSave = true;
            try { ShowUnassignedCheckBox.IsChecked = showUnassigned; }
            finally { _suppressSettingsSave = false; }
        }

        /// <summary>
        /// The user's choice of how the cells unlike the reference are shown: Unassigned when checked, otherwise with their
        /// best class and marked. Saved with the project, then applied as the threshold slider applies its value.
        /// </summary>
        private void ShowUnassignedCheckBox_Changed(object sender, RoutedEventArgs e)
        {
            if (!_isInitialized || _suppressSettingsSave)
                return;
            bool showUnassigned = ShowUnassignedCheckBox.IsChecked == true;
            if (_thresholds.ShowUnassigned == showUnassigned)
                return;
            _thresholds = _thresholds with { ShowUnassigned = showUnassigned };
            if (_databaseService != null)
                _ = _databaseService.SetSettingAsync(ConfidenceThresholds.ShowUnassignedKey, showUnassigned ? "1" : "0");
            if (_storedPredictions == null || _storedPredictions.Count == 0)
                return;
            ApplyConfidenceThreshold(ConfidenceThresholdSlider.Value);
        }

        public void ApplyConfidenceThresholdFromSettings()
        {
            // The Settings dialog sets the share threshold; the slider shows it only when the labels are on that scale.
            _thresholds = _thresholds with { Share = Settings.Default.ClassificationConfidenceThreshold };
            ShowThresholdScale(_storedPredictions);

            if (_cellTypePredictions == null || _cellTypePredictions.Count == 0)
                return;

            ApplyConfidenceThreshold(ConfidenceThresholdSlider.Value);
        }

        /// <summary>
        /// Shows on the slider the threshold of the scale <paramref name="predictions"/> are read on (the margin percentile
        /// for Profile results on their reference's scale, the share otherwise) and names that scale. Set from code:
        /// nothing is saved.
        /// </summary>
        private void ShowThresholdScale(Dictionary<string, CellTypePredictionResult>? predictions)
        {
            _sliderOnPercentile = ConfidenceThresholds.OnPercentileScale(predictions?.Values);
            bool profileWithoutScale = !_sliderOnPercentile && predictions is { Count: > 0 }
                && predictions.Values.All(r => r == null || !ClassifierMethods.ConfidenceThresholdApplies(r.ScorerMethod));
            ConfidenceThresholdSlider.IsEnabled = !profileWithoutScale;
            if (profileWithoutScale)
                _confidenceSliderDebounce?.Cancel();

            double value = _sliderOnPercentile ? _thresholds.Percentile : _thresholds.Share;
            ConfidenceThresholdCaption.Text = ConfidenceThresholds.Caption(_sliderOnPercentile || profileWithoutScale);
            _suppressSettingsSave = true;
            try { ConfidenceThresholdSlider.Value = value; }
            finally { _suppressSettingsSave = false; }
            ConfidenceThresholdLabel.Text = profileWithoutScale ? "Unavailable" : ConfidenceThresholds.Format(value, _sliderOnPercentile);
        }

        public event EventHandler ConfidenceLabelsChanged;

        private void ApplyConfidenceThreshold(double threshold)
        {
            // The slider's value is the threshold of the scale it shows.
            _thresholds = _sliderOnPercentile ? _thresholds with { Percentile = threshold } : _thresholds with { Share = threshold };
            // A view derived from the stored labels: the stored results are never relabelled, so a later, lower threshold
            // shows every cell with its classified type again.
            ShowLabels();
            ConfidenceLabelsChanged?.Invoke(this, EventArgs.Empty);

            var selectedItem = ColorModeComboBox.SelectedItem as ComboBoxItem;
            if (selectedItem?.Tag?.ToString() == "CellType")
            {
                PopulateCellTypeCheckboxes();
                UpdatePieChart("CellType");
                if (_currentData != null)
                    RefreshChart();
            }
            if (CurrentColoringMode() != "KMeans")
                SelectionChangedForBioTessera?.Invoke(this, EventArgs.Empty);
        }

        private void ShowLoadingsButton_Click(object sender, RoutedEventArgs e)
        {
            var loadingsData = ScatterPlot.GetPcaLoadings();

            if (loadingsData == null)
            {
                MessageBox.Show("PCA has not been computed yet. Select some data first.",
                    "No PCA Data", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            var dialog = new PcaLoadingsDialog(
                loadingsData.Value.ProteinNames,
                loadingsData.Value.Loadings,
                loadingsData.Value.VarianceExplained)
            {
                Owner = Window.GetWindow(this)
            };

            dialog.ShowDialog();
        }

        private void ColorModeComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!_suppressCheckboxEvents) _ = PersistViewStateAsync();
            if (!_isInitialized || ColorModeComboBox == null)
                return;

            var selectedItem = ColorModeComboBox.SelectedItem as ComboBoxItem;
            if (selectedItem == null)
                return;

            string mode = selectedItem.Tag?.ToString() ?? "TargetRatio";

            // The k selector is only shown in k-means mode.
            KMeansPanel.Visibility = mode == "KMeans" ? Visibility.Visible : Visibility.Collapsed;
            bool usesKMeans = mode == "KMeans";
            // Choosing K-means asks for a clustering; a mode restored with a project does not, and leaving the mode drops
            // one not made yet.
            _clusteringAsked = usesKMeans && !_suppressCheckboxEvents;
            if (_bioTesseraUsesKMeans != usesKMeans)
            {
                _bioTesseraUsesKMeans = usesKMeans;
                SelectionChangedForBioTessera?.Invoke(this, EventArgs.Empty);
            }

            if (mode == "CellType")
            {
                if (_cellTypePredictions == null || _cellTypePredictions.Count == 0)
                {
                    CellTypePredictionsRequested?.Invoke(this, EventArgs.Empty);
                    return;
                }

                LegendPanelTitle.Text = "Cell Types";
                CheckboxScrollViewer.Visibility = Visibility.Visible;
                ContaminantRatioLegendPanel.Visibility = Visibility.Collapsed;
                DistributionPieChart.Visibility = Visibility.Visible;
                ConfidenceThresholdPanel.Visibility = Visibility.Visible;
                PopulateCellTypeCheckboxes();
                UpdatePieChart("CellType");
                BioConditionPanel.Visibility = Visibility.Visible;
            }
            else if (mode == "BioCondition")
            {
                LegendPanelTitle.Text = "Biological Conditions";
                CheckboxScrollViewer.Visibility = Visibility.Visible;
                ContaminantRatioLegendPanel.Visibility = Visibility.Collapsed;
                DistributionPieChart.Visibility = Visibility.Visible;
                ConfidenceThresholdPanel.Visibility = Visibility.Collapsed;
                PopulateBioConditionCheckboxes();
                UpdatePieChart("BioCondition");
                BioConditionPanel.Visibility = Visibility.Visible;
            }
            else if (mode == "Plate")
            {
                LegendPanelTitle.Text = "Plates";
                CheckboxScrollViewer.Visibility = Visibility.Visible;
                ContaminantRatioLegendPanel.Visibility = Visibility.Collapsed;
                DistributionPieChart.Visibility = Visibility.Visible;
                ConfidenceThresholdPanel.Visibility = Visibility.Collapsed;
                PopulatePlateCheckboxes();
                UpdatePieChart("Plate");
                BioConditionPanel.Visibility = Visibility.Visible;
            }
            else if (mode == "KMeans")
            {
                // RefreshChart (below) renders, clusters on the displayed axes, and fills the pie legend.
                LegendPanelTitle.Text = "K-means Clusters";
                CheckboxScrollViewer.Visibility = Visibility.Collapsed;
                ContaminantRatioLegendPanel.Visibility = Visibility.Collapsed;
                DistributionPieChart.Visibility = Visibility.Visible;
                ConfidenceThresholdPanel.Visibility = Visibility.Collapsed;
                BioConditionPanel.Visibility = Visibility.Visible;
            }
            else
            {
                // Contaminant Ratio mode — show right panel with gradient + slider
                LegendPanelTitle.Text = "Contaminant Ratio";
                CheckboxScrollViewer.Visibility = Visibility.Collapsed;
                ContaminantRatioLegendPanel.Visibility = Visibility.Visible;
                DistributionPieChart.Visibility = Visibility.Collapsed;
                ConfidenceThresholdPanel.Visibility = Visibility.Collapsed;
                BioConditionPanel.Visibility = Visibility.Visible;
                DrawContaminantGradient();
            }

            if (_currentData != null)
            {
                RefreshChart();
            }
        }

        private void PopulatePlateCheckboxes()
        {
            var colorMap = GeneratePlateColorMap();
            var counts = GetCategoryCounts("Plate");
            PopulateColorCheckboxes(colorMap, _checkedPlates, counts, recolourable: false);
        }

        // ----- k-means clustering (Color-by = "K-means") -----------------------------------------------------------
        // Clusters are computed on the DISPLAYED axes as a post-render recolor, and only when the user asks: K-means chosen,
        // another k, or, in K-means, other axes (the view, log-log, the embedding's settings). They are stored with the
        // project then. Every other redraw (a project opening, a filter pass, an exclusion, a legend tick, a lasso)
        // colours the points by the stored clusters and writes nothing, so labels stay what the user worked with, on
        // screen, in the grid and in the export. Fit on non-contaminant cells; every cell is then assigned to its nearest
        // centroid so all cells carry a label.
        private const int DefaultK = 5;
        private int _lastK = DefaultK;

        /// <summary>Setting key of the k the user chose.</summary>
        public const string KMeansKKey = "KMeansK";

        /// <summary>True from the moment the user asks for a clustering until it is on screen; the redraws between do not lose it.</summary>
        private bool _clusteringAsked;

        /// <summary>The axes and k of the clusters held, as the line beside the k box says them ("UMAP axes, k=5").</summary>
        private string _clusterBasis = "";

        /// <summary>Shown beside the k box when the project has no clusters and none were asked for.</summary>
        public const string NoClustersYet = "No clusters yet: change k to make them";

        /// <summary>The most clusters a project can have been saved with.</summary>
        private const int LargestStoredK = 50;

        /// <summary>True while the k box is set from code (a project's k restored), which asks for no clustering.</summary>
        private bool _settingK;

        private Dictionary<int, Color> _clusterColorsById = new Dictionary<int, Color>();
        private Dictionary<string, Color> _clusterColorMap = new Dictionary<string, Color>(); // "Cluster N" → colour, for the pie
        private Dictionary<string, string> _persistedClusterLabels; // run → "Cluster N" loaded from DB (fallback for the grid on reopen)

        /// <summary>Shows <paramref name="k"/> in the k box without asking for a clustering.</summary>
        private void ShowK(int k)
        {
            _lastK = Math.Clamp(k, KValueBox.Minimum ?? 1, LargestStoredK);
            _settingK = true;
            try
            {
                // A project saved when the box went to 50 keeps its k; any other is offered as many as there are colours.
                KValueBox.Maximum = Math.Max(_clusterPalette.Length, _lastK);
                KValueBox.Value = _lastK;
            }
            finally { _settingK = false; }
        }

        /// <summary>In K-means, the user changed the axes the clusters are made on: they are made again on the new ones.</summary>
        private void AskForClustersOnNewAxes()
        {
            if (_currentData != null && CurrentColoringMode() == "KMeans")
                _clusteringAsked = true;
        }

        /// <summary>
        /// Makes the clusters again, at the k shown, when K-means is on screen: for a caller that removed the stored ones
        /// because the data they were made on changed. Ends when they are on screen and stored.
        /// </summary>
        public Task ClusterAgainAsync()
        {
            AskForClustersOnNewAxes();
            return _clusteringAsked ? RefreshChartAsync() : Task.CompletedTask;
        }

        /// <summary>Colours the points by the clusters the project holds; a run without one stays neutral.</summary>
        private void ShowStoredClusters()
        {
            var stored = (_persistedClusterLabels ?? new Dictionary<string, string>())
                .Select(kv => (Run: kv.Key, Cluster: ParseClusterId(kv.Value))).Where(c => c.Cluster >= 0)
                .ToDictionary(c => c.Run, c => c.Cluster);
            var points = ScatterPlot.DataPoints;
            string none = points.Count > 0 && !KMeansDisplayedAxes.FitMask(points).Contains(true) ? KMeansDisplayedAxes.NoEligibleRuns : NoClustersYet;
            ShowClusters(stored, stored.Count == 0 ? 0 : stored.Values.Max() + 1, stored.Count == 0 ? none : _clusterBasis);
        }

        /// <summary>Puts clusters on the points, in the pie, in the grid's Cluster column and beside the k box.</summary>
        private void ShowClusters(Dictionary<string, int> runToCluster, int clusterCount, string status)
        {
            _clusterColorsById = GenerateClusterColorMap(clusterCount);
            _clusterColorMap = _clusterColorsById.ToDictionary(kv => "Cluster " + (kv.Key + 1), kv => kv.Value);
            ScatterPlot.ApplyClusterColors(runToCluster, _clusterColorsById);
            if (_currentSelectedPoints != null && _currentSelectedPoints.Count > 0)
                SelectedPointsGridPanel.UpdateGrid(BuildSelectedPointsGrid(_currentSelectedPoints));
            if (KMeansStatusLabel != null)
                KMeansStatusLabel.Text = status;
            UpdatePieChart("KMeans");
        }

        private bool _kmeansRunning;
        private bool _kmeansRerunRequested;
        // Awaited while a fit runs, before its result is read; a test holds a fit here to redraw the points meanwhile.
        private Func<Task> _kmeansFitGate = () => Task.CompletedTask;

        private async System.Threading.Tasks.Task ApplyKMeansAsync()
        {
            if (ScatterPlot.DataPoints == null || ScatterPlot.DataPoints.Count == 0) return;

            // Re-entrancy guard: if a clustering is already running (e.g. a debounced k-change lands mid-compute), just
            // request a re-run so the latest k/view wins, instead of overlapping two passes over the same points.
            if (_kmeansRunning) { _kmeansRerunRequested = true; return; }
            _kmeansRunning = true;

            // The fit runs off the UI thread (no GUI lock) — show a brief wait overlay while it computes + recolors.
            // Everything is inside the try so the finally always clears _kmeansRunning + hides the overlay.
            var mainWindow = Window.GetWindow(this) as MainWindow;
            // Inside a project load the load owns the wait screen: report on it, never hide it.
            bool loadOwnsOverlay = mainWindow?.IsLoadingProjectData == true;
            try
            {
                if (loadOwnsOverlay)
                {
                    mainWindow?.LoadingOverlay.SetProgress("Clustering cells...");
                }
                else
                {
                    mainWindow?.LoadingOverlay.SetMessage("Clustering cells");
                    mainWindow?.LoadingOverlay.Show();
                }
                do
                {
                    _kmeansRerunRequested = false;
                    await RunKMeansCoreAsync(mainWindow);
                } while (_kmeansRerunRequested);
            }
            catch (Exception ex)
            {
                _clusteringAsked = false;
                System.Diagnostics.Debug.WriteLine($"[KMeans] {ex}");
                if (KMeansStatusLabel != null)
                    KMeansStatusLabel.Text = "k-means failed: " + ex.GetBaseException().Message;
            }
            finally
            {
                _kmeansRunning = false;
                if (!loadOwnsOverlay)
                    mainWindow?.LoadingOverlay.Hide();
            }
        }

        private async System.Threading.Tasks.Task RunKMeansCoreAsync(MainWindow mainWindow)
        {
            var pts = ScatterPlot.DataPoints;
            if (pts == null || pts.Count == 0 || !_clusteringAsked) return;
            var database = _databaseService;

            int k = (KValueBox?.Value is int v && v >= 1) ? v : _lastK;
            _lastK = k;

            // Cluster on the DISPLAYED coordinates: the embedding in PCA and UMAP, and in the Peptide/TIC view the axis
            // values as drawn (log10 when log-log is on). KMeansClusteringService z-scores per dimension, so the wildly
            // different peptide-vs-TIC scales are handled.
            var viewItem = ViewModeComboBox.SelectedItem as ComboBoxItem;
            string viewMode = viewItem?.Tag?.ToString() ?? "PeptideTic";
            bool logLog = LogLogCheckBox.IsChecked == true;

            int n = pts.Count;
            var coords = KMeansDisplayedAxes.Coordinates(pts, viewMode, logLog);
            // The fit sees only the runs neither excluded by hand nor over the contaminant cutoff; the others are then
            // assigned to the nearest of the clusters fitted without them.
            var fitMask = KMeansDisplayedAxes.FitMask(pts);

            mainWindow?.LoadingOverlay.SetProgress($"Running k-means (k={k}) on {n:N0} cells…");

            var fit = System.Threading.Tasks.Task.Run(
                () => KMeansClusteringService.Fit(coords, fitMask, k, seed: 42));
            await _kmeansFitGate();
            var result = await fit;
            // Another project, or another colour mode, came meanwhile: these clusters are nobody's any more.
            if (!ReferenceEquals(database, _databaseService) || !_clusteringAsked)
                return;
            if (!ReferenceEquals(pts, ScatterPlot.DataPoints)) { _kmeansRerunRequested = true; return; }
            // Asked again with another k while this one ran: the rerun already requested shows that one.
            if (KValueBox?.Value is int newest && newest >= 1 && newest != k) { _kmeansRerunRequested = true; return; }
            _clusteringAsked = false;

            var runToCluster = new Dictionary<string, int>();
            for (int i = 0; i < n; i++)
                if (!string.IsNullOrEmpty(pts[i].RunName))
                    runToCluster[pts[i].RunName] = result.Assignments[i];

            // Held before they are shown, so that the grid's Cluster column and BioTessera read this clustering.
            _persistedClusterLabels = runToCluster.Where(kv => kv.Value >= 0)
                .ToDictionary(kv => kv.Key, kv => "Cluster " + (kv.Value + 1));
            _clusterBasis = $"{KMeansDisplayedAxes.Basis(viewMode, logLog)}, k={result.K}";
            string basis = _clusterBasis;
            ShowClusters(runToCluster, result.K, result.K == 0 ? KMeansDisplayedAxes.NoEligibleRuns : basis);
            SelectionChangedForBioTessera?.Invoke(this, EventArgs.Empty);

            // Persist, with the k asked for, so the labels survive reopen and can drive the PLP export.
            if (database != null)
            {
                try
                {
                    await database.SaveKMeansAssignmentsAsync(runToCluster, result.K, basis);
                    await database.SetSettingAsync(KMeansKKey, PersistedNumber.Write(k));
                }
                catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"[KMeans persist] {ex}"); }
            }
        }

        /// <summary>
        /// The colours of the clusters, by number, the same whatever k is. The first ones are those of <see cref="_colorPalette"/>,
        /// except where that one repeats itself (its two blues, purples and reds) or is the grey of a cell not selected; each
        /// colour added is the one furthest, to the eye, from all before it. No two are closer than 15 in CIE L*a*b*.
        /// </summary>
        private static readonly Color[] _clusterPalette =
        {
            Color.FromRgb(231, 76, 60), Color.FromRgb(230, 126, 34), Color.FromRgb(241, 196, 15), Color.FromRgb(46, 204, 113), Color.FromRgb(26, 188, 156),
            Color.FromRgb(52, 152, 219), Color.FromRgb(115, 57, 230), Color.FromRgb(155, 89, 182), Color.FromRgb(166, 149, 66), Color.FromRgb(233, 30, 99),
            Color.FromRgb(0, 150, 136), Color.FromRgb(76, 175, 80), Color.FromRgb(255, 152, 0), Color.FromRgb(121, 85, 72), Color.FromRgb(96, 125, 139),
            Color.FromRgb(230, 57, 215), Color.FromRgb(0, 188, 212), Color.FromRgb(63, 81, 181), Color.FromRgb(205, 220, 57), Color.FromRgb(128, 32, 80),
            Color.FromRgb(54, 89, 36), Color.FromRgb(230, 126, 152), Color.FromRgb(56, 49, 89), Color.FromRgb(230, 161, 126), Color.FromRgb(168, 204, 143),
            Color.FromRgb(184, 161, 230), Color.FromRgb(128, 32, 32), Color.FromRgb(230, 57, 158), Color.FromRgb(166, 93, 41), Color.FromRgb(51, 204, 51),
        };

        private static Dictionary<int, Color> GenerateClusterColorMap(int k)
        {
            var map = new Dictionary<int, Color>();
            for (int i = 0; i < Math.Max(1, k); i++)
                map[i] = _clusterPalette[i % _clusterPalette.Length];
            return map;
        }

        /// <summary>Brush for a cluster label, matching its scatter colour. Falls back to the palette colour derived
        /// from the cluster number so persisted-only labels (before a re-run) still colour correctly.</summary>
        private Brush GetClusterBrush(string label)
        {
            if (string.IsNullOrEmpty(label)) return Brushes.Black;
            if (_clusterColorMap != null && _clusterColorMap.TryGetValue(label, out var c))
                return new SolidColorBrush(c);
            if (label.StartsWith("Cluster ", StringComparison.OrdinalIgnoreCase) &&
                int.TryParse(label.Substring(8), out int n) && n >= 1)
                return new SolidColorBrush(_clusterPalette[(n - 1) % _clusterPalette.Length]);
            return Brushes.Black;
        }

        /// <summary>Builds the Selected Points grid rows for the given points, including the live-or-persisted cluster.</summary>
        private List<SelectedPointData> BuildSelectedPointsGrid(IEnumerable<DataPoint> pts)
        {
            return pts.Select(p =>
            {
                // Prefer this session's live cluster; fall back to the persisted classification (so the column is
                // populated on reopen, before the user re-runs k-means).
                string clusterLabel = p.ClusterLabel;
                if (string.IsNullOrEmpty(clusterLabel) && _persistedClusterLabels != null)
                    _persistedClusterLabels.TryGetValue(p.RunName, out clusterLabel);

                return new SelectedPointData
                {
                    RawFileId = _runNameToRawFileId.TryGetValue(p.RunName, out var id) ? id : 0,
                    RunName = p.RunName,
                    PeptideCount = p.PeptideCount,
                    TicValue = p.TicValue,
                    ProteinCount = p.ProteinCount,
                    ContaminantRatioPercent = $"{p.ContaminantRatio * 100:F2}%",
                    ContaminantRatio = p.ContaminantRatio,
                    Score = p.PredictionScore?.CompositeScore,
                    CellType = p.PredictedCellType ?? "",
                    CellTypeBrush = GetCellTypeBrush(p.PredictedCellType),
                    BiologicalCondition = p.BiologicalCondition ?? "",
                    CompositeScore = p.PredictionScore != null ? $"{p.PredictionScore.CompositeScore:F3}" : "",
                    IsIncluded = !_excludedRunNames.Contains(p.RunName),
                    ClusterLabel = clusterLabel ?? "",
                    ClusterId = ParseClusterId(clusterLabel),
                    ClusterBrush = GetClusterBrush(clusterLabel)
                };
            }).ToList();
        }

        /// <summary>"Cluster N" → N-1 (the 0-based sort key); -1 for unassigned/blank.</summary>
        private static int ParseClusterId(string label) =>
            !string.IsNullOrEmpty(label) && label.StartsWith("Cluster ", StringComparison.OrdinalIgnoreCase)
                && int.TryParse(label.Substring(8), out int n) && n >= 1 ? n - 1 : -1;

        private System.Windows.Threading.DispatcherTimer _kmeansDebounce;

        private void KValueBox_ValueChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
        {
            if (!_isInitialized || _settingK || _currentData == null) return;
            if (CurrentColoringMode() != "KMeans") return;
            _clusteringAsked = true;

            // Debounce: coalesce rapid spinner changes into one re-cluster so dialing k doesn't fire a storm of
            // computes / wait overlays.
            if (_kmeansDebounce == null)
            {
                _kmeansDebounce = new System.Windows.Threading.DispatcherTimer
                {
                    Interval = TimeSpan.FromMilliseconds(250)
                };
                _kmeansDebounce.Tick += async (s, ev) =>
                {
                    _kmeansDebounce.Stop();
                    if (_clusteringAsked)
                        await ApplyKMeansAsync();
                };
            }
            _kmeansDebounce.Stop();
            _kmeansDebounce.Start();
        }

        private Dictionary<string, int> GetCategoryCounts(string coloringMode)
        {
            // Single source of truth: count the cells CURRENTLY in the selection — the same set the Selected Points
            // tab, the analyses, and the PLP export use (filters + lasso via _currentSelectedPoints, minus manual
            // exclusions). Previously this recomputed from the full _currentData and ignored the selection, so the
            // pie didn't track unchecking a condition / lassoing.
            var counts = new Dictionary<string, int>();
            foreach (var p in GetIncludedSelectedPoints())
            {
                string key = coloringMode switch
                {
                    "CellType" => string.IsNullOrEmpty(p.PredictedCellType) ? "Unknown" : p.PredictedCellType,
                    "BioCondition" => string.IsNullOrEmpty(p.BiologicalCondition) ? "Unknown" : p.BiologicalCondition,
                    "Plate" => string.IsNullOrEmpty(p.PlateName) ? "Unknown" : p.PlateName,
                    "KMeans" => string.IsNullOrEmpty(p.ClusterLabel) ? "Unassigned" : p.ClusterLabel,
                    _ => null
                };
                if (key == null) continue;
                counts[key] = counts.GetValueOrDefault(key) + 1;
            }
            return counts;
        }

        /// <summary>The cells currently in the selection AND not manually excluded — the single set the pie, the
        /// Selected Points tab, the analyses and the PLP export all share.</summary>
        private List<DataPoint> GetIncludedSelectedPoints()
        {
            if (_currentSelectedPoints == null) return new List<DataPoint>();
            return _currentSelectedPoints
                .Where(p => _excludedRunNames == null || !_excludedRunNames.Contains(p.RunName))
                .ToList();
        }

        /// <summary>The active scatter colour mode ("CellType" | "BioCondition" | "Plate" | "TargetRatio").</summary>
        private string CurrentColoringMode()
        {
            var item = ColorModeComboBox.SelectedItem as ComboBoxItem;
            return item?.Tag?.ToString() ?? "TargetRatio";
        }

        /// <summary>Honest base-scatter label: gene-matrix (.xlsx) imports have no peptide dimension, so the axis shows
        /// proteins/genes and summed intensity rather than peptides/TIC.</summary>
        private string XyAxisLabel() => (_currentData?.IsGeneMatrix == true) ? "Proteins vs Total Intensity" : "Peptides vs TIC";

        private void UpdatePieChart(string coloringMode)
        {
            if (_currentData == null)
            {
                DistributionPieChart.Clear();
                return;
            }

            var counts = GetCategoryCounts(coloringMode);
            Dictionary<string, Color> colorMap = null;

            if (coloringMode == "CellType")
                colorMap = _cellTypeColorMap;
            else if (coloringMode == "BioCondition")
                colorMap = GenerateBioConditionColorMap();
            else if (coloringMode == "Plate")
                colorMap = GeneratePlateColorMap();
            else if (coloringMode == "KMeans")
                colorMap = _clusterColorMap;

            if (counts.Count > 0 && colorMap != null)
            {
                DistributionPieChart.UpdateDistribution(counts, colorMap);
            }
            else
            {
                DistributionPieChart.Clear();
            }
        }

        /// <summary>
        /// A copy of the condition colors the Explorer legend shows (user-editable, persisted as BioConditionColors), so
        /// other views color a condition the way the Explorer does. Only conditions among the Explorer's runs have one.
        /// </summary>
        public Dictionary<string, Color> GetBioConditionColorMap() => new(GenerateBioConditionColorMap());

        private Dictionary<string, Color> GenerateBioConditionColorMap()
        {
            if (_bioConditionColorMap != null && _bioConditionColorMap.Count > 0)
            {
                // A condition that appeared since the map was made (an import into the open project) gets a colour too,
                // so the legend has a box for every condition on the plot; the existing colours are kept.
                if (_currentData?.BiologicalConditionPerFile != null)
                {
                    foreach (var condition in _currentData.BiologicalConditionPerFile.Values
                                 .Where(c => !string.IsNullOrEmpty(c)).Distinct().OrderBy(c => c))
                    {
                        if (!_bioConditionColorMap.ContainsKey(condition))
                            _bioConditionColorMap[condition] = _colorPalette[_bioConditionColorMap.Count % _colorPalette.Length];
                    }
                }
                return _bioConditionColorMap;
            }

            if (_currentData == null || _currentData.BiologicalConditionPerFile.Count == 0)
                return new Dictionary<string, Color>();

            var uniqueConditions = _currentData.BiologicalConditionPerFile.Values
                .Where(c => !string.IsNullOrEmpty(c))
                .Distinct()
                .OrderBy(c => c)
                .ToList();

            _bioConditionColorMap = new Dictionary<string, Color>();
            for (int i = 0; i < uniqueConditions.Count; i++)
            {
                double hue = (double)i / uniqueConditions.Count * 360.0;
                _bioConditionColorMap[uniqueConditions[i]] = ColorMapper.HsvToRgb(hue, 0.7, 0.9);
            }
            return _bioConditionColorMap;
        }

        private Dictionary<string, Color> GeneratePlateColorMap()
        {
            // Use the color map passed from PlateFilterControl if available
            if (_plateColorMap != null && _plateColorMap.Count > 0)
                return _plateColorMap;

            // Fallback: generate based on plate mapping (shouldn't normally be needed)
            var colorMap = new Dictionary<string, Color>();

            if (_plateMappingPerFile == null || _plateMappingPerFile.Count == 0)
                return colorMap;

            var uniquePlateIds = _plateMappingPerFile.Values.Distinct().OrderBy(id => id).ToList();

            for (int i = 0; i < uniquePlateIds.Count; i++)
            {
                int plateId = uniquePlateIds[i];
                string plateName = PlateDisplayName(plateId, _plateIdToName);
                colorMap[plateName] = PlateFilterControl.PlateColorPalette[i % PlateFilterControl.PlateColorPalette.Length];
            }

            return colorMap;
        }

        public void EnableBioConditionClassification(bool isAvailable)
        {
            ColorByBioConditionItem.IsEnabled = isAvailable;
        }


        private void PopulateCellTypeCheckboxes()
        {
            var counts = GetCategoryCounts("CellType");
            PopulateColorCheckboxes(_cellTypeColorMap, _checkedCellTypes, counts, recolourable: true);
        }



        private void PopulateBioConditionCheckboxes()
        {
            var colorMap = GenerateBioConditionColorMap();
            var counts = GetCategoryCounts("BioCondition");
            PopulateColorCheckboxes(colorMap, _checkedBioConditions, counts, recolourable: true);
        }

        private static readonly Color[] _colorPalette = new Color[]
        {
            Color.FromRgb(231, 76, 60),    // Red
            Color.FromRgb(230, 126, 34),   // Orange
            Color.FromRgb(241, 196, 15),   // Yellow
            Color.FromRgb(46, 204, 113),   // Green
            Color.FromRgb(26, 188, 156),   // Teal
            Color.FromRgb(52, 152, 219),   // Blue
            Color.FromRgb(41, 128, 185),   // Dark Blue
            Color.FromRgb(155, 89, 182),   // Purple
            Color.FromRgb(142, 68, 173),   // Dark Purple
            Color.FromRgb(233, 30, 99),    // Pink
            Color.FromRgb(0, 150, 136),    // Dark Teal
            Color.FromRgb(76, 175, 80),    // Medium Green
            Color.FromRgb(255, 152, 0),    // Amber
            Color.FromRgb(121, 85, 72),    // Brown
            Color.FromRgb(96, 125, 139),   // Blue Grey
            Color.FromRgb(244, 67, 54),    // Bright Red
            Color.FromRgb(0, 188, 212),    // Cyan
            Color.FromRgb(63, 81, 181),    // Indigo
            Color.FromRgb(205, 220, 57),   // Lime
            Color.FromRgb(180, 180, 180),  // Grey
        };

        /// <summary>
        /// The legend's rows, one per value of <paramref name="colorMap"/>: the most runs in <paramref name="counts"/>
        /// first, then by name; ticked unless the user unticked it, and a tick or untick updates <paramref name="checkedItems"/>
        /// and the plot. Each row is a box with a colour swatch and the value. The cell-type and condition legends are
        /// <paramref name="recolourable"/>: a right-click on the swatch picks its colour, and the label is black. The
        /// plate legend keeps the plate colours and plain labels. (The counts hold only values with a selected run, so
        /// a value without one sorts as none.)
        /// </summary>
        private void PopulateColorCheckboxes(Dictionary<string, Color> colorMap, HashSet<string> checkedItems, Dictionary<string, int> counts,
            bool recolourable)
        {
            BioConditionCheckboxes.Children.Clear();

            if (colorMap == null || colorMap.Count == 0)
                return;


            // Sort by count descending, then alphabetically as tiebreaker
            var sortedItems = counts != null && counts.Count > 0
                ? colorMap.OrderByDescending(kvp => counts.ContainsKey(kvp.Key) ? counts[kvp.Key] : 0)
                          .ThenBy(kvp => kvp.Key)
                : colorMap.OrderBy(kvp => kvp.Key);

            foreach (var item in sortedItems)
            {
                bool isChecked = !UntickedOf(checkedItems).Contains(item.Key);
                if (isChecked)
                    checkedItems.Add(item.Key);

                var checkBox = new CheckBox
                {
                    IsChecked = isChecked,
                    Margin = new Thickness(0, 0, 0, 4),
                    Tag = item.Key
                };

                checkBox.Checked += async (s, e) =>
                {
                    if (_suppressCheckboxEvents)
                        return;

                    if (s is CheckBox cb && cb.Tag is string key)
                    {
                        checkedItems.Add(key);
                        NoteLegendTick(checkedItems, key, isTicked: true);
                        await OnLegendChecksChanged();
                    }
                };

                checkBox.Unchecked += async (s, e) =>
                {
                    if (_suppressCheckboxEvents)
                        return;

                    if (s is CheckBox cb && cb.Tag is string key)
                    {
                        checkedItems.Remove(key);
                        NoteLegendTick(checkedItems, key, isTicked: false);
                        await OnLegendChecksChanged();
                    }
                };

                var stackPanel = new StackPanel { Orientation = Orientation.Horizontal };

                var colorRect = new Rectangle
                {
                    Width = 12,
                    Height = 12,
                    Fill = new SolidColorBrush(item.Value),
                    Stroke = new SolidColorBrush(Colors.Black),
                    StrokeThickness = 1,
                    Margin = new Thickness(0, 0, 6, 0),
                    VerticalAlignment = VerticalAlignment.Center
                };

                var label = new TextBlock
                {
                    Text = item.Key,
                    FontSize = 11,
                    VerticalAlignment = VerticalAlignment.Center
                };

                if (recolourable)
                {
                    colorRect.Cursor = Cursors.Hand;
                    colorRect.ToolTip = "Right-click to change color";
                    string itemKey = item.Key;
                    colorRect.MouseRightButtonUp += (s, e) =>
                    {
                        e.Handled = true;
                        ShowColorPicker(colorRect, itemKey, colorMap);
                    };
                    label.Foreground = Brushes.Black;
                }

                stackPanel.Children.Add(colorRect);
                stackPanel.Children.Add(label);
                checkBox.Content = stackPanel;

                BioConditionCheckboxes.Children.Add(checkBox);
            }
        }

        private Popup _colorPickerPopup;

        private Brush GetCellTypeBrush(string cellType)
        {
            if (string.IsNullOrEmpty(cellType) || _cellTypeColorMap == null)
                return Brushes.Black;

            if (_cellTypeColorMap.TryGetValue(cellType, out var color))
                return new SolidColorBrush(color);

            return Brushes.Black;
        }

        private void ShowColorPicker(Rectangle targetRect, string itemKey, Dictionary<string, Color> colorMap)
        {
            // Close any existing popup
            if (_colorPickerPopup != null)
                _colorPickerPopup.IsOpen = false;

            var wrapPanel = new WrapPanel { Width = 120, Margin = new Thickness(4) };

            foreach (var paletteColor in _colorPalette)
            {
                var swatch = new Rectangle
                {
                    Width = 18,
                    Height = 18,
                    Fill = new SolidColorBrush(paletteColor),
                    Stroke = new SolidColorBrush(Colors.DarkGray),
                    StrokeThickness = 1,
                    Margin = new Thickness(2),
                    Cursor = Cursors.Hand
                };

                Color capturedColor = paletteColor;
                swatch.MouseLeftButtonUp += async (s, e) =>
                {
                    // Update the color map
                    colorMap[itemKey] = capturedColor;

                    // Update the rectangle in the legend
                    targetRect.Fill = new SolidColorBrush(capturedColor);

                    // Close popup and refresh chart
                    _colorPickerPopup.IsOpen = false;
                    if (_currentData != null)
                        RefreshChart();
                    await SaveColorMapsAsync();
                };

                // Hover highlight
                swatch.MouseEnter += (s, e) => swatch.StrokeThickness = 2;
                swatch.MouseLeave += (s, e) => swatch.StrokeThickness = 1;

                wrapPanel.Children.Add(swatch);
            }

            var border = new Border
            {
                Background = new SolidColorBrush(Color.FromRgb(27, 27, 47)),  // #1B1B2F
                BorderBrush = new SolidColorBrush(Color.FromRgb(108, 99, 255)), // #6C63FF
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(4),
                Child = wrapPanel
            };

            _colorPickerPopup = new Popup
            {
                PlacementTarget = targetRect,
                Placement = PlacementMode.Right,
                StaysOpen = false,
                AllowsTransparency = true,
                Child = border
            };

            _colorPickerPopup.IsOpen = true;
        }
        /// <summary>
        /// Fire-and-forget refresh, as used by the many UI handlers that do not need to await it. A project load waits
        /// for the Explorer to be drawn with WhenChartIdleAsync.
        /// </summary>
        private void RefreshChart() => _ = RefreshChartAsync();

        /// <summary>
        /// Bumped by every request to redraw. A pass draws only while the number it started with is still the current
        /// one; requests made while a pass runs are served by one more pass that reads the state current at its start.
        /// </summary>
        private int _refreshGeneration;
        private Task _refreshLoop = Task.CompletedTask;

        /// <summary>
        /// The one path that changes what the Explorer plots. Requests a pass and returns a task that completes when the
        /// plot reflects the state at the time of the call or later (awaited by callers that must know when a
        /// seconds-long recompute has finished). A burst of requests is served by a single pass, the latest state wins,
        /// and passes never overlap, so at most one embedding is being computed at any time.
        /// </summary>
        private Task RefreshChartAsync()
        {
            _refreshGeneration++;
            if (_refreshLoop.IsCompleted)
                _refreshLoop = RunRefreshLoopAsync();
            return _refreshLoop;
        }

        private async Task RunRefreshLoopAsync()
        {
            int served;
            do
            {
                // Let the rest of a burst (one handler often asks several times) arrive before the pass reads the state.
                await Task.Yield();
                served = _refreshGeneration;
                await RefreshPassAsync(served);
            }
            while (served != _refreshGeneration);
        }

        /// <summary>True when a newer request has arrived since the pass numbered <paramref name="generation"/> began.</summary>
        private bool IsStaleRefresh(int generation) => generation != _refreshGeneration;

        /// <summary>Completes when no redraw is running, including any requested while waiting.</summary>
        public async Task WhenChartIdleAsync()
        {
            while (!_refreshLoop.IsCompleted)
            {
                try
                {
                    await _refreshLoop;
                }
                catch (Exception ex)
                {
                    // A failed redraw shows its own state in the Explorer; it must not fail the load that waited for it.
                    System.Diagnostics.Debug.WriteLine($"[WhenChartIdleAsync] {ex}");
                }
            }
        }

        /// <summary>
        /// One redraw, in five stages: the legend, the plot options, the embedding, the plot, the header. After every wait
        /// it checks whether a newer request has arrived; if so it stops without drawing, and the next pass draws the
        /// newer state.
        /// </summary>
        private async Task RefreshPassAsync(int generation)
        {
            _drawFailure = null;
            try
            {
                if (_currentData == null || _currentData.PeptideCountPerFile.Count == 0)
                {
                    ShowNoData();
                    return;
                }

                var selectedViewItem = ViewModeComboBox.SelectedItem as ComboBoxItem;
                string viewMode = selectedViewItem?.Tag?.ToString() ?? "PeptideTic";

                var selectedColorItem = ColorModeComboBox.SelectedItem as ComboBoxItem;
                string colorMode = selectedColorItem?.Tag?.ToString() ?? "TargetRatio";

                RefreshLegend(colorMode);
                var options = BuildPlotOptions(viewMode, colorMode);
                // Only an embedding uses the key markers; a failed read fails this redraw instead of dropping them.
                if (options.UsePcaView || options.UseUmapView)
                    options.AlwaysKeepProteins = await EmbeddingEngine.KeyMarkerGenesAsync(_databaseService);
                if (IsStaleRefresh(generation) || !await PrepareEmbeddingAsync(options, generation))
                    return;
                RenderPlot(options);
                if (colorMode == "TargetRatio")
                    DrawContaminantGradient();   // the scale is known once the points are drawn
                RefreshHeader(options);

                // K-means colours points by cluster computed on the displayed coordinates, so it must run AFTER UpdatePlot
                // (XData/YData and the per-point selection state now exist). A clustering is made only when asked for.
                if (colorMode == "KMeans")
                {
                    if (_clusteringAsked)
                        await ApplyKMeansAsync();
                    else
                        ShowStoredClusters();
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[RefreshChart] {ex}");
                // A redraw that failed leaves the previous picture under a header that no longer describes it: say so.
                _drawFailure = ex.GetBaseException().Message;
                RewriteHeader();
            }
        }

        /// <summary>Nothing to plot: an empty grid and an empty plot.</summary>
        private void ShowNoData()
        {
            SelectedPointsGridPanel.ClearGrid();
            ClearSelectionButton.IsEnabled = false;

            ScatterPlot.UpdatePlot(null, new ScatterPlotOptions());
        }

        /// <summary>
        /// The legend stage: each category's ticked set brought up to date, and the legend, pie and k selector of
        /// <paramref name="colorMode"/> shown and rebuilt from those sets.
        /// </summary>
        private void RefreshLegend(string colorMode)
        {
            // Each category's ticked set: every value it can show now less the unticked ones, so new values arrive
            // ticked. An empty set is not read as "all": it means nothing is ticked, and the plot greys accordingly.
            // This stage is synchronous (the chart pipeline runs it); the save of converted older lists goes on after it
            // and logs its own failure.
            _ = SyncTickedSets();

            // The k selector is only relevant in k-means mode.
            KMeansPanel.Visibility = colorMode == "KMeans" ? Visibility.Visible : Visibility.Collapsed;

            // Ensure legend and pie chart are populated for the current color mode
            if (colorMode == "BioCondition")
            {
                LegendPanelTitle.Text = "Biological Conditions";
                CheckboxScrollViewer.Visibility = Visibility.Visible;
                ContaminantRatioLegendPanel.Visibility = Visibility.Collapsed;
                DistributionPieChart.Visibility = Visibility.Visible;
                RebuildLegend(PopulateBioConditionCheckboxes);
                UpdatePieChart("BioCondition");
                BioConditionPanel.Visibility = Visibility.Visible;
            }
            else if (colorMode == "CellType" && _cellTypeColorMap != null)
            {
                LegendPanelTitle.Text = "Cell Types";
                CheckboxScrollViewer.Visibility = Visibility.Visible;
                ContaminantRatioLegendPanel.Visibility = Visibility.Collapsed;
                DistributionPieChart.Visibility = Visibility.Visible;
                RebuildLegend(PopulateCellTypeCheckboxes);
                UpdatePieChart("CellType");
                BioConditionPanel.Visibility = Visibility.Visible;
            }
            else if (colorMode == "Plate")
            {
                LegendPanelTitle.Text = "Plates";
                CheckboxScrollViewer.Visibility = Visibility.Visible;
                ContaminantRatioLegendPanel.Visibility = Visibility.Collapsed;
                DistributionPieChart.Visibility = Visibility.Visible;
                RebuildLegend(PopulatePlateCheckboxes);
                UpdatePieChart("Plate");
                BioConditionPanel.Visibility = Visibility.Visible;
            }
            else if (colorMode == "KMeans")
            {
                // The cluster distribution pie is the legend; it's refreshed by ApplyKMeansAsync after clustering.
                LegendPanelTitle.Text = "K-means Clusters";
                CheckboxScrollViewer.Visibility = Visibility.Collapsed;
                ContaminantRatioLegendPanel.Visibility = Visibility.Collapsed;
                DistributionPieChart.Visibility = Visibility.Visible;
                BioConditionPanel.Visibility = Visibility.Visible;
            }
            else
            {
                // Contaminant Ratio mode
                LegendPanelTitle.Text = "Contaminant Ratio";
                CheckboxScrollViewer.Visibility = Visibility.Collapsed;
                ContaminantRatioLegendPanel.Visibility = Visibility.Visible;
                DistributionPieChart.Visibility = Visibility.Collapsed;
                BioConditionPanel.Visibility = Visibility.Visible;
                DrawContaminantGradient();
            }

            // A cached k-means colouring must not outlive k-means mode: UpdatePlot re-applies whatever is cached.
            if (colorMode != "KMeans")
                ScatterPlot.ClearClusterColors();
        }

        /// <summary>The options stage: everything the plot draws from, read from the controls and the Explorer's state.</summary>
        private ScatterPlotOptions BuildPlotOptions(string viewMode, string colorMode) => new ScatterPlotOptions
        {
            UseLogLog = LogLogCheckBox.IsChecked == true,
            UsePcaView = viewMode == "PCA",
            UseUmapView = viewMode == "UMAP",
            ApplyBatchCorrection = BatchCorrectionCheckBox.IsChecked == true,
            BatchLabelPerFile = _plateMappingPerFile,
            UseCellTypeColoring = colorMode == "CellType",
            CellTypePredictions = _cellTypePredictions,
            CellTypeColorMap = _cellTypeColorMap,
            UseBioConditionColoring = colorMode == "BioCondition",
            BioConditionPerFile = _currentData.BiologicalConditionPerFile,
            BioConditionColorMap = GenerateBioConditionColorMap(),
            UsePlateColoring = colorMode == "Plate",
            UseKMeansColoring = colorMode == "KMeans",
            PlatePerFile = GeneratePlatePerFile(),
            PlateColorMap = GeneratePlateColorMap(),
            CheckedCellTypes = _checkedCellTypes,
            CheckedBioConditions = _checkedBioConditions,
            CheckedPlates = _checkedPlates,
            HvpResults = GetFilteredHvpResults(),
            DimRedSettings = _dimRedSettings,
            ContaminantRatioExcludedRuns = _contaminantRatioExcludedRuns,
            ExcludedByHandRuns = _excludedRunNames,
            ExclusionReasons = _exclusionReasons,
            ContaminantRatioCutoff = _lastAppliedContaminantCutoff
        };

        /// <summary>
        /// The embedding stage: the PCA or UMAP these options call for made ready off the UI thread, behind the wait
        /// screen when it must be computed, and the label purity of the labels on screen. False when a newer request
        /// arrived meanwhile (the pass then stops without drawing).
        /// </summary>
        private async Task<bool> PrepareEmbeddingAsync(ScatterPlotOptions options, int generation)
        {
            // Run heavy PCA/UMAP on a background thread behind the wait screen, unless the embedding these inputs call for
            // is stored or cached already (the plot keys embeddings by their content). Anything that changes what the
            // embedding is built from (data, proteins, settings, batch correction, the cohort with grey dots hidden, the
            // labels of a guided embedding) gives a new key and so a compute here, never a freeze in UpdatePlot.
            if (options.UsePcaView || options.UseUmapView)
            {
                // The content key reads every quantity once per data object: do that off the UI thread.
                var data = _currentData;
                await Task.Run(() => EmbeddingEngine.PrepareContentKey(data));
                if (IsStaleRefresh(generation))
                    return false;
            }
            bool needsHeavyCompute = (options.UsePcaView || options.UseUmapView)
                                  && !ScatterPlot.HasEmbeddingFor(_currentData, options);
            bool willInvalidate = needsHeavyCompute && !ScatterPlot.NeedsPcaCompute;

            MainWindow? mainWindow = null;
            if (needsHeavyCompute)
            {
                mainWindow = Window.GetWindow(this) as MainWindow;
                // Inside a project load the load owns the wait screen: report on it, never hide it.
                bool loadOwnsOverlay = mainWindow?.IsLoadingProjectData == true;
                try
                {
                    if (mainWindow != null)
                    {
                        string computeType = options.UseUmapView ? "UMAP" : "PCA";
                        if (loadOwnsOverlay)
                        {
                            mainWindow.LoadingOverlay.SetProgress($"Computing {computeType}...");
                            await Task.Delay(50); // as below, so the order of work during a load is unchanged
                        }
                        else
                        {
                            if (willInvalidate && !ScatterPlot.NeedsPcaCompute)
                                mainWindow.LoadingOverlay.SetMessage($"Recomputing {computeType}");
                            else
                                mainWindow.LoadingOverlay.SetMessage($"Computing {computeType}");
                            mainWindow.LoadingOverlay.SetProgress("This may take a moment...");
                            mainWindow.LoadingOverlay.Show();
                            await Task.Delay(50); // Let UI render the overlay
                        }
                    }

                    // Precompute on a background thread; UpdatePlot then draws from the filled caches. Skipped when a
                    // newer request arrived during the delay: the next pass computes for that state instead.
                    if (!IsStaleRefresh(generation))
                        await ScatterPlot.PrecomputeIfNeededAsync(_currentData, options);
                }
                finally
                {
                    if (!loadOwnsOverlay)
                        mainWindow?.LoadingOverlay.Hide();
                }
                if (IsStaleRefresh(generation))
                    return false;
            }

            // The UMAP header shows the label purity for the labels on screen; a layout reused under new labels has it
            // computed here, off the UI thread.
            if (options.UseUmapView)
            {
                await ScatterPlot.PrepareLabelPurityAsync(_currentData, options);
                if (IsStaleRefresh(generation))
                    return false;
            }
            return true;
        }

        /// <summary>The render stage: the plot drawn from the options, and what is read from the drawn points.</summary>
        private void RenderPlot(ScatterPlotOptions options)
        {
            ScatterPlot.UpdatePlot(_currentData, options);

            // All dots start as selected, so enable the clear button
            ClearSelectionButton.IsEnabled = true;

            // Deferred SelectionChanged event is now handled inside UpdatePlot itself
            // (via Dispatcher.BeginInvoke at DispatcherPriority.Loaded). This ensures
            // every caller of UpdatePlot (RefreshChart, SizeChanged, etc.) gets the
            // deferred event automatically, eliminating the need for a duplicate here.
            //
            // ExclusionReasons are already set by the synchronous UpdateSelectionWithFilters
            // call inside UpdatePlot, so we can safely read them here.
            UpdateExcludedRunsGrid();
        }

        /// <summary>The header stage: the plot header and the batch-correction warning, read from what was drawn.</summary>
        private void RefreshHeader(ScatterPlotOptions options)
        {
            UpdatePlotHeader(_currentData.PeptideCountPerFile.Count, options);

            // Surface any batch-correction warning (skipped / fell back to plate-only / failed) in the plot header.
            UpdateBatchCorrectionWarning();
        }

        /// <summary>The legend is rebuilt from the sets on every pass, so its boxes always show what the plot applies.</summary>
        private void RebuildLegend(Action populate)
        {
            bool suppressed = _suppressCheckboxEvents;
            _suppressCheckboxEvents = true;
            try
            {
                populate();
            }
            finally
            {
                _suppressCheckboxEvents = suppressed;
            }
        }

        /// <summary>
        /// What an exported image of the plot carries besides the plot: the header as shown above it (view, counts,
        /// cells in the embedding, warnings) and the legend of the colour mode on screen, with unticked values marked.
        /// </summary>
        private PlotExportInfo BuildExportInfo()
        {
            // The header in the figure's own number format, as its axes: the same on every machine.
            var header = new List<string>
            {
                _currentData != null && _lastHeaderOptions != null
                    ? InExportCulture(() => BuildPlotHeader(_currentData.PeptideCountPerFile.Count, _lastHeaderOptions))
                    : PlotGroupBoxHeader.Text,
            };
            if (BatchCorrectionWarningText.Visibility == Visibility.Visible)
                header.Add(BatchCorrectionWarningText.Text);

            string mode = CurrentColoringMode();
            var legend = new List<PlotLegendEntry>();
            string title = LegendPanelTitle.Text;
            if (_moduleName != null && _lastHeaderOptions?.UseUmapView == true)
            {
                // The points are painted by module share, whatever Color by says: this is their legend.
                title = ModuleScoreCaption.Text;
                double maximum = ScatterPlot.MaximumModuleShare;
                foreach (double step in maximum > 0 ? new[] { 1, 0.75, 0.5, 0.25, 0 } : new[] { 0.0 })
                    legend.Add(new PlotLegendEntry(InExportCulture(() => (step * maximum).ToString("P2")), ScatterPlotControl.GetModuleScaleColor(step), true));
                legend.Add(new PlotLegendEntry("No score", ScatterPlotControl.NoModuleScoreColour, true));
            }
            else if (mode == "KMeans")
            {
                foreach (var kv in _clusterColorMap.OrderBy(kv => ParseClusterId(kv.Key)))
                    legend.Add(new PlotLegendEntry(kv.Key, kv.Value, true));
            }
            else if (mode == "TargetRatio")
            {
                title = "Contaminant ratio";
                double maximum = ScatterPlot.ContaminantScaleMaximum;
                foreach (double step in new[] { 1, 0.75, 0.5, 0.25, 0 })
                    legend.Add(new PlotLegendEntry(InExportCulture(() => (step * maximum).ToString("P2")), ColorMapper.GetViridisColor(step), true));
            }
            else
            {
                foreach (var box in BioConditionCheckboxes.Children.OfType<CheckBox>())
                {
                    var swatch = (box.Content as Panel)?.Children.OfType<Rectangle>().FirstOrDefault();
                    var colour = (swatch?.Fill as SolidColorBrush)?.Color ?? Colors.Gray;
                    legend.Add(new PlotLegendEntry(box.Tag as string ?? "", colour, box.IsChecked == true));
                }
            }
            return new PlotExportInfo { HeaderLines = header, LegendTitle = title, Legend = legend };
        }

        /// <summary>
        /// The number format of an exported figure: the invariant one, as its axes are written, with the percent sign next to
        /// the number.
        /// </summary>
        private static readonly CultureInfo ExportCulture = MakeExportCulture();

        private static CultureInfo MakeExportCulture()
        {
            var culture = (CultureInfo)CultureInfo.InvariantCulture.Clone();
            culture.NumberFormat.PercentPositivePattern = 1;
            culture.NumberFormat.PercentNegativePattern = 1;
            return culture;
        }

        private static string InExportCulture(Func<string> write)
        {
            var screen = CultureInfo.CurrentCulture;
            CultureInfo.CurrentCulture = ExportCulture;
            try { return write(); }
            finally { CultureInfo.CurrentCulture = screen; }
        }

        /// <summary>
        /// Reports that the automatic cell-type classification failed. Shown in the plot header until the next
        /// predictions arrive.
        /// </summary>
        public void ShowClassificationFailure(string reason)
        {
            // The header is one running line: a message written as paragraphs is folded into it.
            _classificationFailure = string.IsNullOrWhiteSpace(reason)
                ? "no reason given"
                : System.Text.RegularExpressions.Regex.Replace(reason.Trim(), @"\s+", " ");
            RewriteHeader();
        }

        /// <summary>Header notes for failures outside the embedding: classification and drawing.</summary>
        private string FailureNotes()
        {
            string notes = "";
            if (!string.IsNullOrEmpty(_classificationFailure))
                notes += "  |  Automatic classification failed: " + _classificationFailure;
            if (!string.IsNullOrEmpty(_drawFailure))
                notes += "  |  Drawing failed: " + _drawFailure;
            return notes;
        }

        /// <summary>Rebuilds the header from the last options, or shows the failure notes alone when there are none.</summary>
        private void RewriteHeader()
        {
            if (_currentData != null && _lastHeaderOptions != null)
            {
                try
                {
                    UpdatePlotHeader(_currentData.PeptideCountPerFile.Count, _lastHeaderOptions);
                    return;
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"[RewriteHeader] {ex}");
                }
            }
            // No header to rebuild: keep the text shown, with its failure notes replaced by the current ones.
            string text = StripFailureNotes(PlotGroupBoxHeader.Text) + FailureNotes();
            if (text.StartsWith(HeaderSeparator, StringComparison.Ordinal))
                text = text.Substring(HeaderSeparator.Length);
            PlotGroupBoxHeader.Text = text;
        }

        private const string HeaderSeparator = "  |  ";

        /// <summary>The header text up to its first failure note (see <see cref="FailureNotes"/>).</summary>
        private static string StripFailureNotes(string header)
        {
            if (string.IsNullOrEmpty(header)) return "";
            int cut = -1;
            foreach (var marker in new[] { "Automatic classification failed: ", "Drawing failed: " })
            {
                int i = header.IndexOf(marker, StringComparison.Ordinal);
                if (i >= 0 && (cut < 0 || i < cut)) cut = i;
            }
            if (cut < 0) return header;
            string head = header.Substring(0, cut);
            return head.EndsWith(HeaderSeparator, StringComparison.Ordinal)
                ? head.Substring(0, head.Length - HeaderSeparator.Length)
                : head;
        }

        /// <summary>Shows/hides the batch-correction warning in the plot header based on the scatter's last run.</summary>
        private void UpdateBatchCorrectionWarning()
        {
            // Every reason the embedding is not what the settings asked for belongs here: batch correction that
            // fell back or failed, a detection floor that was ignored, and a UMAP engine that could not load.
            // Only meaningful for PCA/UMAP; the Peptide vs TIC scatter has no embedding.
            string view = (ViewModeComboBox?.SelectedItem as ComboBoxItem)?.Tag?.ToString();
            bool embedded = view == "PCA" || view == "UMAP";
            var parts = new List<string>();
            if (embedded)
            {
                foreach (var w in new[] { ScatterPlot?.BatchCorrectionWarning, ScatterPlot?.CoverageFloorWarning,
                                          ScatterPlot?.PcaConvergenceWarning,
                                          view == "UMAP" ? ScatterPlot?.GuidanceWarning : null,
                                          view == "UMAP" ? ScatterPlot?.UmapEngineWarning : null })
                    if (!string.IsNullOrEmpty(w)) parts.Add(w);
            }
            string msg = parts.Count > 0 ? string.Join("   |   ", parts) : null;
            if (string.IsNullOrEmpty(msg))
            {
                BatchCorrectionWarningText.Visibility = Visibility.Collapsed;
                BatchCorrectionWarningText.ToolTip = null;
            }
            else
            {
                BatchCorrectionWarningText.Text = "⚠ " + msg;
                BatchCorrectionWarningText.ToolTip = msg; // full text on hover (header may trim)
                BatchCorrectionWarningText.Visibility = Visibility.Visible;
            }
        }

        private Dictionary<string, string> GeneratePlatePerFile()
        {
            var platePerFile = new Dictionary<string, string>();

            if (_plateMappingPerFile == null || _plateMappingPerFile.Count == 0)
                return platePerFile;

            // Names by plate id from the filter service, the source the histogram uses. Pairing the sorted ids with the
            // colour map's key order put runs on the wrong plate whenever the two orders differed ("Plate 8" and
            // "Plate 10" sort one way by id and the other way by name).
            foreach (var kvp in _plateMappingPerFile)
                platePerFile[kvp.Key] = PlateDisplayName(kvp.Value, _plateIdToName);

            return platePerFile;
        }

        private List<HvpResult> GetFilteredHvpResults()
        {
            var selectedItem = ViewModeComboBox.SelectedItem as ComboBoxItem;
            string viewMode = selectedItem?.Tag?.ToString() ?? "PeptideTic";
            bool isPcaOrUmap = viewMode == "PCA" || viewMode == "UMAP";

            if (!isPcaOrUmap || _hvpResults == null || _hvpResults.Count == 0)
            {
                return _hvpResults;
            }

            // Filter OFF must mean "use every quantified protein". _hvpResults carries IsHighlyVariable = true for
            // the top 2000 of the ranking pool, and the embedding keeps only flagged proteins - so returning the
            // list unchanged here silently restricted PCA/UMAP to those 2000 even with the box unchecked. On a
            // 4000-protein Astral dataset that dropped half the quantified proteome from every embedding without
            // the user asking, and would be described incorrectly in a paper. Returning null makes the consumer
            // fall through to its all-proteins branch.
            if (_dimRedSettings == null || !_dimRedSettings.UseHvpFilter)
            {
                _hvpUnscored = false;
                return null;
            }

            {
                // If VST never ran (too few proteins cleared the detection filter — e.g. a filtered view with under
                // ~20 cells), every VarianceStandardized is 0.0 and this ordering degenerates to "alphabetically
                // first N" while still being labelled "top N highly variable". Fall back to ALL proteins instead of
                // silently handing PCA/UMAP an arbitrary protein set; UpdatePlotHeader flags it to the user.
                if (!_hvpResults.Any(h => h.IsScored))
                {
                    _hvpUnscored = true;
                    return _hvpResults;
                }
                _hvpUnscored = false;

                // Return only top N proteins by VarianceStandardized
                return _hvpResults
                    .Where(h => h.IsScored)
                    .OrderByDescending(h => h.VarianceStandardized)
                    .Take(_dimRedSettings?.HvpCount ?? DimensionReductionSettings.CreateDefaults().HvpCount)
                    .Select(h => new HvpResult
                    {
                        ProteinId = h.ProteinId,
                        Mean = h.Mean,
                        Variance = h.Variance,
                        VarianceExpected = h.VarianceExpected,
                        VarianceStandardized = h.VarianceStandardized,
                        DetectionCount = h.DetectionCount,
                        DetectionRate = h.DetectionRate,
                        Rank = h.Rank,
                        IsScored = h.IsScored,
                        IsHighlyVariable = true  // Mark all selected as HVP
                    })
                    .ToList();
            }
        }

        /// <summary>
        /// Short tag for the header when negative controls changed the data (background removed, blank runs left out);
        /// empty otherwise. Set by the host on every load.
        /// </summary>
        public string NegativeControlTag { get; set; } = string.Empty;

        /// <summary>
        /// The counts the Explorer states, every one taken inside the data it shows: its files; those selected (the
        /// selection less the runs excluded by hand, the cells the pie, the Selected Points tab and the analyses count);
        /// those with a cell-type prediction (a prediction for a run the filters left out, or one without a type, does
        /// not count, so this never exceeds the files); and the plates those files come from. The header and the state
        /// dump read them here.
        /// </summary>
        public (int Files, int Selected, int WithPredictions, int Plates) ExplorerCounts()
        {
            if (_currentData == null)
                return (0, 0, 0, 0);
            var runs = _currentData.PeptideCountPerFile.Keys;
            int withPredictions = _cellTypePredictions == null
                ? 0
                : runs.Count(run => _cellTypePredictions.TryGetValue(run, out var prediction) && prediction?.TopCellType != null);
            var platePerFile = GeneratePlatePerFile();
            int plates = runs.Select(run => platePerFile.TryGetValue(run, out var plate) ? plate : null)
                .Where(plate => !string.IsNullOrEmpty(plate)).Distinct(StringComparer.Ordinal).Count();
            int selected = ScatterPlot.DataPoints.Count(p => p.IsSelected && !_excludedRunNames.Contains(p.RunName));
            return (runs.Count, selected, withPredictions, plates);
        }

        /// <summary>
        /// The runs of the data on screen whose shown result the not-in-reference rank flags, marked or Unassigned
        /// (<see cref="ConfidenceThresholdView.IsMarked"/>).
        /// </summary>
        public int NotInReferenceCount() =>
            _currentData == null || _cellTypePredictions == null
                ? 0
                : _currentData.PeptideCountPerFile.Keys.Count(run => _cellTypePredictions.TryGetValue(run, out var prediction)
                    && ConfidenceThresholdView.IsMarked(prediction));

        /// <summary>
        /// Writes the Peptide/TIC header again after the selection changed in place (a lasso, a legend tick, a clear), so
        /// its selected count stays the pie's. The embedding views state no such count.
        /// </summary>
        private void RefreshHeaderCounts()
        {
            if (_currentData == null || _lastHeaderOptions == null || _lastHeaderOptions.UsePcaView || _lastHeaderOptions.UseUmapView)
                return;
            UpdatePlotHeader(_currentData.PeptideCountPerFile.Count, _lastHeaderOptions);
        }

        private void UpdatePlotHeader(int fileCount, ScatterPlotOptions options)
        {
            _lastHeaderOptions = options;
            PlotGroupBoxHeader.Text = BuildPlotHeader(fileCount, options);
        }

        /// <summary>
        /// The header above the plot, its numbers in the current culture: what the plot shows and what was done to the data
        /// for it, read from the plot and its embedding, not from what the settings ask for.
        /// </summary>
        private string BuildPlotHeader(int fileCount, ScatterPlotOptions options)
        {
            string baseHeader;

            if (options.UsePcaView)
            {
                baseHeader = "PCA - Principal Component Analysis";
            }
            else if (options.UseUmapView)
            {
                string engine = ScatterPlot.UmapEngineUsed;
                baseHeader = string.IsNullOrEmpty(engine) ? "UMAP" : $"UMAP ({engine})";
                var purity = ScatterPlot.LabelPurity;
                if (purity.HasValue)
                    baseHeader += $"  |  Label purity: {purity.Value:F2}";
                if (ScatterPlot.GuidedClasses.Count > 0)
                    baseHeader += "  [guided]";
            }
            else if (options.UseCellTypeColoring && _cellTypePredictions != null)
            {
                var counts = ExplorerCounts();
                int notInReference = NotInReferenceCount();
                baseHeader = $"{XyAxisLabel()} ({fileCount} files ({counts.Selected} selected), {counts.WithPredictions} with cell type predictions"
                    + (notInReference > 0 ? $", {notInReference} unlike the reference)" : ")");
            }
            else if (options.UseBioConditionColoring && _currentData.BiologicalConditionPerFile.Count > 0)
            {
                int conditionCount = _currentData.BiologicalConditionPerFile.Values.Where(c => !string.IsNullOrEmpty(c)).Distinct().Count();
                baseHeader = $"{XyAxisLabel()} ({fileCount} files ({ExplorerCounts().Selected} selected), {conditionCount} biological conditions)";
            }
            else if (options.UsePlateColoring && options.PlateColorMap != null && options.PlateColorMap.Count > 0)
            {
                var counts = ExplorerCounts();
                baseHeader = $"{XyAxisLabel()} ({fileCount} files ({counts.Selected} selected), {counts.Plates} plates)";
            }
            else
            {
                baseHeader = $"{XyAxisLabel()} ({fileCount} files ({ExplorerCounts().Selected} selected))";
            }

            // Runs the Peptide/TIC view could not place because their total intensity is not a finite number are said,
            // not silently missing: they are in the data, but on no plot of this view.
            int notFinite = (options.UsePcaView || options.UseUmapView) ? 0 : ScatterPlot.RunsWithoutFiniteTotalIntensity;
            if (notFinite > 0)
                baseHeader += $"  |  {notFinite} {(notFinite == 1 ? "run" : "runs")} without a finite total intensity, not drawn";

            // State how many proteins the embedding actually used. Which proteins enter PCA/UMAP is a methods-level
            // decision, and it was previously invisible - the filter checkbox did not mean what it appeared to.
            // An embedding that could not be computed says why first, before any count that describes it.
            string embeddingFailure = (options.UsePcaView || options.UseUmapView)
                ? ScatterPlot.EmbeddingFailure(options.UseUmapView)
                : null;
            if (!string.IsNullOrEmpty(embeddingFailure))
                baseHeader += "  |  " + embeddingFailure;

            if (options.UsePcaView || options.UseUmapView)
            {
                // The count that matters is what entered the embedding, after HVP selection AND the detection
                // floor. Reporting the dataset's protein count here contradicted the floor note beside it.
                int used = ScatterPlot.EmbeddingProteinCount;
                if (used <= 0)
                    used = options.HvpResults?.Count(h => h.IsHighlyVariable)
                           ?? _currentData?.ProteinQuantMatrix?.Count
                           ?? 0;
                if (used > 0)
                {
                    bool filtered = options.DimRedSettings?.UseHvpFilter == true && !_hvpUnscored;
                    baseHeader += filtered
                        ? (ScatterPlot.HvpRankedOnCells > 0 ? $"  |  {used:N0} proteins in embedding (top HVPs of {ScatterPlot.HvpRankedOnCells:N0} cells)" : $"  |  {used:N0} proteins in embedding (top HVPs)")
                        : $"  |  {used:N0} proteins in embedding";
                }

                // How much of the matrix was imputed rather than measured. At high missingness the embedding is
                // substantially a statement about detection, and the reader should be told so on the figure.
                double missing = ScatterPlot.LastMissingRate;
                if (missing > 0)
                    baseHeader += $"  |  {missing:P0} missing";

                // Preprocessing that changes what the picture means has to be visible on the picture. A reader
                // cannot tell a depth-regressed, smoothed embedding from a raw one by looking at it.
                int cohortN = ScatterPlot.EmbeddingCohortSize;
                if (cohortN > 0)
                    baseHeader += $"  |  {cohortN:N0} cells in embedding";

                int floorDropped = ScatterPlot.CoverageFloorDropped;
                if (floorDropped > 0)
                    baseHeader += $"  |  -{floorDropped:N0} below detection floor";
                int rescued = ScatterPlot.MarkersRescued;
                if (rescued > 0)
                    baseHeader += $"  |  {rescued:N0} key-marker protein group{(rescued == 1 ? "" : "s")} kept below the floor";
                if (ScatterPlot.DepthRegressed)
                    baseHeader += options.DimRedSettings?.AllStepsOnMeasuredValues == true ? "  |  depth regressed on measured values" : "  |  depth regressed after filling";
                int smoothK = ScatterPlot.SmoothingApplied;
                // By the earlier rule the z-scores on measured values put every other smoothed value back to 0.
                bool smoothedMeasuredOnly = options.DimRedSettings is { AllStepsOnMeasuredValues: false, ZScoreScale: true, ScaleOnObservedValues: true };
                if (smoothK > 0)
                    baseHeader += smoothedMeasuredOnly ? $"  |  kNN-smoothed (k={smoothK}), measured values only" : $"  |  kNN-smoothed (k={smoothK})";
                if (options.DimRedSettings?.ZScoreScale == true)
                    baseHeader += options.DimRedSettings.ScaleOnObservedValues ? "  |  z-scored on measured values" : "  |  z-scored with missing values filled";
                if (ScatterPlot.BatchesCorrected > 0 && options.DimRedSettings != null)
                    baseHeader += options.DimRedSettings.CombatOnObservedValues ? "  |  batch correction on measured values" : "  |  batch correction after filling";

                // The depth diagnostic. Above roughly 0.5 the leading components are tracking how deeply each
                // cell was measured, and the populations on screen may be depth strata rather than biology.
                double depthRho = ScatterPlot.DepthPcCorrelation;
                if (!double.IsNaN(depthRho))
                    baseHeader += depthRho >= 0.5
                        ? $"  |  DEPTH-DRIVEN (PC vs depth {depthRho:F2})"
                        : $"  |  depth {depthRho:F2}";

                // Say when the embedding was rebuilt on a subset. Two identical-looking UMAPs computed on
                // different cohorts are not comparable, so the cohort has to be visible on the figure itself.
                int droppedByPopulation = ScatterPlot.LastExcludedByPopulationFilter;
                if (droppedByPopulation > 0)
                    baseHeader += $"  |  recomputed without {droppedByPopulation} hidden cell{(droppedByPopulation == 1 ? "" : "s")}";

                if (ScatterPlot.LastCohortTooSmall && string.IsNullOrEmpty(embeddingFailure))
                    baseHeader += "  |  too few cells left to compute an embedding: re-check a population";
            }

            // The HVP filter was asked for but nothing could be scored, so it was bypassed. Say so — a silent
            // fallback would present an embedding computed on ALL proteins as a highly-variable-protein embedding.
            if (_hvpUnscored && options.DimRedSettings?.UseHvpFilter == true)
                baseHeader += "  |  HVP filter inactive: too few cells to score variability, so all proteins are used";

            if (ClassifierMethods.EarlierCalculationNote(_cellTypePredictions?.Values) is { Length: > 0 } earlier) baseHeader += HeaderSeparator + earlier;
            baseHeader += FailureNotes();

            // The data themselves were changed before any of the above: say so on every view.
            if (!string.IsNullOrEmpty(NegativeControlTag))
                baseHeader += "  |  " + NegativeControlTag;
            return baseHeader;
        }

        private void LogLogCheckBox_Changed(object sender, RoutedEventArgs e)
        {
            // Log-log and Batch Correction both come here; each redraws the axes the clusters are made on.
            AskForClustersOnNewAxes();
            if (_currentData != null)
            {
                RefreshChart();
            }
        }

        private void ClearSelectionButton_Click(object sender, RoutedEventArgs e)
        {
            // Suppress checkbox events during bulk clear
            _suppressCheckboxEvents = true;

            try
            {
                // Clear polygon selection
                ScatterPlot.ClearSelection();

                // Clear checkbox selections: nothing is ticked now, and a refresh keeps it that way.
                UntickAllShown();
                _checkedCellTypes.Clear();
                _checkedBioConditions.Clear();
                _checkedPlates.Clear();

                // Uncheck all checkboxes visually
                foreach (var child in BioConditionCheckboxes.Children)
                {
                    if (child is CheckBox cb)
                    {
                        cb.IsChecked = false;
                    }
                }

                // Clear UI panels
                SelectedPointsGridPanel.ClearGrid();
                ClearSelectionButton.IsEnabled = false;
                _currentSelectedPoints = new List<DataPoint>();
                _isLassoActive = false;
            }
            finally
            {
                _suppressCheckboxEvents = false;
            }
        }

        private async void SelectAllButton_Click(object sender, RoutedEventArgs e)
        {
            Task conversionSaved = Task.CompletedTask;
            _suppressCheckboxEvents = true;

            try
            {
                // Every category, not only the one on screen: a population unticked under another colour mode would
                // otherwise stay greyed after Select All.
                TickAll();
                conversionSaved = SyncTickedSets();
                RebuildLegend(RefreshCheckboxUI);
                if (LegendChecksDefineEmbeddingCohort())
                {
                    // With grey dots hidden in PCA or UMAP the populations unticked before are missing from the
                    // embedding itself: the refresh path recomputes it with every cell, as a legend tick does.
                    ScatterPlot.ClearLasso();
                    RefreshChart();
                }
                else
                {
                    ScatterPlot.SelectAll();
                }

                _isLassoActive = false;
                ClearSelectionButton.IsEnabled = false;
            }
            finally
            {
                _suppressCheckboxEvents = false;
            }
            await conversionSaved;
            await SaveCheckedStatesAsync();
        }

        /// <summary>
        /// After a legend tick changed which populations are checked. With grey dots hidden in PCA or UMAP the checked
        /// populations decide which cells build the embedding, so the change goes through the refresh path, which
        /// recomputes the embedding from the cells left; otherwise only the greying changes.
        /// </summary>
        /// <summary>Applies a legend tick and saves the ticks; the task ends once they are saved.</summary>
        private async Task OnLegendChecksChanged()
        {
            if (LegendChecksDefineEmbeddingCohort())
            {
                // The pass redraws, recomputes and rebuilds the excluded-runs grid itself.
                RefreshChart();
            }
            else
            {
                ScatterPlot.UpdateSelectionWithFilters(_checkedCellTypes, _checkedBioConditions, _checkedPlates, userInteraction: true);
                UpdateExcludedRunsGrid();
            }
            await SaveCheckedStatesAsync();
        }

        /// <summary>True when the legend's checked populations decide which cells enter the embedding on screen.</summary>
        private bool LegendChecksDefineEmbeddingCohort()
        {
            if (_currentData == null || HideGreyDotsCheckBox.IsChecked != true)
                return false;
            string viewMode = (ViewModeComboBox.SelectedItem as ComboBoxItem)?.Tag?.ToString();
            return viewMode == "PCA" || viewMode == "UMAP";
        }

        private bool _hideGreyRecomputing;

        private async void HideGreyDotsCheckBox_Changed(object sender, RoutedEventArgs e)
        {
            if (_suppressCheckboxEvents) return;

            ScatterPlot.SetHideUnselected(HideGreyDotsCheckBox.IsChecked == true);

            // Sticky per project: this is part of the cohort definition, not a transient view toggle.
            await SaveCheckedStatesAsync();

            // In PCA/UMAP the greyed cells are not merely dimmed - they were used to BUILD the axes. Hiding them
            // therefore has to rebuild the embedding from the remaining cells, otherwise the survivors are shown
            // in a space defined partly by data the user just removed. In the raw scatter views the axes are
            // per-cell measurements, so hiding is purely cosmetic and no recompute is needed.
            var selectedItem = ViewModeComboBox.SelectedItem as ComboBoxItem;
            string viewMode = selectedItem?.Tag?.ToString() ?? "PeptideTic";
            if (_currentData == null || (viewMode != "PCA" && viewMode != "UMAP"))
                return;

            // The embedding is built again from the cells that remain, so clusters made on the previous axes are made again.
            AskForClustersOnNewAxes();

            // The recompute takes seconds on a real dataset. Await it and hold the checkbox disabled meanwhile,
            // so a second toggle cannot queue an overlapping embedding computation on top of the first.
            if (_hideGreyRecomputing) return;
            _hideGreyRecomputing = true;
            HideGreyDotsCheckBox.IsEnabled = false;
            try
            {
                await RefreshChartAsync();
            }
            finally
            {
                HideGreyDotsCheckBox.IsEnabled = true;
                _hideGreyRecomputing = false;
            }
        }

        private System.Windows.Threading.DispatcherTimer _contaminantCutoffDebounce;
        private double _pendingContaminantCutoff = 1.0;

        private void ContaminantCutoffSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (!_isInitialized) return;

            double percent = ContaminantCutoffSlider.Value;
            // As it is in force: the slider steps by whole percent, but a project may hold a cutoff between two.
            ContaminantCutoffValueLabel.Text = percent >= 100 ? "Off" : $"{percent:0.####}%";

            double newCutoff = percent / 100.0;
            if (Math.Abs(newCutoff - _lastAppliedContaminantCutoff) < 0.005)
            {
                // Back at the value that is already applied - drop any pending pass so a drag that returns to where
                // it started does not re-run the pipeline for nothing.
                _contaminantCutoffDebounce?.Stop();
                return;
            }

            // Debounce, like the k-means spinner above. The slider is continuous (no tick snapping), and every raise
            // runs the whole filter pipeline - three deep copies of the protein quant matrix plus the O(n^2 log n)
            // HVP LOESS fit - synchronously on this thread, with no loading overlay. Firing per tick froze the window
            // for the length of the drag; coalescing into one pass once the user settles keeps the reported numbers
            // identical while the UI stays alive.
            _pendingContaminantCutoff = newCutoff;

            if (_contaminantCutoffDebounce == null)
            {
                _contaminantCutoffDebounce = new System.Windows.Threading.DispatcherTimer
                {
                    Interval = TimeSpan.FromMilliseconds(400)
                };
                _contaminantCutoffDebounce.Tick += (s, ev) =>
                {
                    _contaminantCutoffDebounce.Stop();
                    if (Math.Abs(_pendingContaminantCutoff - _lastAppliedContaminantCutoff) < 0.005)
                        return;

                    // Set before raising: the filter pass ends up back in UpdateChart, which reads
                    // _lastAppliedContaminantCutoff as the cutoff currently in force.
                    _lastAppliedContaminantCutoff = _pendingContaminantCutoff;
                    ContaminantRatioCutoffChanged?.Invoke(this, _pendingContaminantCutoff);
                };
            }
            _contaminantCutoffDebounce.Stop();
            _contaminantCutoffDebounce.Start();
        }

        private void DrawContaminantGradient()
        {
            GradientCanvas.Children.Clear();

            double gradientWidth = 25;
            double gradientHeight = 180;
            double offsetX = 10;
            double offsetY = 5;
            int segments = 50;
            double segmentHeight = gradientHeight / segments;

            // The scale the points on screen are drawn on, from the plot itself: it leaves out the runs the view does not
            // draw, so the ratios of all runs would label the colours wrongly.
            double maxRatio = ScatterPlot.ContaminantScaleMaximum;
            if (maxRatio <= 0) maxRatio = 1.0;

            // Draw gradient bar
            for (int i = 0; i < segments; i++)
            {
                double value = 1.0 - ((double)i / segments);
                var color = ColorMapper.GetViridisColor(value);
                var rect = new System.Windows.Shapes.Rectangle
                {
                    Width = gradientWidth,
                    Height = segmentHeight + 1,
                    Fill = new System.Windows.Media.SolidColorBrush(color)
                };
                Canvas.SetLeft(rect, offsetX);
                Canvas.SetTop(rect, offsetY + i * segmentHeight);
                GradientCanvas.Children.Add(rect);
            }

            // Border
            var border = new System.Windows.Shapes.Rectangle
            {
                Width = gradientWidth,
                Height = gradientHeight,
                Stroke = System.Windows.Media.Brushes.Black,
                StrokeThickness = 1,
                Fill = null
            };
            Canvas.SetLeft(border, offsetX);
            Canvas.SetTop(border, offsetY);
            GradientCanvas.Children.Add(border);

            // Labels
            double labelX = offsetX + gradientWidth + 5;
            AddGradientLabel($"{maxRatio * 100:F1}%", labelX, offsetY - 3);
            AddGradientLabel($"{maxRatio * 50:F1}%", labelX, offsetY + gradientHeight / 2 - 5);
            AddGradientLabel("0%", labelX, offsetY + gradientHeight - 8);
        }

        private void AddGradientLabel(string text, double x, double y)
        {
            var label = new TextBlock
            {
                Text = text,
                FontSize = 10,
                Foreground = new System.Windows.Media.SolidColorBrush(
                    System.Windows.Media.Color.FromRgb(71, 85, 105))
            };
            Canvas.SetLeft(label, x);
            Canvas.SetTop(label, y);
            GradientCanvas.Children.Add(label);
        }

        private void ExcludedRunsGrid_LoadingRow(object sender, DataGridRowEventArgs e)
        {
            e.Row.Header = (e.Row.GetIndex() + 1).ToString();
        }

        private void UpdateExcludedRunsGrid()
        {
            var excludedData = ScatterPlot.DataPoints
                .Where(p => p.ExclusionReasons != ExclusionReason.None)
                .Select(p => new SelectedPointData
                {
                    RunName = p.RunName,
                    BiologicalCondition = p.BiologicalCondition ?? "",
                    PeptideCount = p.PeptideCount,
                    TicValue = p.TicValue,
                    ProteinCount = p.ProteinCount,
                    ContaminantRatioPercent = $"{p.ContaminantRatio * 100:F2}%",
                    ContaminantRatio = p.ContaminantRatio,
                    Score = p.PredictionScore?.CompositeScore,
                    ExclusionReason = p.ExclusionDetail ?? ""
                }).ToList();

            ExcludedRunsGrid.ItemsSource = excludedData;
            ExcludedRunsTab.Header = excludedData.Count > 0
                ? $"Excluded Runs ({excludedData.Count})"
                : "Excluded Runs";
        }

        private void ScatterPlot_SelectionChanged(object? sender, PlotSelectionChangedEventArgs e)
        {


            _currentSelectedPoints = e.SelectedPoints;

            // Keep the distribution pie chart in sync with the current selection (filters + lasso, minus manual
            // exclusions). Fires on every selection change — unchecking a condition, lassoing, clearing — so the pie
            // always matches the Selected Points tab and the PLP export.
            UpdatePieChart(CurrentColoringMode());
            RefreshHeaderCounts();

            // A lasso combines with the ticks of every category, so the legend stays in use under it.
            _isLassoActive = ScatterPlot.HasPolygonSelection();

            if (e.SelectedPoints.Count > 0)
            {
                SelectedPointsGridPanel.UpdateGrid(BuildSelectedPointsGrid(e.SelectedPoints));
                UpdateSelectionRuleText();
                ClearSelectionButton.IsEnabled = true;
            }
            else
            {
                // Selection is empty. Only a clear the user asked for (a click on blank plot area) erases the legend
                // choices, as the Clear button does; an empty intersection of the legend's own choices is a cohort
                // like any other, and erasing it would lose choices that re-ticking one box should bring back.
                bool hadCheckedItems = _checkedCellTypes.Count > 0 || _checkedBioConditions.Count > 0 || _checkedPlates.Count > 0;

                if (hadCheckedItems && e.ClearedByUser)
                {

                    _suppressCheckboxEvents = true;
                    try
                    {
                        UntickAllShown();
                        _checkedCellTypes.Clear();
                        _checkedBioConditions.Clear();
                        _checkedPlates.Clear();

                        foreach (var child in BioConditionCheckboxes.Children)
                        {
                            if (child is CheckBox cb)
                            {
                                cb.IsChecked = false;
                            }
                        }
                    }
                    finally
                    {
                        _suppressCheckboxEvents = false;
                    }
                    // A cleared legend belongs to the project as much as a ticked one (both clears come here).
                    _ = SaveCheckedStatesAsync();
                }

                SelectedPointsGridPanel.ClearGrid();
                UpdateSelectionRuleText();
                ClearSelectionButton.IsEnabled = false;
            }

            // Keep excluded runs grid in sync after any selection change
            UpdateExcludedRunsGrid();

            // Notify MainWindow for BioTessera update
            SelectionChangedForBioTessera?.Invoke(this, EventArgs.Empty);
        }

        private async void BatchCorrectionCheckBox_Changed(object sender, RoutedEventArgs e)
        {
            if (_settingBatchCorrection)
                return;
            // Persist batch correction state
            if (_dimRedSettings != null)
            {
                _dimRedSettings.ApplyBatchCorrection = BatchCorrectionCheckBox.IsChecked == true;
                await _dimRedSettings.SaveAsync(_databaseService);
            }

            LogLogCheckBox_Changed(sender, e);
        }

        /// <summary>
        /// The line above the grid that says which cells are selected: everything the selection rule applies
        /// (ScatterPlotControl.UpdateSelectionWithFilters) that leaves something out, the lasso, the ticked values of a
        /// category with an unticked one and the contaminant cutoff, and the number of cells the analyses take.
        /// </summary>
        private void UpdateSelectionRuleText()
        {
            if (_currentSelectedPoints == null || _currentSelectedPoints.Count == 0)
            {
                SelectedPointsGridPanel.UpdateSelectionRuleText("📋 No selection - draw a lasso, or tick cell types, conditions or plates in the legend");
                return;
            }

            var rule = new List<string>();
            if (_isLassoActive)
                rule.Add("Lasso");
            rule.Add(TickedRulePart(_checkedCellTypes, "cell types"));
            rule.Add(TickedRulePart(_checkedBioConditions, "conditions"));
            rule.Add(TickedRulePart(_checkedPlates, "plates"));
            if (_contaminantRatioExcludedRuns.Count > 0)
                rule.Add($"contaminant ratio ≤ {_lastAppliedContaminantCutoff * 100:0.####}%");
            rule.RemoveAll(part => part == null);

            int selected = GetIncludedSelectedPoints().Count;
            SelectedPointsGridPanel.UpdateSelectionRuleText(
                $"📋 {(rule.Count == 0 ? "All runs" : string.Join(" ∩ ", rule))} → {selected} {(selected == 1 ? "run" : "runs")}");
        }

        /// <summary>The ticked values of a legend category, or null when every value it shows is ticked and it leaves nothing out.</summary>
        private string TickedRulePart(HashSet<string> ticked, string categoryName)
        {
            var values = LegendValues(ticked);
            var shown = values.Where(ticked.Contains).OrderBy(v => v).ToList();
            if (shown.Count == values.Count)
                return null;
            return shown.Count switch
            {
                0 => $"(none of the {values.Count} {categoryName})",
                <= 3 => "(" + string.Join(" ∪ ", shown) + ")",
                _ => $"({shown.Count} of {values.Count} {categoryName})",
            };
        }

        /// <summary>
        /// The runs selected now (by the legend or the lasso), excluded runs left out; what the export, BioTessera and
        /// the coverage view are handed. An empty set means nothing is selected (every legend class unticked, a cleared
        /// selection, no run left to draw), so nothing is handed on. Null only before the plot has told a selection for
        /// the data shown: the export then derives its runs from the legend, BioTessera takes all runs.
        /// </summary>
        public HashSet<string> GetSelectedRunNames()
        {
            if (_currentSelectedPoints == null)
                return null;
            return new HashSet<string>(_currentSelectedPoints.Select(p => p.RunName).Where(name => !_excludedRunNames.Contains(name)));
        }

        public bool HasBioTesseraLasso => ScatterPlot.HasPolygonSelection();
        public IReadOnlySet<string> BioTesseraExcludedRuns => _excludedRunNames;

        private void ScatterPlot_PointClicked(object? sender, PointInteractionEventArgs e)
        {
            if (e.DataPoint?.RunName is { Length: > 0 } run && !_excludedRunNames.Contains(run))
                BioTesseraCellClicked?.Invoke(this, run);
        }

        private void SelectedPointsGridPanel_GridSelectionChanged(object? sender, SelectedPointData selectedData)
        {
            if (selectedData == null)
                return;

            // Highlight the selected point on the scatter plot
            ScatterPlot.HighlightPoints(new List<string> { selectedData.RunName });
        }

        private void UseHvpCheckBox_Changed(object sender, RoutedEventArgs e)
        {
            bool isChecked = UseHvpCheckBox.IsChecked == true;

            // Enable/disable the count controls in the popup
            HvpCountTextBox.IsEnabled = isChecked;
            HvpCountUp.IsEnabled = isChecked;
            HvpCountDown.IsEnabled = isChecked;
        }

        /// <summary>A whole-number box takes digits only.</summary>
        private void WholeNumberTextBox_PreviewTextInput(object sender, System.Windows.Input.TextCompositionEventArgs e)
        {
            e.Handled = !e.Text.All(char.IsDigit);
        }

        private void HvpCountTextBox_LostFocus(object sender, RoutedEventArgs e)
        {
            TidyHvpCountBox();
        }

        private void HvpCountTextBox_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
        {
            if (e.Key == System.Windows.Input.Key.Enter)
            {
                TidyHvpCountBox();
                e.Handled = true;
            }
        }

        /// <summary>The count in its box, which Apply will take: within its limits, or the one in force when the text is no number.</summary>
        private int HvpCountInBox() =>
            Math.Clamp(int.TryParse(HvpCountTextBox.Text, out int typed) ? typed : (_dimRedSettings ?? DimensionReductionSettings.CreateDefaults()).HvpCount, MinHvpCount, MaxHvpCount);

        private void TidyHvpCountBox() => HvpCountTextBox.Text = HvpCountInBox().ToString();

        private void HvpCountUp_Click(object sender, RoutedEventArgs e)
        {
            AdjustHvpCount(50);
        }

        private void HvpCountDown_Click(object sender, RoutedEventArgs e)
        {
            AdjustHvpCount(-50);
        }

        private void AdjustHvpCount(int delta)
        {
            HvpCountTextBox.Text = Math.Clamp(HvpCountInBox() + delta, MinHvpCount, MaxHvpCount).ToString();
        }

        private void ExportDiagnosticsButton_Click(object sender, RoutedEventArgs e)
        {
            ExportDiagnosticsRequested?.Invoke(this, EventArgs.Empty);
        }

        /// <summary>
        /// Gets the current cell type predictions for export
        /// </summary>
        public Dictionary<string, CellTypePredictionResult> GetCellTypePredictions()
        {
            return _cellTypePredictions;
        }

        public IReadOnlyDictionary<string, string> GetBioTesseraPopulations()
        {
            if (CurrentColoringMode() == "KMeans")
                return _persistedClusterLabels ?? new Dictionary<string, string>();

            // A cell in no class has no population here: BioTessera keeps its own "Unclassified" for those.
            return _cellTypePredictions?.Where(prediction => !string.IsNullOrWhiteSpace(prediction.Value.TopCellType)
                    && !ClassificationOutcome.IsOutcome(prediction.Value.TopCellType))
                .ToDictionary(prediction => prediction.Key, prediction => prediction.Value.TopCellType)
                ?? new Dictionary<string, string>();
        }

        public void ShowBioTesseraModuleScores(string? moduleName, IReadOnlyList<ModuleScore>? scores)
        {
            _moduleName = scores is { Count: > 0 } ? moduleName : null;
            ScatterPlot.ApplyModuleScores(_moduleName == null ? null : scores);
            UpdateModuleScoreLegend((ViewModeComboBox.SelectedItem as ComboBoxItem)?.Tag?.ToString() == "UMAP");
        }

        private void UpdateModuleScoreLegend(bool isUmap)
        {
            ModuleScoreLegend.Visibility = isUmap && _moduleName != null ? Visibility.Visible : Visibility.Collapsed;
            if (_moduleName == null)
                return;

            ModuleScoreCaption.Text = $"Module share of measured signal for {_moduleName}";
            ModuleScoreLowColor.Fill = new SolidColorBrush(ScatterPlotControl.GetModuleScaleColor(0));
            ModuleScoreHighColor.Fill = new SolidColorBrush(ScatterPlotControl.GetModuleScaleColor(ScatterPlot.MaximumModuleShare > 0 ? 1 : 0));
            ModuleScoreMaximum.Text = ScatterPlot.MaximumModuleShare.ToString("P2");
        }

        private void ClearModuleScore_Click(object sender, RoutedEventArgs e) =>
            ShowBioTesseraModuleScores(null, null);

        /// <summary>
        /// Gets the current proteomics data
        /// </summary>
        public ProteomicsData GetCurrentData()
        {
            return _currentData;
        }
    }
}
