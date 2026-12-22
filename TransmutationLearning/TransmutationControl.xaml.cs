using Microsoft.Win32;
using Parquet;
using SCPBrowser.Services;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using TransmutationLearning.Services;

namespace TransmutationLearning
{
    public partial class TransmutationControl : UserControl
    {
        public TransmutationDataset Dataset { get; private set; }
        public FilteredDataset FilteredData { get; private set; }
        public DistilledDataset DistilledData { get; private set; }

        private double _otsuThreshold;
        private bool _isUpdating;
        private HashSet<string> _validCellTypes = new HashSet<string>();

        // Services
        private readonly ColorService _colorService = new ColorService();
        private readonly SettingsService _settingsService = new SettingsService();
        private readonly ChartRenderer _chartRenderer;

        // Distillation
        private KnnDistillationService _distillationService = new KnnDistillationService();
        private IterativeDistillationService _iterativeDistillationService = new IterativeDistillationService();
        private List<ExpectedCellTypeItem> _expectedDistributionItems = new List<ExpectedCellTypeItem>();

        // PPI Service (Biological Gravity)
        private PPIService _ppiService = new PPIService();
        /// <summary>The markers Smart Distillation chose with the labels in use, or null.</summary>
        private List<ProteinStatistics> AutoSelectedMarkers =>
            DistilledData?.AutoSelectedMarkers is { Count: > 0 } markers ? markers : null;

        // The expected order and weights saved beside the parquet file, read once per file and kept here. The order is also
        // remembered when other data are loaded.
        private List<string> _savedExpectedOrder = new List<string>();
        private Dictionary<string, double> _savedExpectedWeights = new Dictionary<string, double>();
        private string _parquetPath;
        private string _metadataPath;

        private int _loadRequest;
        private bool _draggingThreshold;

        public event EventHandler DataLoaded;

        public TransmutationControl()
        {
            InitializeComponent();
            _chartRenderer = new ChartRenderer(_colorService);
            SizeChanged += (s, e) => RedrawCharts();
        }

        private void MainTabControl_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            // Only respond to TabControl selection changes (not nested controls)
            if (e.Source != MainTabControl) return;

            // When navigating to Feature Selection tab (index 2), update the auto-selected markers banner
            if (MainTabControl.SelectedIndex == 2)
            {
                UpdateAutoSelectedMarkersBanner();
            }
        }

        #region File Loading

        private void BrowseParquet_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new OpenFileDialog
            {
                Filter = "Parquet files (*.parquet)|*.parquet|All files (*.*)|*.*",
                Title = "Select DIA-NN Parquet File"
            };

