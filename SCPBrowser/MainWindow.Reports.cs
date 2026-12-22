using SCPBrowser.Services;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;

namespace SCPBrowser
{
    /// <summary>
    /// What the window writes out: the export panel, the analysis report and the classification diagnostics.
    /// </summary>
    public partial class MainWindow
    {
        /// <summary>
        /// Utils ▸ Export Analysis Report. Same feature as the button on the PLP export panel; surfaced in the menu
        /// because it is the reproducibility record (what settings produced these figures) and should be findable
        /// without knowing it lives in the export tab.
        /// </summary>
        private async void ExportAnalysisReport_Click(object sender, RoutedEventArgs e)
        {
            if (!_hasOpenProject) return;
            // The export brings the panel up to date first, so a panel never opened describes the data the analyses use now.
            await ReportingFailuresAsync("The analysis report was not written.", ExportPLPControl.ExportAnalysisReportAsync);
        }

        private async void ExportPLP_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (!_hasOpenProject)
                    return;

                BringPanelToFront(ExportPLPControl);
                if (!await ExportPLPControl.OpenAsync())
                {
                    MessageBox.Show(ExportPLPControl.NoDataReason, "Export",
                        MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
            }
            catch (Exception ex)
            {

                MessageBox.Show($"Error opening PLP export:\n\n{ex.Message}", "Error",
                    MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        /// <summary>
        /// What the export panel is built from: the data the analyses use now, the negative controls that produced it and
        /// what goes with it. The panel reads it when it opens, before the analysis report, and when the session changes
        /// while it is open (see ExportPLPControl.FollowSession). Null when there is no data.
        /// </summary>
        private async Task<ExportPanelContent> ReadExportPanelContentAsync()
        {
            // Use filtered data (respects plate filter + protein cutoff)
            var filters = _dataFilterService;
            var data = filters?.FilteredData;
            if (data == null)
                return null;

            // Gather all data needed by the export control
            var excludedRuns = await _parquetService.GetExcludedRunNamesAsync();
            // The thresholds are read once: they make the labels handed to the panel, and its report states them.
            var thresholds = PeptideTicTab.ConfidenceThresholds;
            var cellTypePredictions = ConfidenceThresholdView.Apply(_session?.Predictions, thresholds);
            var rawFileToPlateId = _dataFilterService?.RawFileToPlateId;
            var plateIdToName = _dataFilterService?.PlateIdToName;

            // Get checked conditions from PeptideTicControl
            var checkedBioConditions = PeptideTicTab.CheckedBioConditions;
            var checkedCellTypes = PeptideTicTab.CheckedCellTypes;
            var checkedPlates = PeptideTicTab.CheckedPlates;

            // Single source of truth: the runs currently in the Explorer selection (filters + lasso, minus manual
            // exclusions). Supersedes the checkbox sets above so the lasso constrains the export. Null = Explorer
            // not rendered yet → the export falls back to re-deriving from the checkboxes.
            var selectedRunNames = PeptideTicTab.GetSelectedRunNames()?.ToList();

            // Load FASTA annotations
            Dictionary<string, FastaParserService.ProteinAnnotation> fastaAnnotations = null;
            try
            {
                var fastaService = new FastaParserService(_currentProjectPath);
                fastaAnnotations = await fastaService.GetAllAnnotationsAsync();
            }
            catch
            {
                fastaAnnotations = new Dictionary<string, FastaParserService.ProteinAnnotation>();
            }

            // Persisted k-means cluster labels (run → "Cluster N") so "K-means cluster" can be chosen as an
            // export label. Empty/absent if the user has never run k-means.
            Dictionary<string, string> kmeansLabels = null;
            try { kmeansLabels = _projectDatabaseService != null ? await _projectDatabaseService.LoadKMeansLabelsAsync() : null; }
            catch { kmeansLabels = null; }

            return new ExportPanelContent(data, excludedRuns, cellTypePredictions,
                rawFileToPlateId, plateIdToName, fastaAnnotations,
                checkedBioConditions, checkedCellTypes, checkedPlates, selectedRunNames, kmeansLabels,
                MainControlTab.BackgroundRemoval,
                DescribeAnalysisCohort(),   // what the panel's report states about its runs
                thresholds,                 // the thresholds that made its labels
                new AnalysisOutcome(        // and what the load and the last UMAP layout actually did
                    _missingImports.ToList(), PeptideTicTab.ScatterPlot?.UmapEngineUsed, PeptideTicTab.ScatterPlot?.UmapEngineWarning),
                new ProteinCutoffs(filters.ProteinCutoff, filters.UpperProteinCutoff));   // and the cutoffs that made this data
        }

        private async void PeptideTicTab_ExportDiagnosticsRequested(object? sender, EventArgs e)
        {
            try
            {
                var predictions = ShownPredictions;

                if (predictions == null || predictions.Count == 0)
                {
                    MessageBox.Show("No cell type predictions available to export.", 
                        "Export Diagnostics", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }

                if (ClassificationData == null)
                {
                    MessageBox.Show("No proteomics data loaded.", 
                        "Export Diagnostics", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }

                // Show save dialog
                var saveDialog = new Microsoft.Win32.SaveFileDialog
                {
                    Filter = "Tab-separated values (*.tsv)|*.tsv|All files (*.*)|*.*",
                    DefaultExt = ".tsv",
                    FileName = "CellType_Diagnostics"
                };

                if (!FilePicker.Show(saveDialog) || !SecondFile.MayWrite(GenePresencePath(saveDialog.FileName)))
                    return;

                LoadingOverlay.SetMessage("Exporting Classification Diagnostics");
                LoadingOverlay.SetProgress("Preparing data...");
                LoadingOverlay.Show();

                string genePresencePath = await ExportDiagnosticsFilesAsync(
                    saveDialog.FileName, new LoadingOverlayProgressReporter(LoadingOverlay));

                LoadingOverlay.Hide();

                MessageBox.Show($"Diagnostics exported successfully to:\n{saveDialog.FileName}\n\nGene presence matrix exported to:\n{genePresencePath}",
                    "Export Complete", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                LoadingOverlay.Hide();
                MessageBox.Show($"Error exporting diagnostics:\n\n{ex.Message}",
                    "Error", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        /// <summary>
        /// Writes the classification diagnostics to <paramref name="path"/> and the gene presence by cell type beside it,
        /// and returns the path of the second file. Both read each run's measurements from the data the cells were
        /// classified on, so every predicted run is described by its own values whatever plates or cutoffs are set; the
        /// Explorer's copy holds only the runs it draws, and a run outside it was written with no proteins. Shows no
        /// message: the caller tells the user.
        /// </summary>
        private async Task<string> ExportDiagnosticsFilesAsync(string path, IProgressReporter progress)
        {
            var predictions = ShownPredictions;
            var proteomicsData = ClassificationData
                ?? throw new InvalidOperationException("No proteomics data loaded.");

            await MainControlTab.ExportClassificationDiagnosticsAsync(path, predictions, proteomicsData, progress);

            var genePresencePath = GenePresencePath(path);
            await MainControlTab.ExportGenePresenceByCellTypeAsync(genePresencePath, predictions, proteomicsData, progress);
            return genePresencePath;
        }

        /// <summary>The second file of the diagnostics written to <paramref name="path"/>: the gene presence by cell type.</summary>
        private static string GenePresencePath(string path) => System.IO.Path.Combine(
            System.IO.Path.GetDirectoryName(path),
            System.IO.Path.GetFileNameWithoutExtension(path) + "_GenePresence.tsv");
    }
}
