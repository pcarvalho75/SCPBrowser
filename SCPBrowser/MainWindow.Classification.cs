using SCPBrowser.Services;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace SCPBrowser
{
    /// <summary>
    /// Cell types: classifying, the stored and earlier calls, marker labels, the evaluation and the confidence map.
    /// </summary>
    public partial class MainWindow
    {
        /// <summary>
        /// The data every cell-type classification runs on: all runs of the last load, after negative-control
        /// background removal. Never the copy a filter pass leaves in the Explorer or the bar chart, which holds only
        /// the runs of the ticked plates: the filters decide which classified runs are drawn, not which runs are
        /// classified, so a run of an unticked plate keeps its stored class and has it again when the plate is ticked.
        /// </summary>
        private ProteomicsData? ClassificationData => MainControlTab.AnalysisData;

        /// <summary>What a classification request came to: labels shown, or why none were.</summary>
        private enum ClassificationRequest { Shown, NoData, NoImport, Superseded, NoLabels }

        /// <summary>
        /// The one classification request of the window. It shows the labels the project of <paramref name="session"/> holds,
        /// as they are stored; cells without one are classified with its reference and the project's classification settings
        /// (key markers, excluded types, prior weights, marker options), unless <paramref name="storedOnly"/>. After a change
        /// this session made to the data (<see cref="ProjectSession.ReclassifyPending"/>) every cell is classified again. The
        /// labels go to the Explorer
        /// (<paramref name="selectCellTypeMode"/> turns it to Cell Type; with <paramref name="showNoLabels"/> a pass that
        /// made none is shown too). Progress goes to <paramref name="progress"/>. When another project becomes current
        /// meanwhile, nothing is shown or stored. What the user sees around it, the wait screen and the messages, is the
        /// caller's. A failure is thrown.
        /// </summary>
        private async Task<ClassificationRequest> RequestClassificationAsync(ProjectSession? session, IProgressReporter progress,
            bool selectCellTypeMode, bool showNoLabels, bool storedOnly = false, bool replaceStored = false)
        {
            var proteomicsData = ClassificationData;
            if (proteomicsData == null)
                return ClassificationRequest.NoData;
            // Labels of the marker classes are the project's: only a reclassify the user asks for replaces them.
            if (await StoredLabelsAreMarkerLabelsAsync())
                return await ShowStoredMarkerLabelsAsync(selectCellTypeMode, refresh: replaceStored && !storedOnly)
                    ? ClassificationRequest.Shown : ClassificationRequest.NoLabels;

            int? importId = await _parquetService.GetMostRecentImportIdAsync();
            if (!IsCurrent(session))
                return ClassificationRequest.Superseded;
            if (!importId.HasValue)
                return ClassificationRequest.NoImport;

            // The project's key markers, exclusions and weights, whether or not the reference browser was opened
            var classification = await ClassificationSettingsStore.CurrentAsync(session!.ReferenceDatabasePath, ProjectBrowserDialog?.OmicBrowser);
            bool recompute = replaceStored && !storedOnly;
            var appendRuns = !storedOnly && !recompute && session.ClassifyNewRuns
                ? await _parquetService.GetRawFileNamesOfImportAsync(importId.Value)
                : null;
            if (!IsCurrent(session))
                return ClassificationRequest.Superseded;
            var predictions = await MainControlTab.GetCellTypePredictionsAsync(
                proteomicsData,
                session.ReferenceDatabasePath,
                importId.Value,
                progress,
                classification.MarkersToApply,
                forceRecompute: recompute,
                classification.ExcludedCellTypes,
                classification.PriorWeights,
                markerOptions: classification.MarkerOptions,
                storedOnly: storedOnly,
                appendRuns: appendRuns);
            // Another project opened while the cells were classified: nothing of this one is written into it.
            if (!IsCurrent(session))
                return ClassificationRequest.Superseded;
            bool made = predictions != null && predictions.Count > 0;
            if (recompute && made)
                await SetReclassifyPendingAsync(false);

            if (!made && !showNoLabels)
            {
                PeptideTicTab.ShowNotClassified(MainControlTab.IsTranscriptomicDatabaseLoaded()
                    ? proteomicsData.RawFileNames.Count(run => _dataFilterService?.StoredExclusions?.ContainsKey(run) != true)
                    : 0);
                return ClassificationRequest.NoLabels;
            }
            await ShowPredictionsAsync(session, predictions, MainControlTab.GetCellTypeColorMap(), selectCellTypeMode);
            return made ? ClassificationRequest.Shown : ClassificationRequest.NoLabels;
        }

        // Set when the negative controls or the contaminants changed the data the cells are classified on, so the next
        // classification recomputes instead of serving the predictions stored for the old data. It is the open project's
        // (ProjectSession.ReclassifyPending) and is kept in the project too: closing it before any classification ran must
        // not let the next session show the old predictions as if nothing had changed.
        private const string ReclassifyPendingKey = ClassificationSettingsStore.ReclassifyPendingSetting;

        private async Task<bool> ReclassifyPendingAsync()
        {
            if (_session?.ReclassifyPending == true)
                return true;
            try { return _projectDatabaseService != null && await _projectDatabaseService.GetSettingAsync(ReclassifyPendingKey) == "True"; }
            catch { return false; }
        }

        private async Task SetReclassifyPendingAsync(bool pending)
        {
            if (_session is not { } session)
                return;
            session.ReclassifyPending = pending;
            try { await session.Database.SetSettingAsync(ReclassifyPendingKey, pending ? "True" : "False"); }
            catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"[SetReclassifyPendingAsync] {ex.Message}"); }
        }

        /// <summary>
        /// The classification request of a load (<paramref name="storedOnly"/>: the project's labels alone) and of an accepted
        /// offer. With <paramref name="selectCellTypeMode"/> the Explorer turns to Cell Type colouring once the cells have
        /// classes.
        /// </summary>
        private async Task AutoRunCellTypeClassificationAsync(bool selectCellTypeMode = true, bool storedOnly = false, bool replaceStored = false)
        {
            var session = _session;
            try
            {
                // A background pass: no wait screen, and nothing said when there is no data, import or label.
                await RequestClassificationAsync(session, new SilentProgressReporter(), selectCellTypeMode, showNoLabels: false, storedOnly, replaceStored);
            }
            catch (Exception ex)
            {
                // A pass overtaken by a newer one (another reference or method, or another project) publishes nothing.
                if (ex is OperationCanceledException || !IsCurrent(session))
                    return;
                // A background operation: no dialog, but the Explorer header says the classification failed and why.
                PeptideTicTab.ShowClassificationFailure(ex.GetBaseException().Message);
            }
        }

        /// <summary>True when the labels stored with the project come from the marker classifier.</summary>
        private async Task<bool> StoredLabelsAreMarkerLabelsAsync()
        {
            if (string.IsNullOrEmpty(_projectReferenceDatabasePath)) return false;
            try
            {
                string? method = ProjectClassificationMethod.StoredRowMethod(
                    await new CellTypeClassificationService(_projectReferenceDatabasePath).GetStoredScorerMethodAsync());
                return string.Equals(method, MarkerClassificationService.MarkerScorerMethod, StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[StoredLabelsAreMarkerLabelsAsync] {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// Silent progress reporter that doesn't update UI
        /// </summary>
        private class SilentProgressReporter : IProgressReporter
        {
            public void ReportMessage(string message)
            {

            }

            public void ReportProgress(string progress)
            {
                // Silent
            }
        }

        private async void PeptideTicTab_CellTypePredictionsRequested(object? sender, EventArgs e)
        {
            var session = _session;
            // Asked while a project opens or its data reloads: a restore of a saved Cell Type colouring, not a choice of
            // the user, and the load has shown the labels there are.
            if (_projectLoadInProgress || IsLoadingProjectData)
                return;
            try
            {
                LoadingOverlay.SetMessage("Computing Cell Type Classifications");
                LoadingOverlay.SetProgress("Analyzing protein expression patterns...");
                LoadingOverlay.Show();

                var outcome = await RequestClassificationAsync(session, new LoadingOverlayProgressReporter(LoadingOverlay),
                    selectCellTypeMode: false, showNoLabels: true);
                if (outcome == ClassificationRequest.Superseded)
                    return;   // the wait screen is the project's that is opening now, or was taken down with this one
                LoadingOverlay.Hide();
                if (outcome == ClassificationRequest.NoData)
                    MessageBox.Show("No data loaded.", "Error", MessageBoxButton.OK, MessageBoxImage.Warning);
                else if (outcome == ClassificationRequest.NoImport)
                    MessageBox.Show("No import data found.", "Error", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            catch (Exception ex)
            {
                // A pass overtaken by a newer one (another reference or method, or another project) publishes nothing:
                // no message, and the wait screen is left to the work that overtook it.
                if (ex is OperationCanceledException || !IsCurrent(session))
                    return;
                LoadingOverlay.Hide();
                MessageBox.Show($"Error computing cell type predictions:\n\n{ex.Message}",
                    "Error", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        /// <summary>The marker classifier of the project at <paramref name="databasePath"/>, on the data every view shows.</summary>
        private MarkerClassificationService MarkersOnLoadedData(string databasePath) => new(databasePath)
        {
            LoadedData = MainControlTab.LoadedData,
            BackgroundRemoval = MainControlTab.BackgroundRemoval,
        };

        /// <summary>
        /// After a marker-only classification (no reference profile loaded), the results are already saved to
        /// raw_file_cell_type_classifications. Load them and push them straight into the scatter: this unlocks the
        /// main-screen "Cell Type" colour option, caches the predictions (so re-selecting it works without a profile),
        /// and selects Cell Type mode.
        /// </summary>
        private async void ProjectBrowserDialog_MarkerCellsClassified(object? sender, EventArgs e)
        {
            var session = _session;
            try
            {
                if (await ShowStoredMarkerLabelsAsync(selectCellTypeMode: true))
                    await UpdatePipelineStatusAsync();
            }
            catch (Exception ex)
            {
                ReportFailure(session, "The cells were classified on their markers, but the Explorer could not show the labels. " +
                    "File, Reload Project Data reads them again.", ex);
            }
        }

        /// <summary>
        /// Shows the labels a marker classification stored for the project's runs: they become the session's predictions
        /// and the Explorer's, coloured by marker class, and Cell Type colouring becomes available. With
        /// <paramref name="selectCellTypeMode"/> the Explorer turns to it. False when no labels are stored. Labels made
        /// from another input than the panels' current one (a class or marker switched off, a setting or the data changed)
        /// are shown as they are, and the header says so. Only after a change of the data in this session
        /// (<see cref="ProjectSession.MarkerLabelsStale"/>) are the cells classified on the current panels first; when that
        /// stores nothing (no class left to score) nothing is shown.
        /// </summary>
        private async Task<bool> ShowStoredMarkerLabelsAsync(bool selectCellTypeMode, bool refresh = false)
        {
            var session = _session;
            if (session == null || MainControlTab.LoadedData == null) return false;

            int? importId = await session.Parquet.GetMostRecentImportIdAsync();
            if (!importId.HasValue || !IsCurrent(session)) return false;

            var markers = MarkersOnLoadedData(session.ReferenceDatabasePath);
            bool current = await markers.StoredLabelsMatchCurrentInputAsync();
            if (refresh && session.MarkerLabelsStale)
            {
                if (!IsCurrent(session)) return false;
                bool classified = (await markers.ClassifyAndStoreAsync()).Count > 0;
                if (!classified || !IsCurrent(session) || !(current = await markers.StoredLabelsMatchCurrentInputAsync())) return false;
                session.MarkerLabelsStale = false;
            }
            if (!IsCurrent(session)) return false;

            var predictions = await new CellTypeClassificationService(session.ReferenceDatabasePath)
                .LoadCellTypeClassificationsAsync();
            if (predictions == null || predictions.Count == 0 || !IsCurrent(session)) return false;
            if (!current)
                foreach (var call in predictions.Values)
                    call.MadeOtherwise = StoredCallOrigin.OtherMarkerInput;

            PeptideTicTab.EnableCellTypeClassification(true);
            await ShowPredictionsAsync(session, predictions, BuildMarkerCellTypeColorMap(predictions), selectCellTypeMode);
            return true;
        }

        /// <summary>
        /// The project's labels as the Explorer shows them: the session's stored labels under the Explorer's confidence
        /// thresholds (<see cref="ConfidenceThresholdView"/>). What the views export is what the user sees.
        /// </summary>
        private Dictionary<string, CellTypePredictionResult>? ShownPredictions =>
            ConfidenceThresholdView.Apply(_session?.Predictions, PeptideTicTab.ConfidenceThresholds);

        /// <summary>
        /// As <see cref="ShowPredictions"/>, with the cell types drawn in the colours saved with the project where the user
        /// recoloured them (the project's "CellTypeColors"); the classifier's colours stand for the rest. A recolour so
        /// survives a reclassify, as it survives a reopen.
        /// </summary>
        private async Task ShowPredictionsAsync(ProjectSession? session, Dictionary<string, CellTypePredictionResult>? predictions,
            Dictionary<string, System.Windows.Media.Color>? colorMap, bool selectCellTypeMode = false)
        {
            if (!IsCurrent(session))
                return;
            if (colorMap != null)
            {
                var saved = ColorMapper.ParseSavedColors(await _readSavedCellTypeColours(session!));
                // Another project opened during the read: these labels and colours are not written into it.
                if (!IsCurrent(session))
                    return;
                if (saved.Count > 0)
                {
                    colorMap = new Dictionary<string, System.Windows.Media.Color>(colorMap, colorMap.Comparer);
                    foreach (var (cellType, colour) in saved)
                        if (colorMap.ContainsKey(cellType))
                            colorMap[cellType] = colour;
                }
            }
            ShowPredictions(session, predictions, colorMap, selectCellTypeMode);
        }

        /// <summary>
        /// The one place the project's cell-type labels change: the session holds them for every view that shows or
        /// exports them, and the Explorer draws the same object. Null clears them. Labels of a <paramref name="session"/>
        /// that is no longer the open project are dropped: they belong to a project closed or replaced meanwhile.
        /// </summary>
        private void ShowPredictions(ProjectSession? session, Dictionary<string, CellTypePredictionResult>? predictions,
            Dictionary<string, System.Windows.Media.Color>? colorMap, bool selectCellTypeMode = false)
        {
            if (!IsCurrent(session))
                return;
            session!.Predictions = predictions;
            PeptideTicTab.SetCellTypePredictions(predictions, colorMap, selectCellTypeMode);

            // How many cells of the project have no call, for the header; the marker classes leave the excluded runs out.
            var excluded = _dataFilterService?.StoredExclusions;
            PeptideTicTab.ShowNotClassified(predictions is not { Count: > 0 } && !MainControlTab.IsTranscriptomicDatabaseLoaded() ? 0
                : ClassificationData?.RawFileNames.Count(run => predictions?.GetValueOrDefault(run)?.TopCellType == null
                    && excluded?.ContainsKey(run) != true) ?? 0);
        }

        /// <summary>The read of a project's saved cell-type colours ("CellTypeColors"); a field, so that a test can hold it back.</summary>
        private Func<ProjectSession, Task<string?>> _readSavedCellTypeColours =
            async session => await session.Database.GetSettingAsync("CellTypeColors");

        /// <summary>
        /// Assigns each marker class name its colour from the palette the profile classes use, in name order: distinct
        /// for up to 30 classes and never yellow. "Unassigned" is light grey and "Undetermined" a darker grey.
        /// </summary>
        private static Dictionary<string, System.Windows.Media.Color> BuildMarkerCellTypeColorMap(
            Dictionary<string, CellTypePredictionResult> predictions)
        {
            var names = predictions.Values.Select(p => p.TopCellType)
                .Where(s => !string.IsNullOrEmpty(s))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(s => s, StringComparer.OrdinalIgnoreCase)
                .ToList();
            var classes = names.Where(t => !string.Equals(t, "Unassigned", StringComparison.OrdinalIgnoreCase)).ToList();
            var palette = CellTypeClassificationManager.CellTypePalette(classes.Count);

            var map = new Dictionary<string, System.Windows.Media.Color>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < classes.Count; i++)
                map[classes[i]] = palette[i];
            foreach (var t in names.Except(classes, StringComparer.OrdinalIgnoreCase))
                map[t] = System.Windows.Media.Color.FromRgb(0xc8, 0xc8, 0xc8);
            // Cells under the confidence threshold are shown as Undetermined, so the legend and the points need its
            // colour too: the grey the profile classes use for it, apart from Unassigned's lighter grey.
            map[ConfidenceThresholdView.Undetermined] = System.Windows.Media.Color.FromRgb(180, 180, 180);
            return map;
        }

        private async void ProjectBrowserDialog_ReclassifyRequested(object? sender, ReclassifyRequestedEventArgs e) =>
            await ReclassifyFromBrowserAsync(e);

        /// <summary>
        /// What the reference browser's reclassification does, to its end: classifies every run again under the wait
        /// screen and tells the user the outcome. A pass overtaken by a newer one, or by another project, says nothing.
        /// </summary>
        private async Task ReclassifyFromBrowserAsync(ReclassifyRequestedEventArgs e)
        {
            var session = _session;
            try
            {
                // The request's flag and the project's: the browser's close always asks for its markers, and the
                // user's "apply key markers" choice is kept with the project.
                var classification = await ClassificationSettingsStore.CurrentAsync(_projectReferenceDatabasePath, ProjectBrowserDialog?.OmicBrowser);
                bool applyMarkers = e.ApplyKeyMarkers && classification.ApplyKeyMarkers;


                if (applyMarkers)
                {
                    LoadingOverlay.SetMessage("Reclassifying Cells with Key Markers");
                    LoadingOverlay.SetProgress("Applying key marker adjustments...");
                }
                else
                {
                    LoadingOverlay.SetMessage("Reclassifying Cells (Baseline)");
                    LoadingOverlay.SetProgress("Computing baseline scores without marker adjustments...");
                }
                LoadingOverlay.Show();

                if (ClassificationData == null)
                {
                    LoadingOverlay.Hide();
                    MessageBox.Show("No data loaded.", "Error", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }

                // Calls that a pass would not make the same way (an earlier program, other data) may be behind a figure
                // or a paper: the user is told before they are replaced.
                var held = session?.Predictions;
                if (held?.Values.Any(call => ClassifierMethods.WhyOtherwise(call) != null) == true)
                {
                    LoadingOverlay.Hide();
                    var answer = MessageBox.Show(
                        $"The project holds {held.Values.Count(call => call.TopCellType != null)} cell type calls. {ClassifierMethods.MadeOtherwiseSentence(held.Values)}.\n\n" +
                        "Reclassifying calculates a new set. The present calls are kept in the project: " +
                        "Utils, Earlier Cell Type Calls compares them with the new ones and brings them back.\n\nReclassify all cells now?",
                        "Reclassify All Cells", MessageBoxButton.YesNo, MessageBoxImage.Question);
                    if (answer != MessageBoxResult.Yes || !IsCurrent(session))
                        return;
                    LoadingOverlay.Show();
                }
                var earlierCalls = new EarlierCallsService(_projectReferenceDatabasePath);
                int keptBefore = (await earlierCalls.ListAsync()).Count;

                // Get key markers only if applying them, and get excluded cell types
                var keyMarkers = applyMarkers ? classification.KeyMarkers : null;
                var excludedCellTypes = classification.ExcludedCellTypes;

                var predictions = await ReclassifyAllRunsAsync(e.ClassificationMethod, keyMarkers, excludedCellTypes,
                    classification.PriorWeights, new LoadingOverlayProgressReporter(LoadingOverlay));
                if (!IsCurrent(session))
                {
                    // The project was replaced while its cells were classified; the new one has its own state, the wait
                    // screen included.
                    return;
                }
                if (predictions == null)
                {
                    LoadingOverlay.Hide();
                    MessageBox.Show("No import data found.", "Error", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }

                LoadingOverlay.Hide();
                await UpdatePipelineStatusAsync();

                // Show summary
                // Distinct marker genes (a gene marking two cell types is still one marker)
                int totalMarkers = keyMarkers?.Values.SelectMany(m => m)
                                       .Distinct(StringComparer.OrdinalIgnoreCase).Count() ?? 0;
                int excludedCount = excludedCellTypes?.Count ?? 0;
                string excludedNote = excludedCount > 0 ? $"\n{CountText.Of(excludedCount, "cell type")} excluded." : "";
                string message = applyMarkers
                    ? $"Reclassification complete!\n\n{predictions.Count} cells reclassified using {CountText.Of(totalMarkers, "key marker")}.{excludedNote}"
                    : $"Baseline reclassification complete!\n\n{predictions.Count} cells reclassified without key marker adjustments.{excludedNote}";
                

                var kept = await earlierCalls.ListAsync();
                if (kept.Count > keptBefore)
                    message += $"\n\n{kept[0].Difference} cell type labels changed. The earlier calls are kept (Utils, Earlier Cell Type Calls).";

                string silent = await Task.Run(() => MainControlTab.SilentChannelsNote());
                if (silent.Length > 0)
                    message += "\n\n" + silent;

                MessageBox.Show(message, "Reclassification Complete", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                // A pass overtaken by a newer one (another reference or method, or another project) publishes nothing:
                // no message, and the wait screen is left to the work that overtook it.
                if (ex is OperationCanceledException || !IsCurrent(session))
                    return;
                LoadingOverlay.Hide();
                MessageBox.Show($"Error during reclassification:\n\n{ex.Message}",
                    "Error", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        /// <summary>The Explorer's Reclassify All Cells: the project's own method, markers, weights and exclusions.</summary>
        private async void PeptideTicTab_ReclassifyAllRequested(object? sender, EventArgs e) =>
            await ReclassifyFromBrowserAsync(new ReclassifyRequestedEventArgs { ApplyKeyMarkers = true, ClassificationMethod = await ProjectClassificationMethodAsync() });

        /// <summary>
        /// Utils, Earlier Cell Type Calls: the sets of calls later classifications replaced, to compare with the present
        /// ones, to bring back or to delete.
        /// </summary>
        private async void EarlierCalls_Click(object sender, RoutedEventArgs e)
        {
            if (_session is not { } session || RefuseWhileProjectChangeHeld("show the earlier calls"))
                return;
            try
            {
                var dialog = new EarlierCallsDialog(new EarlierCallsService(session.ReferenceDatabasePath)) { Owner = this };
                await dialog.LoadAsync();
                dialog.ShowDialog();
                if (dialog.Restored)
                    await ShowRestoredCallsAsync(session);
            }
            catch (Exception ex)
            {
                MessageBox.Show($"The earlier cell type calls could not be read:\n\n{ex.Message}", "Earlier Cell Type Calls",
                    MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        /// <summary>Shows the calls the project holds after an earlier set was put back.</summary>
        private async Task ShowRestoredCallsAsync(ProjectSession session)
        {
            if (!IsCurrent(session))
                return;
            MainControlTab.ClearCellTypePredictions();
            // What the user brought back is shown as it is, also after a change of the data in this session.
            session.ReclassifyPending = false;
            session.MarkerLabelsStale = false;
            await RequestClassificationAsync(session, new SilentProgressReporter(), selectCellTypeMode: false, showNoLabels: true, storedOnly: true);
            await UpdatePipelineStatusAsync();
        }

        /// <summary>
        /// Classifies every loaded run again with <paramref name="method"/>, stores the result and hands it to the
        /// Explorer. Returns the predictions, or null when there is no data or no import to store them under. Shows no
        /// message: the caller tells the user.
        /// </summary>
        private async Task<Dictionary<string, CellTypePredictionResult>?> ReclassifyAllRunsAsync(
            string? method,
            Dictionary<string, HashSet<string>>? keyMarkers,
            HashSet<string>? excludedCellTypes,
            Dictionary<string, double>? priorWeights,
            IProgressReporter progress)
        {
            var session = _session;
            var proteomicsData = ClassificationData;
            if (session == null || proteomicsData == null)
                return null;

            // Every step is checked against the project it started for: another one may be opened during a wait, and
            // nothing of this project is written into it.
            int? importId = await session.Parquet.GetMostRecentImportIdAsync();
            if (!importId.HasValue || !IsCurrent(session))
                return null;

            // Persist the selected classifier method to the SAME database the manager reads it from, so its
            // recompute below uses the chosen method. A reclassify that names none keeps the project's own.
            method ??= await ProjectClassificationMethod.ResolveAsync(session.ReferenceDatabasePath);
            if (!IsCurrent(session))
                return null;
            var settings = new ProjectDatabaseService(session.ReferenceDatabasePath);
            string? previousMethod = await settings.GetSettingAsync(ProjectClassificationMethod.Setting, null);
            await settings.SetSettingAsync(ProjectClassificationMethod.Setting, method);
            if (!IsCurrent(session))
                return null;

            // The key markers' strengths and directions, from the same settings the caller read the key markers from.
            var markerOptions = keyMarkers == null ? null
                : (await ClassificationSettingsStore.CurrentAsync(session.ReferenceDatabasePath, ProjectBrowserDialog?.OmicBrowser)).MarkerOptions;
            Dictionary<string, CellTypePredictionResult> predictions;
            try
            {
                predictions = await MainControlTab.GetCellTypePredictionsAsync(
                    proteomicsData,
                    session.ReferenceDatabasePath,
                    importId.Value,
                    progress,
                    keyMarkers,
                    forceRecompute: true,
                    excludedCellTypes,
                    priorWeights,
                    markerOptions);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // A pass that failed or was refused stored nothing: the project's method goes back to the one its stored
                // labels were made with, unless something else has set it since.
                if (IsCurrent(session) && string.Equals(await settings.GetSettingAsync(ProjectClassificationMethod.Setting, null), method, StringComparison.Ordinal))
                    await settings.SetSettingAsync(ProjectClassificationMethod.Setting, previousMethod ?? "");
                throw;
            }

            // Made from the data as it is now: the mark an earlier change of the data left is settled, unless the data
            // changed again meanwhile.
            if (predictions.Count > 0 && IsCurrent(session) && ReferenceEquals(proteomicsData, ClassificationData)
                && await ReclassifyPendingAsync())
                await SetReclassifyPendingAsync(false);

            await ShowPredictionsAsync(session, predictions, MainControlTab.GetCellTypeColorMap());
            return predictions;
        }

        private async void ClearCellTypeClassifications_Click(object sender, RoutedEventArgs e)
        {
            var result = MessageBox.Show(
                "This will clear the active cell type classifications and keep them under Utils, Earlier Cell Type Calls.\n\n" +
                (MainControlTab.IsTranscriptomicDatabaseLoaded()
                    ? "With a reference profile loaded, the cells are classified again when you choose Cell Type in the " +
                      "Explorer's Color by list or press Reclassify All Cells."
                    : "No reference profile is loaded, so they come back only when you run the marker classification " +
                      "again in the Project Browser, or import a reference.") +
                "\n\nContinue?",
                "Clear Classifications",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);

            if (result != MessageBoxResult.Yes)
                return;

            try
            {
                string? message = await ClearCellTypeClassificationsAsync();
                if (message == null)
                {
                    MessageBox.Show("No data imported.", "Error", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }

                MessageBox.Show(message, "Clear Classifications", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {

                MessageBox.Show($"Error clearing classifications:\n\n{ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        /// <summary>
        /// Deletes the stored cell-type labels and every in-memory copy of them. Returns the text the user is shown
        /// afterwards, or null when the project has no import.
        /// </summary>
        private async Task<string?> ClearCellTypeClassificationsAsync()
        {
            int? importId = await _parquetService.GetMostRecentImportIdAsync();
            if (!importId.HasValue)
                return null;

            await _cellTypeService.DeleteAllCellTypeClassificationsAsync();

            // Deleting the rows is only half of it: every copy in memory goes too.
            ForgetCellTypeLabels();
            bool referenceLoaded = MainControlTab.IsTranscriptomicDatabaseLoaded();
            await UpdatePipelineStatusAsync();

            return referenceLoaded
                ? "Cell type classifications cleared.\n\n" +
                  "The cells are classified again when you choose Cell Type in the Explorer's Color by list or press " +
                  "Reclassify All Cells."
                : "Cell type classifications cleared.\n\n" +
                  "No reference profile is loaded. To classify the cells again, import one (Import > Omic Profile...) " +
                  "or run the marker classification again in the Project Browser.";
        }

        /// <summary>
        /// Forgets every cell-type label held in memory, once the stored ones are gone: the classification manager's cache
        /// and the main control's copy, the session's labels with the Explorer's and every view that reads the session
        /// (the export panel, the Project Browser). Without it the app carries on showing, and exporting, labels the
        /// project no longer holds. The Explorer keeps Cell Type choosable when a reference is loaded (choosing it
        /// classifies again) and leaves a Cell Type colouring for biological condition, or plate.
        /// </summary>
        private void ForgetCellTypeLabels()
        {
            MainControlTab.ClearCellTypePredictions();
            ShowPredictions(_session, null, null);

            // Without labels the Explorer greys out Cell Type as if no reference existed. With a reference loaded it
            // stays choosable, because choosing it is how the cells are classified again.
            PeptideTicTab.EnableCellTypeClassification(MainControlTab.IsTranscriptomicDatabaseLoaded());

            // Colouring by cell type has nothing left to show, and choosing the item that is already selected starts
            // nothing, so the Explorer moves to biological condition, or to plate when the runs carry no condition.
            if (ExplorerColourMode() == "CellType")
            {
                PeptideTicTab.RestoreViewState(null, "BioCondition");
                if (ExplorerColourMode() == "CellType")
                    PeptideTicTab.RestoreViewState(null, "Plate");
            }
        }

        // Tests only: run when a load is about to classify the project with its reference.
        private Action? _beforeLoadClassificationForTest;

        // Tests only: run once a reference import holds the window, before it writes; and answers the offer to
        // reclassify after a reference change in place of the message box.
        private Func<Task>? _beforeReferenceWriteForTest;
        private Func<bool>? _reclassifyOfferAnswerForTest;

        /// <summary>
        /// The end of every reference import (TSV, .pref, a reference built from runs), once the new reference is written
        /// to the project of <paramref name="session"/>, with the stored labels of the old one removed in that same write.
        /// Nothing happens when another project is open by now. Otherwise every copy of the old labels held in memory
        /// goes (<see cref="ForgetCellTypeLabels"/>), the new reference is loaded from that project, and when the project
        /// had labels the user is offered to classify again.
        /// </summary>
        private async Task CompleteReferenceReplacementAsync(ProjectSession session, bool hadLabels)
        {
            if (!IsCurrent(session))
                return;
            await MainControlTab.ReloadTranscriptomicReferenceAsync(session.ReferenceDatabasePath);
            ForgetCellTypeLabels();
            await OfferReclassifyAfterReferenceChangeAsync(hadLabels);
            await UpdatePipelineStatusAsync();
        }

        /// <summary>The Explorer's Color by mode, by its tag ("CellType", "BioCondition", "Plate", ...).</summary>
        private string ExplorerColourMode() =>
            (PeptideTicTab.ColorModeComboBox.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? string.Empty;

        /// <summary>
        /// After a reference import replaced the profiles, the previous cell-type labels were discarded (they were
        /// derived from a reference that no longer exists). Tell the user plainly and offer to recompute now, so
        /// the project is not left in the confusing state of "reference imported, but nothing is classified".
        /// </summary>
        private async Task OfferReclassifyAfterReferenceChangeAsync(bool clearedStaleLabels)
        {
            if (!clearedStaleLabels) return;
            if (!MainControlTab.IsTranscriptomicDatabaseLoaded()) return;

            bool reclassify = _reclassifyOfferAnswerForTest?.Invoke() ?? MessageBox.Show(
                "The previous cell-type classifications were produced by the reference you just replaced, so they are no " +
                "longer the project's calls. They are kept under Utils, Earlier Cell Type Calls.\n\n" +
                "Reclassify all cells against the new reference now?",
                "Reference Changed",
                MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes;

            if (!reclassify) return;

            try
            {
                await AutoRunCellTypeClassificationAsync();
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Could not reclassify:\n\n{ex.Message}", "Reclassify",
                    MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        /// <summary>
        /// Cross-validated benchmark of the classifier against the ground-truth biological conditions.
        /// Read-only with respect to the project: the dialog builds every fold's reference in memory and never
        /// writes the reference DB or the classifications table.
        /// </summary>
        private async void EvaluateClassifier_Click(object sender, RoutedEventArgs e) =>
            await ReportingFailuresAsync("The classifier evaluation could not be started.", EvaluateClassifierAsync);

        private async Task EvaluateClassifierAsync()
        {
            var (data, datasetName) = await EvaluationInputAsync();
            if (data == null || data.RawFileNames == null || data.RawFileNames.Count == 0)
            {
                MessageBox.Show(
                    "Load a project with imported data first: the benchmark runs on the data currently loaded.",
                    "Evaluate Classifier", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            // Preselect the classifier THIS PROJECT actually uses. Without this the dialog opened on whatever the
            // checkbox happened to default to, so a project set to Standard was benchmarked as QScore (or vice versa)
            // and the report was branded with the method that was never used to classify it.
            string method = await ProjectClassificationMethodAsync();

            var dialog = new ClassifierEvaluationDialog(data, datasetName)
            {
                Owner = this,
                ProjectSearchEngines = await SearchEngines.DescribeForExportAsync(_hasOpenProject ? _currentProjectPath : null),
            };
            dialog.PreselectScorer(method);
            dialog.SetRunPlates(_dataFilterService?.RawFileToPlateId, _dataFilterService?.PlateIdToName);
            var removal = MainControlTab.BackgroundRemoval;
            if (removal != null)
                dialog.UntickConditions(removal.Plan.Settings.Conditions);
            dialog.ShowDialog();
        }

        /// <summary>
        /// The classifier this project uses, resolved as the classifier resolves it (ProjectClassificationMethod); the
        /// default method when no project is open or it cannot be read.
        /// </summary>
        private async Task<string> ProjectClassificationMethodAsync()
        {
            try
            {
                if (!string.IsNullOrEmpty(_projectReferenceDatabasePath))
                    return await ProjectClassificationMethod.ResolveAsync(_projectReferenceDatabasePath);
            }
            catch { /* unreadable: the default below */ }
            return ProjectClassificationMethod.Default;
        }

        /// <summary>
        /// The cells the classifier benchmark and the confidence map run on, and the name their reports carry, with every
        /// protein group of the analysis data. The cells are those the filters keep (plates, protein-group range,
        /// contaminant ratio, runs excluded by hand), as in the Explorer's embedding, so the analysis data is cut to those
        /// runs. The main tab's own copy ignored every filter but the plates, so moving a cutoff did not change either.
        /// What they classify is <see cref="EvaluationInputAsync"/>: these cells without the contaminants.
        /// </summary>
        private (ProteomicsData? Data, string? DatasetName) EvaluationCohort()
        {
            var filtered = _dataFilterService?.FilteredData;
            var analysis = MainControlTab?.AnalysisData ?? MainControlTab?.LoadedData;
            if (filtered == null || analysis == null)
                return (null, null);

            var data = _dataFilterService!.SubsetRuns(analysis, filtered.RawFileNames);
            return (data, EvaluationCohortName());
        }

        /// <summary>
        /// The name the benchmark and the confidence map reports carry: the project, the cells the filters keep and the
        /// negative controls that cleaned them.
        /// </summary>
        private string EvaluationCohortName()
        {
            string name = $"{_currentProjectName}, {_dataFilterService?.DescribeCohort()}";
            string note = MainControlTab?.BackgroundRemoval?.ShortNote() ?? string.Empty;
            if (note.Length > 0)
                name += $", {note}";
            return name;
        }

        /// <summary>
        /// The input the classifier benchmark and the confidence map classify, and the name their reports carry: the cells
        /// of <see cref="EvaluationCohort"/> without the protein groups the project marks as contaminants, the input live
        /// classification reads too, so every classifier reads one input. Null data when no data is loaded. The cells and
        /// the name are taken together, before the contaminants are read, so the name describes those cells.
        /// </summary>
        private async Task<(ProteomicsData? Data, string? DatasetName)> EvaluationInputAsync()
        {
            var (data, name) = EvaluationCohort();
            if (data == null || string.IsNullOrEmpty(_projectReferenceDatabasePath)) return (data, name);
            var contaminants = await new CellTypeClassificationService(_projectReferenceDatabasePath).GetAppliedContaminantsAsync();
            return (CellTypeClassificationManager.WithoutProteinGroups(data, contaminants), name);
        }

        /// <summary>
        /// The confidence map of the cells the classifier benchmark runs on (<see cref="EvaluationInputAsync"/>), scored with
        /// the project's classifier and classification settings, and the name its report carries; null when no data is
        /// loaded. The map once took the main tab's copy, which ignored every filter but the plates, so runs below the
        /// protein cutoff, above the contaminant ratio or excluded by hand built its reference.
        /// </summary>
        private async Task<(Services.ConfidenceMapBuilder.Result Result, string? DatasetName)?> BuildConfidenceMapAsync()
        {
            var (data, datasetName) = await EvaluationInputAsync();
            if (data == null || data.RawFileNames == null || data.RawFileNames.Count == 0)
                return null;

            // The method the classifier uses, so the figure matches what the app actually classifies with.
            string method = await ProjectClassificationMethodAsync();

            // Score with the same key markers / excluded types / priors the live classifier uses, so the map's
            // predicted labels and held-out ticks agree with the app rather than showing an unaided classifier.
            var classification = await ClassificationSettingsStore.CurrentAsync(_projectReferenceDatabasePath, ProjectBrowserDialog?.OmicBrowser);
            var keyMarkers = classification.MarkersToApply;
            var excludedCellTypes = classification.ExcludedCellTypes;
            var priorWeights = classification.PriorWeights;

            var result = await System.Threading.Tasks.Task.Run(() =>
                Services.ConfidenceMapBuilder.Compute(data, method, null, keyMarkers, excludedCellTypes, priorWeights, classification.MarkerOptions));
            return (result, datasetName);
        }

        /// <summary>
        /// Generates the Classification Confidence figure (Mode B) for the loaded dataset using the project's
        /// selected classifier, writes a self-contained HTML report + a standalone SVG, and opens the report.
        /// Read-only: builds references in memory, persists nothing.
        /// </summary>
        private async void ConfidenceMap_Click(object sender, RoutedEventArgs e) => await SaveConfidenceMapAsync();

        /// <summary>What Classification Confidence Map does, to its end. The figure names the project it was computed from.</summary>
        private async Task SaveConfidenceMapAsync()
        {
            // The menu bar is off until it ends: a project opened meanwhile gave the figure its search engines.
            BeginBusy();
            string? projectPath = _hasOpenProject ? _currentProjectPath : null;
            try
            {
                System.Windows.Input.Mouse.OverrideCursor = System.Windows.Input.Cursors.Wait;
                LoadingOverlay.SetMessage("Building confidence map…");
                LoadingOverlay.SetProgress("Scoring cells and running held-out validation…");
                LoadingOverlay.Show();

                var map = await BuildConfidenceMapAsync();

                LoadingOverlay.Hide();
                System.Windows.Input.Mouse.OverrideCursor = null;

                if (map == null)
                {
                    MessageBox.Show("Load a project with imported data first.", "Classification Confidence Map",
                        MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
                var result = map.Value.Result;

                var dlg = new Microsoft.Win32.SaveFileDialog
                {
                    Filter = "HTML figure (*.html)|*.html",
                    FileName = "classification_confidence.html",
                    Title = "Save classification confidence figure"
                };
                if (!FilePicker.Show(dlg)) return;
                string svgPath = System.IO.Path.ChangeExtension(dlg.FileName, ".svg");
                if (!SecondFile.MayWrite(svgPath)) return;

                // The name carries the cohort and the negative controls, as the benchmark report's does.
                string html = Services.ConfidenceMapBuilder.BuildHtml(result, map.Value.DatasetName,
                    await SearchEngines.DescribeForExportAsync(projectPath));
                System.IO.File.WriteAllText(dlg.FileName, html, System.Text.Encoding.UTF8);

                // Sibling standalone SVG of the heatmap for vector editing / PNG conversion.
                System.IO.File.WriteAllText(svgPath, Services.ConfidenceMapBuilder.HeatmapStandaloneSvg(result), System.Text.Encoding.UTF8);

                LoadingOverlay.Hide();
                System.Windows.Input.Mouse.OverrideCursor = null;
                MessageBox.Show($"The confidence map was saved as:\n{dlg.FileName}\n\nIts heatmap, as a vector image to edit, as:\n{svgPath}",
                    "Classification Confidence Map", MessageBoxButton.OK, MessageBoxImage.Information);
                AppShell.Open(dlg.FileName);
            }
            catch (Exception ex)
            {
                System.Windows.Input.Mouse.OverrideCursor = null;
                MessageBox.Show("Could not build the confidence map:" + Environment.NewLine + Environment.NewLine + ex.Message,
                    "Classification Confidence Map", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally
            {
                LoadingOverlay.Hide();
                System.Windows.Input.Mouse.OverrideCursor = null;
                EndBusy();
            }
        }
    }
}