            if (FilePicker.Show(dialog, Window.GetWindow(this)))
            {
                ParquetPathTextBox.Text = dialog.FileName;
                TryAutoLoad();
            }
        }

        private void BrowseMetadata_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new OpenFileDialog
            {
                Filter = "Text files (*.txt;*.tsv)|*.txt;*.tsv|All files (*.*)|*.*",
                Title = "Select Classification Metadata File"
            };

            if (FilePicker.Show(dialog, Window.GetWindow(this)))
            {
                MetadataPathTextBox.Text = dialog.FileName;
                TryAutoLoad();
            }
        }

        private void TryAutoLoad()
        {
            if (!string.IsNullOrEmpty(ParquetPathTextBox.Text) && !string.IsNullOrEmpty(MetadataPathTextBox.Text))
            {
                // Both files selected - auto-load
                _ = LoadDataAsync(ParquetPathTextBox.Text, MetadataPathTextBox.Text);
            }
        }

        /// <summary>
        /// Loads the two files and shows them. Until both are read the data on screen stay as they are; then everything
        /// made from the earlier data (labels, markers, reports) goes with it.
        /// </summary>
        internal async Task LoadDataAsync(string parquetPath, string metadataPath)
        {
            int request = ++_loadRequest;
            try
            {
                LoadingOverlay.Visibility = Visibility.Visible;

                var (loaded, skippedRows) = await Task.Run(async () =>
                {
                    // Load classification metadata first: a file that cannot be used is refused before the long read
                    var classification = ClassificationMetadataParser.Parse(metadataPath);
                    var proteomicsData = await new ParquetDataService().LoadParquetFileAsync(parquetPath, ColumnMapping.CreateDiannDefault());

                    // ProteinQuantMatrix is Dictionary<protein, Dictionary<run, double>>
                    return (TransmutationDataset.Join(System.IO.Path.GetFileName(parquetPath), System.IO.Path.GetFileName(metadataPath),
                        proteomicsData.ProteinQuantMatrix, proteomicsData.RawFileNames, classification.Cells), classification.SkippedRows);
                });

                if (request == _loadRequest)
                {
                    _metadataPath = metadataPath;
                    ShowDataset(loaded, parquetPath, skippedRows);
                }
            }
            catch (Exception ex)
            {
                if (request == _loadRequest)
                {
                    // The data of the last good load are still on screen, so the boxes name its files again.
                    if (Dataset != null)
                    {
                        ParquetPathTextBox.Text = _parquetPath;
                        MetadataPathTextBox.Text = _metadataPath;
                    }
                    MessageBox.Show($"The data could not be loaded: {ex.Message}", "Load data",
                        MessageBoxButton.OK, MessageBoxImage.Error);
                }
            }
            finally
            {
                if (request == _loadRequest)
                    LoadingOverlay.Visibility = Visibility.Collapsed;
            }
        }

        /// <summary>Shows a loaded data set in place of the one before.</summary>
        internal void ShowDataset(TransmutationDataset dataset, string parquetPath = null, int skippedRows = 0)
        {
            Dataset = dataset;
            _parquetPath = parquetPath;
            var (order, weights, problem) = _settingsService.Load(parquetPath);
            if (order.Count > 0)
                _savedExpectedOrder = order;
            _savedExpectedWeights = weights;

            // Initialize all cell types as valid by default
            _validCellTypes = new HashSet<string>(Dataset.CellTypes);

            // Assign fixed colors to each cell type
            _colorService.AssignColors(Dataset.CellTypes);

            // Build the valid cell types checkbox list
            BuildValidCellTypesCheckboxList();

            // Calculate Otsu threshold on valid labels only
            RecalculateOtsuOnValidLabels();

            // Update UI
            UpdateSummaryStats();

            // The slider covers every delta, so the threshold that acts can always be the one it shows.
            _isUpdating = true;
            ThresholdSlider.Minimum = 0;
            ThresholdSlider.Maximum = Math.Max(Dataset.MaxDelta, 0);
            _isUpdating = false;

            // Show main content
            MainTabControl.Visibility = Visibility.Visible;

            // Apply initial filtering
            ApplyThresholdFilter(_otsuThreshold);

            // Draw charts after layout pass completes
            Dispatcher.BeginInvoke(new Action(() => RedrawCharts()), System.Windows.Threading.DispatcherPriority.Loaded);

            DataLoaded?.Invoke(this, EventArgs.Empty);
            StatusText.Text = $"Loaded {Dataset.TotalMatchedRuns:N0} classified cells." +
                              (Dataset.UnmatchedClassifications > 0 ? $" {Dataset.UnmatchedClassifications:N0} more in the classification file {(Dataset.UnmatchedClassifications == 1 ? "has" : "have")} no proteomic data and {(Dataset.UnmatchedClassifications == 1 ? "was" : "were")} left out." : "") +
                              (skippedRows > 0 ? $" {skippedRows:N0} {(skippedRows == 1 ? "row" : "rows")} of the classification file had too few columns and {(skippedRows == 1 ? "was" : "were")} left out." : "") +
                              (problem != null ? " " + problem : "");
        }

        private void UpdateSummaryStats()
        {
            if (Dataset == null) return;

            TotalRunsText.Text = Dataset.TotalMatchedRuns.ToString("N0");
            TotalProteinsText.Text = Dataset.TotalProteins.ToString("N0");
            CellTypesCountText.Text = Dataset.CellTypes.Count.ToString();
            DeltaRangeText.Text = $"{Dataset.MinDelta:F3} - {Dataset.MaxDelta:F3}";
        }

        #endregion

        #region Valid Cell Types Management

        private void BuildValidCellTypesCheckboxList()
        {
            ValidCellTypesPanel.Children.Clear();

            foreach (var cellType in Dataset.CellTypes.OrderBy(ct => ct))
            {
                var checkbox = new CheckBox
                {
                    Content = cellType,
                    IsChecked = true,
                    Tag = cellType,
                    Margin = new Thickness(0, 2, 0, 2)
                };
                checkbox.Checked += ValidCellTypeCheckbox_Changed;
                checkbox.Unchecked += ValidCellTypeCheckbox_Changed;
                ValidCellTypesPanel.Children.Add(checkbox);
            }
        }

        private void ValidCellTypeCheckbox_Changed(object sender, RoutedEventArgs e)
        {
            if (_isUpdating || Dataset == null) return;

            var checkbox = sender as CheckBox;
            var cellType = checkbox?.Tag as string;
            if (cellType == null) return;

            if (!MayDropResults())
            {
                _isUpdating = true;
                checkbox.IsChecked = _validCellTypes.Contains(cellType);
                _isUpdating = false;
                return;
            }

            if (checkbox.IsChecked == true)
                _validCellTypes.Add(cellType);
            else
                _validCellTypes.Remove(cellType);

            ValidCellTypesChanged();
        }

        /// <summary>The Otsu suggestion and the retained cells for the valid types now ticked, at the threshold in use.</summary>
        private void ValidCellTypesChanged()
        {
            RecalculateOtsuOnValidLabels();
            ApplyThresholdFilter(ThresholdSlider.Value);
            RedrawCharts();
        }

        private void SelectAllValid_Click(object sender, RoutedEventArgs e)
        {
            if (!MayDropResults()) return;

            _isUpdating = true;
            foreach (CheckBox cb in ValidCellTypesPanel.Children)
            {
                cb.IsChecked = true;
                _validCellTypes.Add(cb.Tag as string);
            }
            _isUpdating = false;

            ValidCellTypesChanged();
        }

        private void SelectNoneValid_Click(object sender, RoutedEventArgs e)
        {
            if (!MayDropResults()) return;

            _isUpdating = true;
            foreach (CheckBox cb in ValidCellTypesPanel.Children)
            {
                cb.IsChecked = false;
            }
            _validCellTypes.Clear();
            _isUpdating = false;

            ValidCellTypesChanged();
        }

        private void RecalculateOtsuOnValidLabels()
        {
            // Compute Otsu ONLY on valid-labeled cells
            var validDeltas = Dataset.Classifications
                .Where(c => _validCellTypes.Contains(c.Labels))
                .Select(c => c.DeltaNext)
                .ToList();

            _otsuThreshold = validDeltas.Count >= 2
                ? StatisticsHelper.ComputeOtsuThreshold(validDeltas)
                : 0;
            OtsuSuggestionText.Text = $"(Otsu suggests: {_otsuThreshold:F4})";
        }

        private void ShowMethodologyInfo_Click(object sender, RoutedEventArgs e)
        {
            MethodologyPopup.IsOpen = !MethodologyPopup.IsOpen;
        }

        #endregion

        #region Threshold Filtering

        private void ThresholdSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_isUpdating || Dataset == null) return;

            // While the thumb is dragged only the number and the line follow it; the cells change on release.
            ThresholdValueText.Text = e.NewValue.ToString("F4");
            DrawHistogram();
            if (!_draggingThreshold)
                ApplySliderThreshold();
        }

        private void ThresholdSlider_DragStarted(object sender, System.Windows.Controls.Primitives.DragStartedEventArgs e) =>
            _draggingThreshold = true;

        private void ThresholdSlider_DragCompleted(object sender, System.Windows.Controls.Primitives.DragCompletedEventArgs e)
        {
            _draggingThreshold = false;
            ApplySliderThreshold();
        }

        private void ApplySliderThreshold()
        {
            if (Dataset == null || FilteredData == null || ThresholdSlider.Value == FilteredData.DeltaThreshold) return;
            RequestThreshold(ThresholdSlider.Value);
        }

        private void ApplyOtsu_Click(object sender, RoutedEventArgs e)
        {
            if (Dataset == null || FilteredData == null || FilteredData.DeltaThreshold == _otsuThreshold) return;
            RequestThreshold(_otsuThreshold);
        }

        /// <summary>Applies a threshold, or goes back to the one in use when the user keeps the results made with it.</summary>
        private void RequestThreshold(double threshold)
        {
            if (MayDropResults())
                ApplyThresholdFilter(threshold);
            else
                ShowThreshold(FilteredData.DeltaThreshold);
            RedrawCharts();
        }

        /// <summary>Puts a threshold on the slider and beside it, without applying it again.</summary>
        private void ShowThreshold(double threshold)
        {
            _isUpdating = true;
            ThresholdSlider.Value = threshold;
            _isUpdating = false;
            ThresholdValueText.Text = threshold.ToString("F4");
        }

        /// <summary>
        /// True when the retained cells may change: nothing made from them would be lost, or the user agrees to lose it.
        /// </summary>
        private bool MayDropResults()
        {
            var made = new List<string>();
            if (DistilledData?.DistillationApplied == true)
                made.Add($"the distillation ({DistilledData.ReclassifiedCount:N0} of {DistilledData.TotalCells:N0} cells relabelled)");
            if (_featureResult?.TotalMarkersSelected > 0)
                made.Add($"the {_featureResult.TotalMarkersSelected:N0} selected markers");
            if (made.Count == 0)
                return true;

            return MessageBox.Show(
                $"This changes the cells that {string.Join(" and ", made)} were made from, so they will be cleared.\n\nContinue?",
                "Change the retained cells", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes;
        }

        /// <summary>
        /// Makes the retained cells for a threshold. The labels and markers made from the cells before go with them.
        /// </summary>
        private void ApplyThresholdFilter(double threshold)
        {
            if (Dataset == null) return;

            FilteredData = Dataset.Filter(threshold, _validCellTypes);
            ShowThreshold(threshold);

            // Update main UI
            RetainedCountText.Text = FilteredData.TotalRetained.ToString("N0");
            FilteredCountText.Text = FilteredData.TotalFiltered.ToString("N0");
            RetentionPercentText.Text = $"{FilteredData.RetentionPercent:F1}%";

            // Update invalid label diagnostics
            InvalidCountText.Text = FilteredData.TotalInvalid.ToString("N0");
            InvalidPercentText.Text = $"{FilteredData.InvalidPercent:F1}%";

            // Build invalid label breakdown
            UpdateInvalidLabelDiagnostics();

            CellTypeStatsGrid.ItemsSource = FilteredData.CellTypeStats;

            // Initialize distillation tab with current valid cell types
            InitializeExpectedDistribution();
        }

        private void UpdateInvalidLabelDiagnostics()
        {
            InvalidLabelBreakdownPanel.Children.Clear();

            if (FilteredData == null || FilteredData.TotalInvalid == 0)
            {
                InvalidLabelBreakdownPanel.Children.Add(new TextBlock
                {
                    Text = "No invalid assignments",
                    FontStyle = FontStyles.Italic,
                    Foreground = Brushes.Gray
                });
                return;
            }

            var distribution = FilteredData.InvalidLabelDistribution;
            var medianDeltas = FilteredData.InvalidLabelMedianDelta;

            foreach (var kvp in distribution.OrderByDescending(x => x.Value))
            {
                var medianDelta = medianDeltas.TryGetValue(kvp.Key, out var md) ? md : 0;

                var panel = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 1, 0, 1) };
                panel.Children.Add(new TextBlock
                {
                    Text = $"• {kvp.Key}: ",
                    FontWeight = FontWeights.SemiBold
                });
                panel.Children.Add(new TextBlock
                {
                    Text = $"{kvp.Value} cells (median Δ = {medianDelta:F4})"
                });

                InvalidLabelBreakdownPanel.Children.Add(panel);
            }
        }

        #endregion

        #region Chart Drawing

        private void RedrawCharts()
        {
            if (Dataset == null) return;

            DrawHistogram();
            _chartRenderer.DrawPieChart(PieChartCanvas, FilteredData?.CellTypeStats);
        }

        private void DrawHistogram()
        {
            if (Dataset == null) return;

            var deltaValues = Dataset.Classifications
                .Where(c => _validCellTypes.Contains(c.Labels))
                .Select(c => c.DeltaNext)
                .ToList();

            _chartRenderer.DrawHistogram(HistogramCanvas, deltaValues, ThresholdSlider.Value, _validCellTypes);
        }

        #endregion

        #region Feature Selection (Phase 2)

        private FeatureSelectionService _featureService = new FeatureSelectionService();
        private FeatureSelectionResult _featureResult;

        private async void RunFeatureSelection_Click(object sender, RoutedEventArgs e) => await RunFeatureSelectionAsync();

        internal async Task RunFeatureSelectionAsync()
        {
            if (FilteredData == null || FilteredData.TotalRetained == 0)
            {
                MessageBox.Show("No retained cells available. Please complete confidence filtering first.",
                    "Info", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            try
            {
                RunFeatureSelectionButton.IsEnabled = false;
                LoadingOverlay.Visibility = Visibility.Visible;
                LoadingText.Text = "Computing protein statistics...";

                var criteria = ReadCriteria();
                bool onlyDistillationMarkers = FilterFromDistillationCheckbox.IsChecked == true && AutoSelectedMarkers != null;

                // Run feature selection on background thread, on the data shown when it starts
                var (cells, dataset, labels) = (FilteredData, Dataset, DistilledData);
                var result = await Task.Run(() => _featureService.ComputeProteinStatistics(cells, dataset, criteria, labels, onlyDistillationMarkers));
                if (!IsCurrent(cells, labels))
                    return;
                ClearFeatureResult();
                _featureResult = result;

                // Update UI
                ProteinStatsGrid.ItemsSource = _featureResult.AllProteinStats;
                UpdateFeatureSelectionSummary();

                // Show auto-selected markers banner if available
                UpdateAutoSelectedMarkersBanner();

                // Enable export buttons if we have selections
                ExportPrefButton.IsEnabled = _featureResult.TotalMarkersSelected > 0;
                ViewPanelReportButton.IsEnabled = _featureResult.TotalMarkersSelected > 0;

                string sourceText = onlyDistillationMarkers
                    ? $"Showing {_featureResult.AllProteinStats.Count:N0} proteins (from distillation), "
                    : $"Showing {_featureResult.AllProteinStats.Count:N0} proteins, ";
                ProteinStatsCountText.Text = sourceText + $"{PassingProteins:N0} pass filter";
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Error during feature selection: {ex.Message}", "Error",
                    MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally
            {
                RunFeatureSelectionButton.IsEnabled = true;
                LoadingOverlay.Visibility = Visibility.Collapsed;
                LoadingText.Text = "Loading...";
            }
        }

        /// <summary>The criteria chosen on the screen. Each choice carries its number in its Tag, written with a decimal point.</summary>
        internal FeatureSelectionCriteria ReadCriteria() => new FeatureSelectionCriteria
        {
            MaxQValue = ChosenNumber(MaxQValueCombo),
            MinDetectionRate = ChosenNumber(MinDetectionCombo),
            MinSpecificityDelta = ChosenNumber(MinSpecificityCombo),
            RequireEnoughCells = RequireEnoughCellsCheckbox.IsChecked == true
        };

        private static double ChosenNumber(ComboBox combo) =>
            MachineText.TryParseQuantity((combo.SelectedItem as ComboBoxItem)?.Tag, out double value)
                ? value
                : throw new InvalidOperationException($"{combo.Name} has no number for its choice.");

        /// <summary>True while the cells and labels a background step started from are still the ones on screen.</summary>
        private bool IsCurrent(FilteredDataset cells, DistilledDataset labels) =>
            ReferenceEquals(cells, FilteredData) && ReferenceEquals(labels, DistilledData);

        /// <summary>
        /// Clears the protein statistics, the selected markers and the panel report. Called whenever the cells or the labels
        /// they were made from change, so that no export can carry the markers of other data.
        /// </summary>
        private void ClearFeatureResult()
        {
            _featureResult = null;
            ProteinStatsGrid.ItemsSource = null;
            ProteinStatsCountText.Text = "";
            UpdateFeatureSelectionSummary();

            PanelReportSubtitle.Text = "No markers selected yet";
            foreach (var text in new[] { PanelTotalMarkersText, PanelCellTypesText, PanelMedianDeltaText, PanelTrainingCellsText })
                text.Text = "-";
            TopMarkersPanel.Children.Clear();
            DotPlotCanvas.Children.Clear();
            MarkersPerTypeCanvas.Children.Clear();
        }

        /// <summary>Hides the results of the two checks: they were measured on another selection of markers.</summary>
        private void ClearValidationResults()
        {
            ValidationResultsPanel.Visibility = Visibility.Collapsed;
            ValidationWarningText.Visibility = Visibility.Collapsed;
            CVResultsPanel.Visibility = Visibility.Collapsed;
            CVWarningText.Visibility = Visibility.Collapsed;
        }

        private void UpdateAutoSelectedMarkersBanner()
        {
            // Show banner if we have auto-selected markers (regardless of whether feature selection has run)
            if (AutoSelectedMarkers != null && AutoSelectedMarkers.Count > 0)
            {
                AutoSelectedMarkersBanner.Visibility = Visibility.Visible;
                AutoSelectedMarkersText.Text = $"Auto-selected {AutoSelectedMarkers.Count} markers from Smart Distillation.";

                // Enable the "Distillation markers only" checkbox
                FilterFromDistillationCheckbox.IsEnabled = true;
            }
            else
            {
                AutoSelectedMarkersBanner.Visibility = Visibility.Collapsed;

                // Disable and uncheck the checkbox when no auto-selected markers
                FilterFromDistillationCheckbox.IsEnabled = false;
                FilterFromDistillationCheckbox.IsChecked = false;
            }
        }

        private void FilterFromDistillationCheckbox_Changed(object sender, RoutedEventArgs e)
        {
            // If feature selection has already run, we could re-run it automatically here
            // For now, just let the user click "Run Feature Selection" again
        }

        private void ApplyAutoMarkers_Click(object sender, RoutedEventArgs e)
        {
            if (AutoSelectedMarkers == null || AutoSelectedMarkers.Count == 0)
            {
                MessageBox.Show("No auto-selected markers available.", "Info", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            // If feature selection hasn't been run yet, we need to run it first
            if (_featureResult == null)
            {
                MessageBox.Show("Please click 'Run Feature Selection' first to compute protein statistics, then click 'Apply Auto-Selected' to select the markers.",
                    "Run Feature Selection First", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            // Create a set of auto-selected protein names for fast lookup
            var autoSelectedNames = new HashSet<string>(AutoSelectedMarkers.Select(m => m.ProteinName));

            // Select matching proteins in the feature result
            int matchedCount = 0;
            foreach (var protein in _featureResult.AllProteinStats)
            {
                if (autoSelectedNames.Contains(protein.ProteinName))
                {
                    protein.IsSelected = true;
                    matchedCount++;
                }
                else
                {
                    protein.IsSelected = false;
                }
            }

            _featureResult.SelectionFromDistillation = true;

            // Refresh grid and summary
            ProteinStatsGrid.Items.Refresh();
            UpdateFeatureSelectionSummary();

            // Hide the banner after applying
            AutoSelectedMarkersBanner.Visibility = Visibility.Collapsed;

            MessageBox.Show($"Applied {matchedCount} of {AutoSelectedMarkers.Count} auto-selected markers.\n\nYou can review and adjust the selection in the grid below.",
                "Markers Applied", MessageBoxButton.OK, MessageBoxImage.Information);
        }

        internal int PassingProteins => _featureResult?.AllProteinStats.Count(p => p.PassesFilter) ?? 0;

        private void SelectPassing_Click(object sender, RoutedEventArgs e)
        {
            if (_featureResult == null) return;

            _featureService.SelectPassing(_featureResult, Dataset.ProteinMatrix);
            int passing = PassingProteins;
            ProteinStatsCountText.Text = $"Showing {_featureResult.AllProteinStats.Count:N0} proteins, {passing:N0} pass filter, " +
                $"{passing - _featureResult.TotalMarkersSelected:N0} of them left out as redundant with a better one";
            ProteinStatsGrid.Items.Refresh();
            UpdateFeatureSelectionSummary();
        }

        private void ClearSelection_Click(object sender, RoutedEventArgs e)
        {
            if (_featureResult == null) return;

            _featureService.ClearSelection(_featureResult);
            ProteinStatsGrid.Items.Refresh();
            UpdateFeatureSelectionSummary();
        }

        private void UpdateFeatureSelectionSummary()
        {
            ClearValidationResults();
            if (_featureResult == null)
            {
                SelectedMarkersCountText.Text = "0";
                MedianDeltaText.Text = "-";
                CellTypesCoveredText.Text = "-";
                ExportPrefButton.IsEnabled = false;
                ViewPanelReportButton.IsEnabled = false;
                return;
            }

            // Recalculate from current selections
            _featureService.UpdateSelectedMarkers(_featureResult);

            SelectedMarkersCountText.Text = _featureResult.TotalMarkersSelected.ToString();
            MedianDeltaText.Text = _featureResult.TotalMarkersSelected > 0
                ? _featureResult.MedianSpecificityDelta.ToString("F2")
                : "-";
            CellTypesCoveredText.Text = _featureResult.MarkersByCellType.Count.ToString();

            ExportPrefButton.IsEnabled = _featureResult.TotalMarkersSelected > 0;
            ViewPanelReportButton.IsEnabled = _featureResult.TotalMarkersSelected > 0;
        }

        private void ExportPref_Click(object sender, RoutedEventArgs e)
        {
            if (_featureResult == null || _featureResult.TotalMarkersSelected == 0)
            {
                MessageBox.Show("No markers selected. Please select markers first.",
                    "Info", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            var result = _featureResult;
            var dialog = new SaveFileDialog
            {
                Filter = "Proteomics Reference (*.pref)|*.pref|All files (*.*)|*.*",
                Title = "Export Proteomics Reference",
                FileName = FormattableString.Invariant($"proteomics_reference_{DateTime.Now:yyyyMMdd}.pref")
            };

            if (FilePicker.Show(dialog, Window.GetWindow(this)))
            {
                try
                {
                    var exporter = new ProteomicsReferenceExporter();
                    exporter.Export(exporter.BuildReference(result), dialog.FileName);

                    MessageBox.Show($"Exported {result.TotalMarkersSelected} markers to:\n{dialog.FileName}",
                        "Export Complete", MessageBoxButton.OK, MessageBoxImage.Information);
                }
                catch (Exception ex)
                {
                    MessageBox.Show($"Error exporting: {ex.Message}", "Error",
                        MessageBoxButton.OK, MessageBoxImage.Error);
                }
            }
        }

        private void ViewPanelReport_Click(object sender, RoutedEventArgs e)
        {
            if (_featureResult == null || _featureResult.TotalMarkersSelected == 0)
            {
                MessageBox.Show("No markers selected. Please select markers first.",
                    "Info", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            // Update Panel Report tab content
            UpdatePanelReport();

            // Switch to Panel Report tab (now index 3)
            MainTabControl.SelectedIndex = 3;
        }

        #endregion

        #region Panel Report (Phase 3)

        private void UpdatePanelReport()
        {
            if (_featureResult == null) return;

            // Update summary stats
            PanelTotalMarkersText.Text = _featureResult.TotalMarkersSelected.ToString();
            PanelCellTypesText.Text = _featureResult.MarkersByCellType.Count.ToString();
            PanelMedianDeltaText.Text = _featureResult.MedianSpecificityDelta.ToString("F2");
            var source = _featureResult.Source;
            PanelTrainingCellsText.Text = source.CellCount.ToString("N0");

            // Build subtitle with optional distillation info
            var subtitle = $"Generated from TransmutationLearning • {_featureResult.TotalMarkersSelected} markers • {_featureResult.MarkersByCellType.Count} cell types";
            if (source.DistillationApplied)
            {
                subtitle += $" • Distilled (sensitivity={source.DistillationSensitivity:F2}, {source.CellsReclassified} reclassified)";
            }
            PanelReportSubtitle.Text = subtitle;

            // Build top markers list
            BuildTopMarkersList();

            // Draw visualizations
            DrawDotPlot();
            DrawMarkersPerTypeChart();
        }

        private void BuildTopMarkersList()
        {
            TopMarkersPanel.Children.Clear();

            if (_featureResult == null) return;

            foreach (var kvp in _featureResult.MarkersByCellType.OrderBy(x => x.Key))
            {
                var cellType = kvp.Key;
                var markers = kvp.Value.Take(5).ToList(); // Top 5 per cell type

                // Cell type header
                var header = new TextBlock
                {
                    Text = $"{cellType} ({kvp.Value.Count})",
                    FontWeight = FontWeights.SemiBold,
                    FontSize = 12,
                    Margin = new Thickness(0, 8, 0, 4)
                };
                TopMarkersPanel.Children.Add(header);

                // Top markers
                for (int i = 0; i < markers.Count; i++)
                {
                    var marker = markers[i];
                    var stars = GetStarRating(marker.SpecificityDelta);

                    var markerPanel = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(8, 1, 0, 1) };
                    markerPanel.Children.Add(new TextBlock
                    {
                        Text = $"{i + 1}. {marker.ProteinName}",
                        FontSize = 11,
                        Width = 140
                    });
                    markerPanel.Children.Add(new TextBlock
                    {
                        Text = $"Δ={marker.SpecificityDelta:F2} {stars}",
                        FontSize = 10,
                        Foreground = Brushes.Gray
                    });
                    TopMarkersPanel.Children.Add(markerPanel);
                }
            }
        }

        private string GetStarRating(double delta)
        {
            if (delta >= 2.0) return "★★★";
            if (delta >= 1.0) return "★★☆";
            if (delta >= 0.5) return "★☆☆";
            return "☆☆☆";
        }

        private void DrawDotPlot()
        {
            if (_featureResult == null) return;

            var cellTypes = _featureResult.MarkersByCellType.Keys.OrderBy(c => c).ToList();
            _chartRenderer.DrawDotPlot(DotPlotCanvas, _featureResult.SelectedMarkers, cellTypes);
        }

        private void DrawMarkersPerTypeChart()
        {
            if (_featureResult == null) return;

            _chartRenderer.DrawMarkersPerTypeChart(MarkersPerTypeCanvas, _featureResult.MarkersByCellType);
        }

        private void DotPlotCanvas_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (_featureResult != null && e.NewSize.Width > 0 && e.NewSize.Height > 0)
            {
                DrawDotPlot();
            }
        }

        private void MarkersPerTypeCanvas_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (_featureResult != null && e.NewSize.Width > 0 && e.NewSize.Height > 0)
            {
                DrawMarkersPerTypeChart();
            }
        }

        private void ExportPanelPng_Click(object sender, RoutedEventArgs e)
        {
            // TODO: Implement PNG export if needed
            MessageBox.Show("PNG export not yet implemented.", "Info", MessageBoxButton.OK, MessageBoxImage.Information);
        }

        private void ExportPanelPdf_Click(object sender, RoutedEventArgs e)
        {
            // Not implementing PDF export per user request
            MessageBox.Show("PDF export is not available.", "Info", MessageBoxButton.OK, MessageBoxImage.Information);
        }

        private ValidationService _validationService = new ValidationService();

        private async void RunValidation_Click(object sender, RoutedEventArgs e)
        {
            if (_featureResult == null || _featureResult.SelectedMarkers.Count == 0)
            {
                MessageBox.Show("No markers selected. Please select markers first.",
                    "Info", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            if (Dataset?.ProteinMatrix == null || FilteredData?.RetainedCells == null)
            {
                MessageBox.Show("No data available for validation.",
                    "Info", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            try
            {
                RunValidationButton.IsEnabled = false;
                LoadingOverlay.Visibility = Visibility.Visible;
                LoadingText.Text = "Running self-consistency validation...";

                // Build effective labels (distilled if available, otherwise original)
                Dictionary<string, string> effectiveLabels;
                if (DistilledData != null && DistilledData.DistillationApplied)
                {
                    effectiveLabels = DistilledData.DistilledLabels;
                }
                else
                {
                    effectiveLabels = FilteredData.RetainedCells.ToDictionary(c => c.Run, c => c.Labels);
                }

                ValidationResult validationResult = null;
                await System.Threading.Tasks.Task.Run(() =>
                {
                    validationResult = _validationService.RunSelfConsistencyCheck(
                        FilteredData.RetainedCells,
                        Dataset.ProteinMatrix,
                        _featureResult.SelectedMarkers,
                        effectiveLabels);
                });

                // Display results
                DisplayValidationResults(validationResult);
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Error during validation: {ex.Message}", "Error",
                    MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally
            {
                RunValidationButton.IsEnabled = true;
                LoadingOverlay.Visibility = Visibility.Collapsed;
                LoadingText.Text = "Loading...";
            }
        }

        private void DisplayValidationResults(ValidationResult result)
        {
            ValidationResultsPanel.Visibility = Visibility.Visible;

            if (!result.IsValid)
            {
                ValidationAgreementText.Text = "-";
                ValidationStatusText.Text = "Error";
                ValidationStatusText.Foreground = Brushes.Red;
                ValidationWarningText.Text = result.ErrorMessage;
                ValidationWarningText.Visibility = Visibility.Visible;
                ValidationPanel.Background = new SolidColorBrush(Color.FromRgb(254, 242, 242)); // Red tint
                return;
            }

            // Show agreement rate
            ValidationAgreementText.Text = $"{result.AgreementRate:P1} ({result.AgreementCount}/{result.TotalCells})";

            if (result.PassesValidation)
            {
                ValidationStatusText.Text = "✓ PASSED";
                ValidationStatusText.Foreground = new SolidColorBrush(Color.FromRgb(22, 163, 74)); // Green
                ValidationWarningText.Visibility = Visibility.Collapsed;
                ValidationPanel.Background = new SolidColorBrush(Color.FromRgb(240, 253, 244)); // Green tint
            }
            else
            {
                ValidationStatusText.Text = "⚠ WARNING";
                ValidationStatusText.Foreground = new SolidColorBrush(Color.FromRgb(220, 38, 38)); // Red
                ValidationWarningText.Text = result.WarningMessage;
                ValidationWarningText.Visibility = Visibility.Visible;
                ValidationPanel.Background = new SolidColorBrush(Color.FromRgb(254, 252, 232)); // Yellow tint
            }

            // Show per-type accuracy
            PerTypeAccuracyPanel.Children.Clear();
            var perTypeAccuracy = result.GetPerTypeAccuracy();
            foreach (var kvp in perTypeAccuracy.OrderByDescending(x => x.Value))
            {
                var panel = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 2, 0, 0) };

                // Cell type name
                panel.Children.Add(new TextBlock
                {
                    Text = kvp.Key,
                    Width = 120,
                    FontSize = 10
                });

                // Accuracy bar
                var barBorder = new Border
                {
                    Width = 80,
                    Height = 10,
                    Background = Brushes.LightGray,
                    CornerRadius = new CornerRadius(2),
                    Margin = new Thickness(5, 0, 5, 0)
                };
                var barFill = new Border
                {
                    Width = 80 * kvp.Value,
                    Height = 10,
                    Background = kvp.Value >= 0.8
                        ? new SolidColorBrush(Color.FromRgb(34, 197, 94))  // Green
                        : kvp.Value >= 0.6
                            ? new SolidColorBrush(Color.FromRgb(250, 204, 21)) // Yellow
                            : new SolidColorBrush(Color.FromRgb(239, 68, 68)), // Red
                    CornerRadius = new CornerRadius(2),
                    HorizontalAlignment = HorizontalAlignment.Left
                };
                barBorder.Child = barFill;
                panel.Children.Add(barBorder);

                // Percentage
                panel.Children.Add(new TextBlock
                {
                    Text = $"{kvp.Value:P0}",
                    FontSize = 10,
                    FontWeight = FontWeights.SemiBold
                });

                PerTypeAccuracyPanel.Children.Add(panel);
            }
        }

        private async void RunCrossValidation_Click(object sender, RoutedEventArgs e) => await RunCrossValidationAsync();

        internal async Task RunCrossValidationAsync()
        {
            if (_featureResult == null || _featureResult.SelectedMarkers.Count == 0)
            {
                MessageBox.Show("No markers selected. Please select markers first.",
                    "Info", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            if (Dataset?.ProteinMatrix == null || FilteredData?.RetainedCells == null)
            {
                MessageBox.Show("No data available for validation.",
                    "Info", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            try
            {
                RunCrossValidationButton.IsEnabled = false;
                LoadingOverlay.Visibility = Visibility.Visible;
                LoadingText.Text = "Running 5-fold cross-validation...";

                var (cells, dataset, panel) = (FilteredData, Dataset, _featureResult);
                var cvResult = await Task.Run(() => _validationService.RunCrossValidation(
                    cells.RetainedCells,
                    dataset.ProteinMatrix,
                    panel.Retrain,
                    k: 5,
                    foldStarted: fold => Dispatcher.BeginInvoke(() => LoadingText.Text = $"Cross-validation: fold {fold} of 5...")));
                if (!ReferenceEquals(panel, _featureResult))
                    return;

                // Display results
                DisplayCrossValidationResults(cvResult);
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Error during cross-validation: {ex.Message}", "Error",
                    MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally
            {
                RunCrossValidationButton.IsEnabled = true;
                LoadingOverlay.Visibility = Visibility.Collapsed;
                LoadingText.Text = "Loading...";
            }
        }

        private void DisplayCrossValidationResults(CrossValidationResult result)
        {
            CVResultsPanel.Visibility = Visibility.Visible;

            if (!result.IsValid)
            {
                foreach (var text in new[] { CVAccuracyText, CVFoldRangeText, CVLargestTypeText, CVNotScoredText })
                    text.Text = "-";
                CVStatusText.Text = "No result";
                CVStatusText.Foreground = Brushes.Red;
                PerFoldAccuracyPanel.Children.Clear();
                CVWarningText.Text = result.ErrorMessage;
                CVWarningText.Visibility = Visibility.Visible;
                return;
            }

            // Show accuracy
            CVAccuracyText.Text = $"{result.Accuracy:P1} ({result.CorrectCells:N0}/{result.TotalCells:N0})";
            CVFoldRangeText.Text = $"{result.FoldAccuracies.Min():P0} to {result.FoldAccuracies.Max():P0}";
            CVLargestTypeText.Text = $"{result.LargestTypeShare:P1}";
            CVNotScoredText.Text = $"{result.CellsNotScored:N0}";

            if (result.PassesValidation)
            {
                CVStatusText.Text = "✓ PASSED";
                CVStatusText.Foreground = new SolidColorBrush(Color.FromRgb(22, 163, 74)); // Green
                CVWarningText.Visibility = Visibility.Collapsed;
            }
            else
            {
                CVStatusText.Text = "⚠ WARNING";
                CVStatusText.Foreground = new SolidColorBrush(Color.FromRgb(220, 38, 38)); // Red
                CVWarningText.Text = result.WarningMessage;
                CVWarningText.Visibility = Visibility.Visible;
            }

            // Show per-fold accuracy
            PerFoldAccuracyPanel.Children.Clear();
            for (int i = 0; i < result.FoldAccuracies.Count; i++)
            {
                var accuracy = result.FoldAccuracies[i];
                var panel = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 2, 0, 0) };

                // Fold label
                panel.Children.Add(new TextBlock
                {
                    Text = $"Fold {i + 1}:",
                    Width = 50,
                    FontSize = 10
                });

                // Accuracy bar
                var barBorder = new Border
                {
                    Width = 80,
                    Height = 10,
                    Background = Brushes.LightGray,
                    CornerRadius = new CornerRadius(2),
                    Margin = new Thickness(5, 0, 5, 0)
                };
                var barFill = new Border
                {
                    Width = 80 * accuracy,
                    Height = 10,
                    Background = accuracy >= 0.8
                        ? new SolidColorBrush(Color.FromRgb(34, 197, 94))  // Green
                        : accuracy >= 0.6
                            ? new SolidColorBrush(Color.FromRgb(250, 204, 21)) // Yellow
                            : new SolidColorBrush(Color.FromRgb(239, 68, 68)), // Red
                    CornerRadius = new CornerRadius(2),
                    HorizontalAlignment = HorizontalAlignment.Left
                };
                barBorder.Child = barFill;
                panel.Children.Add(barBorder);

                // Percentage
                panel.Children.Add(new TextBlock
                {
                    Text = $"{accuracy:P0}",
                    FontSize = 10,
                    FontWeight = FontWeights.SemiBold
                });

                PerFoldAccuracyPanel.Children.Add(panel);
            }
        }

        #endregion

        #region Distillation (Phase 2)

        /// <summary>
        /// Helper class for the expected distribution listbox
        /// </summary>
        public class ExpectedCellTypeItem
        {
            public int Rank { get; set; }
            public string CellType { get; set; }
            public double Weight { get; set; } = 0.0;
        }

        /// <summary>
        /// Initialize the expected distribution list after filtering is complete
        /// </summary>
        private void InitializeExpectedDistribution()
        {
            if (FilteredData == null) return;

            // Get cell types present in retained data
            var presentCellTypes = FilteredData.RetainedCells
                .Select(c => c.Labels)
                .Distinct()
                .ToList();

            var savedOrder = _savedExpectedOrder;

            // Try to restore saved order if we have one and it contains relevant types
            if (savedOrder.Count > 0)
            {
                // Use saved order, putting saved types first (in saved order), then any new types alphabetically
                var orderedTypes = new List<string>();

                // Add types from saved order that are present
                foreach (var savedType in savedOrder)
                {
                    if (presentCellTypes.Contains(savedType))
                        orderedTypes.Add(savedType);
                }

                // Add any new types not in saved order
                foreach (var newType in presentCellTypes.OrderBy(t => t))
                {
                    if (!orderedTypes.Contains(newType))
                        orderedTypes.Add(newType);
                }

                _expectedDistributionItems = orderedTypes
                    .Select((ct, idx) => new ExpectedCellTypeItem { Rank = idx + 1, CellType = ct })
                    .ToList();
            }
            else
            {
                // No saved order - use frequency-based order (most frequent first as default)
                _expectedDistributionItems = FilteredData.RetainedCells
                    .GroupBy(c => c.Labels)
                    .OrderByDescending(g => g.Count())
                    .Select((g, idx) => new ExpectedCellTypeItem
                    {
                        Rank = idx + 1,
                        CellType = g.Key
                    })
                    .ToList();
            }

            // Assign default weights (will be overwritten if saved weights exist)
            AssignDefaultWeights();

            // Use the saved weights
            var savedWeights = _savedExpectedWeights;
            if (savedWeights.Count > 0)
            {
                foreach (var item in _expectedDistributionItems)
                {
                    if (savedWeights.TryGetValue(item.CellType, out double weight))
                        item.Weight = weight;
                }
                // Re-sort by weight after loading
                _expectedDistributionItems = _expectedDistributionItems
                    .OrderByDescending(x => x.Weight)
                    .ToList();
                UpdateExpectedRanks();
            }

            ExpectedDistributionListBox.ItemsSource = _expectedDistributionItems;
            UpdateWeightSumText();

            // Reset distillation state
            ClearDistillation();

            // Update protection hint
            UpdateProtectionHint();

            // NOTE: Do NOT save here - only save when user explicitly changes the order
            // (via Move Up/Down, drag-drop, or Reset buttons)
            // Saving here would overwrite the full saved order with a truncated version
            // when some cell types are temporarily filtered out
        }

        /// <summary>Drops the refined labels and the markers chosen with them, and what the later steps made from them.</summary>
        private void ClearDistillation()
        {
            SetDistillation(null);
            ReclassifiedCountText.Text = "0";
            DistillationTotalText.Text = FilteredData.TotalRetained.ToString();
            ReclassifiedPercentText.Text = "(0%)";
            ReclassificationGrid.ItemsSource = null;
            TransitionSummaryPanel.Children.Clear();
            IterationProgressPanel.Visibility = Visibility.Collapsed;
            IterationHistoryList.ItemsSource = null;
            DrawDistillationPieCharts();
        }

        /// <summary>Puts new labels in place, with the markers chosen with them. Markers chosen for the labels before go.</summary>
        private void SetDistillation(DistilledDataset labels)
        {
            DistilledData = labels;
            UpdateAutoSelectedMarkersBanner();
            ClearFeatureResult();
        }

        /// <summary>
        /// Keeps the current expected order and weights, and saves them beside the parquet file
        /// </summary>
        private void SaveExpectedOrder()
        {
            _savedExpectedOrder = _expectedDistributionItems.Select(x => x.CellType).ToList();
            _savedExpectedWeights = _expectedDistributionItems.ToDictionary(x => x.CellType, x => x.Weight);
            if (_settingsService.Save(_parquetPath, _savedExpectedOrder, _savedExpectedWeights) is string problem)
                StatusText.Text = problem;
        }

        private void SensitivitySlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (SensitivityValueText == null || SensitivityHintText == null) return;

            SensitivityValueText.Text = e.NewValue.ToString("F2");

            // Update hint text for kNN prior influence
            if (e.NewValue < 0.2)
                SensitivityHintText.Text = "(pure kNN - data only)";
            else if (e.NewValue < 0.5)
                SensitivityHintText.Text = "(kNN + mild prior)";
            else if (e.NewValue < 0.8)
                SensitivityHintText.Text = "(balanced)";
            else
                SensitivityHintText.Text = "(prior dominates)";
        }

        private void DetectionPatternSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (DetectionWeightValueText == null || DetectionWeightHintText == null) return;

            DetectionWeightValueText.Text = e.NewValue.ToString("F2");

            // Update hint text for detection pattern weight ("Dark Matter" metric)
            if (e.NewValue < 0.1)
                DetectionWeightHintText.Text = "(intensity only)";
            else if (e.NewValue < 0.25)
                DetectionWeightHintText.Text = "(mild pattern influence)";
            else if (e.NewValue < 0.4)
                DetectionWeightHintText.Text = "(recommended)";
            else if (e.NewValue < 0.55)
                DetectionWeightHintText.Text = "(strong pattern influence)";
            else
                DetectionWeightHintText.Text = "(pattern dominant)";
        }

        #region PPI (Biological Gravity)

        private async void PPIDownload_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                PPIDownloadButton.IsEnabled = false;
                PPIDownloadProgress.Visibility = Visibility.Visible;
                PPIStatusPanel.Visibility = Visibility.Collapsed;

                // Set data directory (same as parquet file location, or AppData)
                string dataDir = !string.IsNullOrEmpty(ParquetPathTextBox?.Text)
                    ? System.IO.Path.GetDirectoryName(ParquetPathTextBox.Text)
                    : System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "TransmutationLearning", "STRING");

                _ppiService.SetDataDirectory(dataDir);

                // Download with progress
                var progress = new Progress<(string status, double percent)>(p =>
                {
                    PPIProgressText.Text = p.status;
                    PPIProgressBar.Value = p.percent;
                });

                await _ppiService.DownloadDataAsync(progress, System.Threading.CancellationToken.None);

                // Load the data
                PPIProgressText.Text = "Loading PPI data...";
                await _ppiService.LoadDataAsync(progress, System.Threading.CancellationToken.None);

                // Update UI
                UpdatePPIStatus();
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Error downloading STRING data: {ex.Message}", "Error",
                    MessageBoxButton.OK, MessageBoxImage.Error);
                PPIStatusText.Text = "Download failed";
                PPIDetailsText.Text = ex.Message;
            }
            finally
            {
                PPIDownloadButton.IsEnabled = true;
                PPIDownloadProgress.Visibility = Visibility.Collapsed;
                PPIStatusPanel.Visibility = Visibility.Visible;
            }
        }

        private void PPIWeightSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (PPIWeightValueText == null || PPIWeightHintText == null) return;

            PPIWeightValueText.Text = e.NewValue.ToString("F2");

            // Update hint text
            if (e.NewValue < 0.1)
                PPIWeightHintText.Text = "(disabled)";
            else if (e.NewValue < 0.3)
                PPIWeightHintText.Text = "(mild biology)";
            else if (e.NewValue < 0.6)
                PPIWeightHintText.Text = "(balanced)";
            else if (e.NewValue < 0.8)
                PPIWeightHintText.Text = "(strong biology)";
            else
                PPIWeightHintText.Text = "(biology dominant)";
        }

        private void UpdatePPIStatus()
        {
            if (_ppiService.IsLoaded)
            {
                PPIStatusText.Text = $"✓ STRING data loaded";
                PPIDetailsText.Text = $"{_ppiService.TotalInteractions:N0} interactions, {_ppiService.TotalProteins:N0} proteins";
                PPIDownloadButton.Content = "Reload";
                PPIWeightPanel.Visibility = Visibility.Visible;

                // Show mapping stats if we have data
                if (Dataset?.ProteinMatrix != null)
                {
                    var (mapped, total) = _ppiService.GetMappingStats(Dataset.ProteinMatrix.Keys);
                    PPIMappingText.Text = $"Mapped {mapped:N0} of {total:N0} proteins ({100.0 * mapped / total:F1}%)";
                }
            }
            else
            {
                PPIStatusText.Text = "STRING data not loaded";
                PPIDetailsText.Text = "Download ~35MB to enable biological context";
                PPIDownloadButton.Content = "Download STRING Data";
                PPIWeightPanel.Visibility = Visibility.Collapsed;
            }
        }

        private double GetPPIWeight()
        {
            if (!_ppiService.IsLoaded || PPIWeightSlider == null)
                return 0.0;
            return PPIWeightSlider.Value;
        }

        private PPIService GetPPIServiceIfEnabled()
        {
            if (!_ppiService.IsLoaded || GetPPIWeight() < 0.01)
                return null;
            return _ppiService;
        }

        /// <summary>
        /// Try to load PPI data if it exists locally (called during initialization)
        /// </summary>
        private async Task TryLoadExistingPPIData()
        {
            try
            {
                string dataDir = !string.IsNullOrEmpty(ParquetPathTextBox?.Text)
                    ? System.IO.Path.GetDirectoryName(ParquetPathTextBox.Text)
                    : System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "TransmutationLearning", "STRING");

                _ppiService.SetDataDirectory(dataDir);

                if (_ppiService.DataFilesExist())
                {
                    PPIStatusText.Text = "Loading existing STRING data...";
                    await _ppiService.LoadDataAsync(null, System.Threading.CancellationToken.None);
                    UpdatePPIStatus();
                }
            }
            catch
            {
                // Silently ignore - PPI is optional
            }
        }

        #endregion

        private void MoveExpectedUp_Click(object sender, RoutedEventArgs e)
        {
            var selected = ExpectedDistributionListBox.SelectedItem as ExpectedCellTypeItem;
            if (selected == null) return;

            int idx = _expectedDistributionItems.IndexOf(selected);
            if (idx > 0)
            {
                // Swap weights between the two items
                var other = _expectedDistributionItems[idx - 1];
                double tempWeight = selected.Weight;
                selected.Weight = other.Weight;
                other.Weight = tempWeight;

                // Swap positions
                _expectedDistributionItems.RemoveAt(idx);
                _expectedDistributionItems.Insert(idx - 1, selected);
                UpdateExpectedRanks();
                ExpectedDistributionListBox.ItemsSource = null;
                ExpectedDistributionListBox.ItemsSource = _expectedDistributionItems;
                ExpectedDistributionListBox.SelectedItem = selected;
                UpdateWeightSumText();
                UpdateProtectionHint();
                SaveExpectedOrder();
            }
        }

        private void MoveExpectedDown_Click(object sender, RoutedEventArgs e)
        {
            var selected = ExpectedDistributionListBox.SelectedItem as ExpectedCellTypeItem;
            if (selected == null) return;

            int idx = _expectedDistributionItems.IndexOf(selected);
            if (idx < _expectedDistributionItems.Count - 1)
            {
                // Swap weights between the two items
                var other = _expectedDistributionItems[idx + 1];
                double tempWeight = selected.Weight;
                selected.Weight = other.Weight;
                other.Weight = tempWeight;

                // Swap positions
                _expectedDistributionItems.RemoveAt(idx);
                _expectedDistributionItems.Insert(idx + 1, selected);
                UpdateExpectedRanks();
                ExpectedDistributionListBox.ItemsSource = null;
                ExpectedDistributionListBox.ItemsSource = _expectedDistributionItems;
                ExpectedDistributionListBox.SelectedItem = selected;
                UpdateWeightSumText();
                UpdateProtectionHint();
                SaveExpectedOrder();
            }
        }

        private void ResetExpectedWeights_Click(object sender, RoutedEventArgs e)
        {
            AssignDefaultWeights();
            SortByWeightAndRefresh();
            SaveExpectedOrder();
        }

        private void PriorWeight_ValueChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
        {
            if (_expectedDistributionItems == null || _expectedDistributionItems.Count == 0) return;
            if (e.OldValue == null) return; // the box is being filled as the list appears; nobody typed

            // In manual mode, just update the sum display without normalizing
            if (ManualWeightsCheckBox?.IsChecked == true)
            {
                UpdateWeightSumText();
                SaveExpectedOrder();
                return;
            }

            NormalizeWeights();
            SortByWeightAndRefresh();
            SaveExpectedOrder();
        }

        private void ManualWeightsCheckBox_Changed(object sender, RoutedEventArgs e)
        {
            // When switching from manual to auto mode, normalize and sort
            if (ManualWeightsCheckBox?.IsChecked == false && _expectedDistributionItems?.Count > 0)
            {
                NormalizeWeights();
                SortByWeightAndRefresh();
                SaveExpectedOrder();
            }
        }

        private void AssignDefaultWeights()
        {
            // Use exponential decay: 0.5^0, 0.5^1, 0.5^2, ... then normalize
            double decayFactor = 0.5;
            double total = 0;

            for (int i = 0; i < _expectedDistributionItems.Count; i++)
            {
                double weight = Math.Pow(decayFactor, i);
                _expectedDistributionItems[i].Weight = weight;
                total += weight;
            }

            // Normalize to sum to 1
            foreach (var item in _expectedDistributionItems)
            {
                item.Weight = Math.Round(item.Weight / total, 2);
            }

            // Fix rounding errors - adjust first item
            double sum = _expectedDistributionItems.Sum(x => x.Weight);
            if (Math.Abs(sum - 1.0) > 0.001)
            {
                _expectedDistributionItems[0].Weight += (1.0 - sum);
                _expectedDistributionItems[0].Weight = Math.Round(_expectedDistributionItems[0].Weight, 2);
            }
        }

        private void NormalizeWeights()
        {
            double sum = _expectedDistributionItems.Sum(x => x.Weight);
            if (sum <= 0)
            {
                AssignDefaultWeights();
                return;
            }

            foreach (var item in _expectedDistributionItems)
            {
                item.Weight = Math.Round(item.Weight / sum, 2);
            }

            // Fix rounding errors
            sum = _expectedDistributionItems.Sum(x => x.Weight);
            if (Math.Abs(sum - 1.0) > 0.001 && _expectedDistributionItems.Count > 0)
            {
                _expectedDistributionItems[0].Weight += (1.0 - sum);
                _expectedDistributionItems[0].Weight = Math.Round(_expectedDistributionItems[0].Weight, 2);
            }

            UpdateWeightSumText();
        }

        private void SortByWeightAndRefresh()
        {
            _expectedDistributionItems = _expectedDistributionItems
                .OrderByDescending(x => x.Weight)
                .ToList();

            UpdateExpectedRanks();
            ExpectedDistributionListBox.ItemsSource = null;
            ExpectedDistributionListBox.ItemsSource = _expectedDistributionItems;
            UpdateWeightSumText();
            UpdateProtectionHint();
        }

        private void UpdateWeightSumText()
        {
            double sum = _expectedDistributionItems.Sum(x => x.Weight);
            WeightSumText.Text = $"Sum: {sum:F2}";
            WeightSumText.Foreground = Math.Abs(sum - 1.0) < 0.01
                ? new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(5, 150, 105))  // Green
                : new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(220, 38, 38)); // Red
        }

        private void UpdateExpectedRanks()
        {
            for (int i = 0; i < _expectedDistributionItems.Count; i++)
            {
                _expectedDistributionItems[i].Rank = i + 1;
            }
        }

        private ExpectedDistribution BuildExpectedDistribution()
        {
            // Normalize weights proportionally if they don't sum to 1
            var weights = new Dictionary<string, double>();
            double sum = _expectedDistributionItems.Sum(x => x.Weight);

            if (sum > 0 && Math.Abs(sum - 1.0) > 0.001)
            {
                // Normalize proportionally
                foreach (var item in _expectedDistributionItems)
                {
                    weights[item.CellType] = item.Weight / sum;
                }
            }
            else if (sum > 0)
            {
                // Already sums to 1
                foreach (var item in _expectedDistributionItems)
                {
                    weights[item.CellType] = item.Weight;
                }
            }
            else
            {
                // All zeros - use equal weights
                double equalWeight = 1.0 / _expectedDistributionItems.Count;
                foreach (var item in _expectedDistributionItems)
                {
                    weights[item.CellType] = equalWeight;
                }
            }

            return new ExpectedDistribution
            {
                RankedCellTypes = _expectedDistributionItems.Select(x => x.CellType).ToList(),
                Proportions = weights
            };
        }

        private void PreviewDistillation_Click(object sender, RoutedEventArgs e)
        {
            if (FilteredData == null || FilteredData.TotalRetained == 0)
            {
                MessageBox.Show("No retained cells available. Please complete confidence filtering first.",
                    "Info", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            if (Dataset?.ProteinMatrix == null || Dataset.ProteinMatrix.Count == 0)
            {
                MessageBox.Show("No protein expression data available.",
                    "Info", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            var expectedDist = BuildExpectedDistribution();
            int k = GetKNeighbors();
            double sensitivity = SensitivitySlider.Value;
            double minConfidence = GetMinConfidence();
            int protectionRank = GetProtectionRank();
            double detectionWeight = GetDetectionPatternWeight();
            var ppiService = GetPPIServiceIfEnabled();
            double ppiWeight = GetPPIWeight();

            var (wouldReclassify, newDistribution) = _distillationService.PreviewKnnDistillation(
                FilteredData.RetainedCells,
                Dataset.ProteinMatrix,
                expectedDist,
                k,
                sensitivity,
                minConfidence,
                protectionRank,
                null, // no protein subset
                detectionWeight,
                ppiService,
                ppiWeight);

            ReclassifiedCountText.Text = wouldReclassify.ToString();
            ReclassifiedPercentText.Text = $"({(wouldReclassify * 100.0 / FilteredData.TotalRetained):F1}%)";
        }

        /// <summary>
        /// Gets protection rank from combo box (0 = None, 1-4 = Top N)
        /// </summary>
        private int GetProtectionRank()
        {
            if (ProtectionRankCombo == null) return 2; // Default
            return ProtectionRankCombo.SelectedIndex; // 0 = None, 1 = Top 1, 2 = Top 2, etc.
        }

        /// <summary>
        /// Gets detection pattern weight from slider (0-0.7, "Dark Matter" metric)
        /// </summary>
        private double GetDetectionPatternWeight()
        {
            if (DetectionPatternSlider == null) return 0.3; // Default
            return DetectionPatternSlider.Value;
        }

        /// <summary>
        /// Gets k (number of neighbors) from combo box
        /// </summary>
        private int GetKNeighbors()
        {
            return (int)ChosenNumber(KNeighborsCombo);
        }

        /// <summary>
        /// Gets minimum confidence threshold from combo box
        /// </summary>
        private double GetMinConfidence()
        {
            return ChosenNumber(MinConfidenceCombo);
        }

        /// <summary>
        /// Updates the protection hint text based on current settings
        /// </summary>
        private void UpdateProtectionHint()
        {
            if (ProtectionHintText == null || _expectedDistributionItems == null) return;

            int protectionRank = GetProtectionRank();
            if (protectionRank == 0)
            {
                ProtectionHintText.Text = "(no protection)";
                return;
            }

            var protectedTypes = _expectedDistributionItems
                .Where(item => item.Rank <= protectionRank)
                .Select(item => item.CellType)
                .ToList();

            if (protectedTypes.Count == 0)
            {
                ProtectionHintText.Text = "(no types to protect)";
            }
            else if (protectedTypes.Count == 1)
            {
                ProtectionHintText.Text = $"(protects {protectedTypes[0]})";
            }
            else
            {
                ProtectionHintText.Text = $"(protects {string.Join(", ", protectedTypes)})";
            }
        }

        private void ProtectionRankCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            UpdateProtectionHint();
        }

        private async void RunDistillation_Click(object sender, RoutedEventArgs e)
        {
            if (FilteredData == null || FilteredData.TotalRetained == 0)
            {
                MessageBox.Show("No retained cells available. Please complete confidence filtering first.",
                    "Info", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            if (Dataset?.ProteinMatrix == null || Dataset.ProteinMatrix.Count == 0)
            {
                MessageBox.Show("No protein expression data available.",
                    "Info", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            try
            {
                RunDistillationButton.IsEnabled = false;
                RunSmartDistillationButton.IsEnabled = false;
                LoadingOverlay.Visibility = Visibility.Visible;
                LoadingText.Text = "Computing kNN distillation...";

                var expectedDist = BuildExpectedDistribution();
                int k = GetKNeighbors();
                double sensitivity = SensitivitySlider.Value;
                double minConfidence = GetMinConfidence();
                int protectionRank = GetProtectionRank();
                double detectionWeight = GetDetectionPatternWeight();
                var ppiService = GetPPIServiceIfEnabled();
                double ppiWeight = GetPPIWeight();

                // Get protein subset for similarity computation
                // This is especially important when PPI is enabled - computing PPI on all detected
                // proteins biases toward housekeeping/cytoskeletal proteins with dense interaction networks
                // Using selected markers (if available) gives more biologically meaningful results
                HashSet<string> proteinSubset = null;
                Func<List<CellClassification>, IEnumerable<string>> chooseAgain = _ => null;
                if (_featureResult?.SelectedMarkers?.Count > 0)
                {
                    proteinSubset = new HashSet<string>(_featureResult.SelectedMarkers.Select(m => m.ProteinName));
                    var selection = _featureResult;
                    chooseAgain = training => selection.Retrain(training).Markers;
                }
                else if (AutoSelectedMarkers != null)
                {
                    proteinSubset = new HashSet<string>(AutoSelectedMarkers.Select(m => m.ProteinName));
                    var smart = DistilledData;
                    chooseAgain = training => smart.Retrain(training).AutoSelectedMarkers.Select(m => m.ProteinName);
                }

                var (cells, dataset) = (FilteredData, Dataset);
                DistilledDataset Distil(List<CellClassification> training, HashSet<string> proteins) => _distillationService.RunKnnDistillation(
                    training,
                    dataset.ProteinMatrix,
                    expectedDist,
                    k,
                    sensitivity,
                    minConfidence,
                    protectionRank,
                    proteins,
                    detectionWeight,
                    ppiService,
                    ppiWeight);

                var labels = await Task.Run(() => Distil(cells.RetainedCells, proteinSubset));
                labels.Retrain = training => Distil(training, chooseAgain(training)?.ToHashSet());
                if (!ReferenceEquals(cells, FilteredData))
                    return;

                SetDistillation(labels);

                // Update UI
                ReclassifiedCountText.Text = DistilledData.ReclassifiedCount.ToString();
                DistillationTotalText.Text = DistilledData.TotalCells.ToString();
                ReclassifiedPercentText.Text = $"({DistilledData.ReclassificationPercent:F1}%)";

                // Show reclassification details
                ReclassificationGrid.ItemsSource = DistilledData.ReclassificationHistory
                    .Where(r => r.WasReclassified)
                    .OrderBy(r => r.OriginalLabel)
                    .ThenBy(r => r.DistilledLabel)
                    .ToList();

                // Update transition summary
                UpdateTransitionSummary();

                // Redraw pie charts
                DrawDistillationPieCharts();

                // Hide iteration progress panel (if it was shown from a previous smart distillation)
                IterationProgressPanel.Visibility = Visibility.Collapsed;

                StatusText.Text = $"Distillation finished on {(proteinSubset == null ? "all proteins" : $"the {proteinSubset.Count} selected markers")}. {DistilledData.ReclassifiedCount} cells relabelled.";
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Error during distillation: {ex.Message}", "Error",
                    MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally
            {
                RunDistillationButton.IsEnabled = true;
                RunSmartDistillationButton.IsEnabled = true;
                LoadingOverlay.Visibility = Visibility.Collapsed;
                LoadingText.Text = "Loading...";
            }
        }

        private void SkipDistillation_Click(object sender, RoutedEventArgs e)
        {
            // Move to Feature Selection tab without applying distillation
            if (DistilledData != null)
            {
                if (!MayDropResults()) return;
                ClearDistillation();
            }
            MainTabControl.SelectedIndex = 2; // Feature Selection tab
        }

        private async void RunSmartDistillation_Click(object sender, RoutedEventArgs e)
        {
            if (FilteredData == null || FilteredData.TotalRetained == 0)
            {
                MessageBox.Show("No retained cells available. Please complete confidence filtering first.",
                    "Info", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            if (Dataset?.ProteinMatrix == null || Dataset.ProteinMatrix.Count == 0)
            {
                MessageBox.Show("No protein expression data available.",
                    "Info", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            // RAM usage warning for large datasets
            // The similarity matrix is O(N²): 15k cells = ~1.8GB, 20k cells = ~3.2GB
            int cellCount = FilteredData.TotalRetained;
            if (cellCount > 15000)
            {
                long estimatedBytes = (long)cellCount * cellCount * sizeof(double);
                double estimatedGB = estimatedBytes / (1024.0 * 1024.0 * 1024.0);

                var result = MessageBox.Show(
                    $"Warning: Your dataset has {cellCount:N0} cells.\n\n" +
                    $"The distillation algorithm requires computing a pairwise similarity matrix, " +
                    $"which will use approximately {estimatedGB:F1} GB of RAM.\n\n" +
                    $"This may cause the application to crash or become unresponsive on systems with limited memory.\n\n" +
                    $"Do you want to proceed?",
                    "Large Dataset Warning",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Warning);

                if (result != MessageBoxResult.Yes)
                    return;
            }

            try
            {
                // Disable buttons during processing
                RunSmartDistillationButton.IsEnabled = false;
                RunDistillationButton.IsEnabled = false;
                PreviewDistillationButton.IsEnabled = false;
                SkipDistillationButton.IsEnabled = false;

                // Show progress panel
                IterationProgressPanel.Visibility = Visibility.Visible;
                IterationHistoryList.ItemsSource = null;

                // Build settings from UI
                var settings = new IterativeDistillationSettings
                {
                    K = GetKNeighbors(),
                    MinConfidence = GetMinConfidence(),
                    PriorInfluence = SensitivitySlider.Value,
                    ProtectionRank = GetProtectionRank(),
                    DetectionPatternWeight = GetDetectionPatternWeight(),
                    PPIService = GetPPIServiceIfEnabled(),
                    PPIWeight = GetPPIWeight()
                };

                var expectedDist = BuildExpectedDistribution();

                // Create progress reporter
                var progress = new Progress<IterationProgress>(UpdateIterationProgress);

                // Run iterative distillation on background thread
                var (cells, dataset) = (FilteredData, Dataset);
                var result = await Task.Run(() => _iterativeDistillationService.RunIterativeDistillation(
                    cells.RetainedCells,
                    dataset.ProteinMatrix,
                    expectedDist,
                    settings,
                    progress));

                // The cells were changed while it ran: these labels are not theirs
                if (!ReferenceEquals(cells, FilteredData))
                {
                    StatusText.Text = "Smart Distillation was discarded, because the retained cells changed while it ran.";
                    return;
                }

                // Store results
                SetDistillation(result.FinalLabels);

                // Update UI with final results
                DisplayIterativeResults(result);

                StatusText.Text = result.Converged
                    ? $"Smart Distillation converged after {result.IterationsRun} iterations. {result.FinalMarkerCount} markers selected."
                    : $"Smart Distillation ended after {result.IterationsRun} iterations without converging. {result.FinalMarkerCount} markers selected.";
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Error during smart distillation: {ex.Message}", "Error",
                    MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally
            {
                // Re-enable buttons
                RunSmartDistillationButton.IsEnabled = true;
                RunDistillationButton.IsEnabled = true;
                PreviewDistillationButton.IsEnabled = true;
                SkipDistillationButton.IsEnabled = true;
            }
        }

        private void UpdateIterationProgress(IterationProgress progress)
        {
            Dispatcher.Invoke(() =>
            {
                IterationStatusText.Text = progress.Status;
                IterationProgressBar.Value = progress.Percent;
            });
        }

        private void DisplayIterativeResults(IterativeDistillationResult result)
        {
            // Update iteration history list
            IterationHistoryList.ItemsSource = result.History;

            // Update stats
            ReclassifiedCountText.Text = result.TotalReclassified.ToString();
            DistillationTotalText.Text = result.TotalCells.ToString();
            ReclassifiedPercentText.Text = result.TotalCells > 0
                ? $"({result.TotalReclassified * 100.0 / result.TotalCells:F1}%)"
                : "(0%)";

            // Update reclassification details grid
            if (result.FinalLabels != null)
            {
                ReclassificationGrid.ItemsSource = result.FinalLabels.ReclassificationHistory
                    .Where(r => r.WasReclassified)
                    .OrderBy(r => r.OriginalLabel)
                    .ThenBy(r => r.DistilledLabel)
                    .ToList();

                // Update transition summary
                UpdateTransitionSummary();
            }

            // Redraw pie charts
            DrawDistillationPieCharts();

            // Update progress panel to show completion
            IterationStatusText.Text = result.Converged
                ? $"✓ Converged after {result.IterationsRun} iterations with {result.FinalMarkerCount} markers"
                : $"Completed {result.IterationsRun} iterations with {result.FinalMarkerCount} markers";
        }

        private void UpdateTransitionSummary()
        {
            TransitionSummaryPanel.Children.Clear();

            if (DistilledData == null) return;

            var transitions = DistilledData.GetTransitionCounts();
            if (transitions.Count == 0)
            {
                TransitionSummaryPanel.Children.Add(new TextBlock
                {
                    Text = "No reclassifications made",
                    FontStyle = FontStyles.Italic,
                    Foreground = Brushes.Gray,
                    FontSize = 10
                });
                return;
            }

            foreach (var kvp in transitions.OrderByDescending(x => x.Value))
            {
                var panel = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 1, 0, 1) };
                panel.Children.Add(new TextBlock
                {
                    Text = $"{kvp.Key.From} → {kvp.Key.To}: ",
                    FontSize = 10
                });
                panel.Children.Add(new TextBlock
                {
                    Text = kvp.Value.ToString(),
                    FontWeight = FontWeights.SemiBold,
                    FontSize = 10,
                    Foreground = new SolidColorBrush(Color.FromRgb(217, 119, 6))
                });
                TransitionSummaryPanel.Children.Add(panel);
            }
        }

        private void DrawDistillationPieCharts()
        {
            _chartRenderer.DrawDistributionPieChart(OriginalDistPieCanvas, GetOriginalDistribution());
            _chartRenderer.DrawDistributionPieChart(DistilledDistPieCanvas, GetDistilledDistribution());
        }

        private Dictionary<string, int> GetOriginalDistribution()
        {
            if (FilteredData == null) return new Dictionary<string, int>();
            return FilteredData.RetainedCells
                .GroupBy(c => c.Labels)
                .ToDictionary(g => g.Key, g => g.Count());
        }

        private Dictionary<string, int> GetDistilledDistribution()
        {
            if (DistilledData != null && DistilledData.DistillationApplied)
            {
                return DistilledData.GetDistilledDistribution();
            }
            return GetOriginalDistribution();
        }

        private void DistillationPieCanvas_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (FilteredData != null && e.NewSize.Width > 0 && e.NewSize.Height > 0)
            {
                DrawDistillationPieCharts();
            }
        }

        #endregion
    }
}
