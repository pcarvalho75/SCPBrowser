using SCPBrowser.Models;
using SCPBrowser.Services;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;

namespace SCPBrowser
{
    /// <summary>
    /// The load of an open project's data: its import files found and read, every view filled from them, and the reloads.
    /// </summary>
    public partial class MainWindow
    {
        // The work DataLoaded starts. LoadDataFromProject raises the event without awaiting its handler, so a caller that
        // hid the wait screen when LoadDataFromProject returned left the slowest part of a load (filters, Explorer,
        // annotations, cell-type classification, restored view) running behind a window that looked ready, with
        // options such as Color by Cell Type still locked. Callers await this through LoadProjectDataAsync.
        private Task _postLoadWork = Task.CompletedTask;

        /// <summary>
        /// Loads the given data files and waits for everything the load triggers, under the wait screen. The caller hides
        /// the overlay afterwards. <paramref name="missingFiles"/> is how many files of the project's imports were not found.
        /// </summary>
        private async Task<DataLoadResult> LoadProjectDataAsync(List<string> paths, int missingFiles = 0)
        {
            var result = await RunProjectLoadAsync(() => MainControlTab.LoadDataFromProject(paths, _projectReferenceDatabasePath, missingFiles));
            if (result.Outcome == DataLoadOutcome.Loaded)
                ReportRunsNotInTheirFiles(MainControlTab.RunsNotInTheirFiles);
            return result;
        }

        /// <summary>
        /// What every view holds when a load of the open project found no data or failed: no run anywhere. The analysis
        /// data, the filter service's stages, the labels (the session's and the Explorer's), the Explorer with its
        /// coverage panel, the Protein Matrix, the export panel and the BioTessera map's proteins are emptied together,
        /// so none keeps the data of an earlier load. The views that follow the session are let go first: emptying the
        /// filter service tells the session its data changed. The project stays open with its settings, exclusions and
        /// plates; the next load fills every view again. The Project Browser stays open and follows the session: it lists
        /// the runs the project registers, so that an import or condition whose file cannot be read can be deleted or
        /// replaced from it, and its plots read the loaded data, which is now none.
        /// </summary>
        private void ShowNoProjectData()
        {
            ProteinMatrixTab.ResetForProjectSwitch();
            ExportPLPControl.ResetForProjectSwitch();
            PeptideTicTab.ProteinCoveragePanel.ResetForProjectSwitch();
            MainControlTab.ClearLoadedData();
            if (_session != null)
                ShowPredictions(_session, null, null);
            _dataFilterService?.ClearData();
            PeptideTicTab.UpdateChart(null);
            PeptideTicTab.ShowBioTesseraModuleScores(null, null);
            ClearBioTesseraMap();
            _bioTesseraNeedsUpdate = true;
        }

        /// <summary>Raises the error of a load that failed, for the caller to show; a load that ended any other way passes.</summary>
        private static void ThrowIfLoadFailed(DataLoadResult load)
        {
            if (load.Outcome == DataLoadOutcome.Failed)
                throw new InvalidOperationException($"The data files could not be read: {load.Error}");
        }

        // A load, or a rebuild of the analyses from the loaded data, and everything its DataLoaded triggers. A load that
        // found no data or failed leaves no view holding a run (ShowNoProjectData); its outcome is returned to the caller.
        private async Task<DataLoadResult> RunProjectLoadAsync(Func<Task<DataLoadResult>> load)
        {
            _postLoadWork = Task.CompletedTask;
            BeginBusy();
            IsLoadingProjectData = true;
            // Held for the whole load: steps inside it (the saved protein-cutoff filter fires from its debounce
            // timer mid-load) show and hide the screen for their own work, and a hide uncovered the window for most
            // of the load (one large project: from 3.7 s to 16.9 s of an 18.6 s open).
            LoadingOverlay.BeginHold();
            // A load, or a rebuild of the analyses from the loaded data, with everything its DataLoaded starts.
            using var perf = PerfLog.Stage("load");
            try
            {
                var result = await load();
                if (result.Outcome == DataLoadOutcome.Loaded)
                    await _postLoadWork;
                else
                {
                    ShowNoProjectData();
                    // As a load with data does: the protein cutoffs restored at open go to the filter service now, and a
                    // debounced re-apply of them is not left to fire later.
                    if (_dataFilterService != null)
                        await TakePendingProteinCutoffsAsync();
                }
                perf.Detail = $"runs={MainControlTab.LoadedData?.RawFileNames.Count ?? 0} "
                            + $"filtered={_dataFilterService?.FilteredData?.RawFileNames.Count ?? 0} outcome={result.Outcome}";
                return result;
            }
            finally
            {
                LoadingOverlay.EndHold();
                IsLoadingProjectData = false;
                EndBusy();
            }
        }

        private async void MainControlTab_DataLoaded(object sender, EventArgs e)
        {
            var work = PrepareViewsAfterLoadAsync();
            _postLoadWork = work;
            await work;
        }

        private async Task PrepareViewsAfterLoadAsync()
        {
            // MainControl hides the wait screen once the files are read; these steps are the larger part of a load.
            LoadingOverlay.SetProgress("Applying filters...");
            LoadingOverlay.Show();

            try
            {
                // The view, colour mode and contaminant cutoff saved with the project are read first, before any step
                // below touches the Explorer: a change of either list writes it back to the project, so a later read
                // could find what a step of this load selected (Cell Type, after classifying) instead of what the user
                // saved.
                var saved = await ReadSavedExplorerStateAsync();

                // Every Explorer view says when negative controls changed the data it shows.
                var removal = MainControlTab.BackgroundRemoval;
                PeptideTicTab.NegativeControlTag = removal?.HeaderTag() ?? string.Empty;

                // Store original data in filter service: the object the load built (a filter pass started during the
                // load would already have replaced GetCurrentData with its plate-filtered copy of the previous data).
                var originalData = MainControlTab.AnalysisData ?? MainControlTab.LoadedData;
                _dataFilterService.SetOriginalData(originalData);
                _dataFilterService.InvalidatePlateMappingCache();
                await _dataFilterService.LoadPlateMappingAsync(_parquetService, _plateService);
                _dataFilterService.SelectedPlateIds = PlateFilterControl.GetSelectedPlateIds();

                // One filter pass per load: every setting it depends on is in place before it runs. The cutoffs are
                // set on the filter service directly, the contaminants and their ratios are known, and the views that
                // draw from its event have their database.
                await TakePendingProteinCutoffsAsync();
                if (saved.ContaminantCutoff is double contaminantCutoff)
                    _dataFilterService.ContaminantRatioCutoff = contaminantCutoff;
                // The Explorer's embedding settings and confidence thresholds are in place before anything is drawn or
                // classified with them.
                await PeptideTicTab.SetDatabaseService(_projectDatabaseService);

                // Load protein annotations (and the contaminants marked in the project) before the pass and the matrix.
                LoadingOverlay.SetProgress("Loading protein annotations...");
                await ProteinMatrixTab.LoadProteinAnnotationsAsync(_currentProjectPath);
                SetContaminantRatios(originalData);

                LoadingOverlay.SetProgress("Applying filters...");
                await _dataFilterService.ApplyFiltersAsync(_parquetService);

                // When MainControlTab finishes loading, populate other tabs with the same data. The pass's event has
                // already given the Explorer this data; this call also clears a selection left from before the load.
                LoadingOverlay.SetProgress("Building the Explorer...");
                PeptideTicTab.SetContaminantRatioExcludedRuns(_dataFilterService.ContaminantRatioExcludedRuns);
                PeptideTicTab.SetExcludedRuns(_dataFilterService.StoredExclusions);
                PeptideTicTab.UpdateChart(_dataFilterService.ProteinCutoffFilteredData ?? _dataFilterService.FilteredData);

                // Load raw file ID mapping for exclusion tracking
                var rawFileIdMapping = await _parquetService.GetRawFileNameToIdMappingAsync();
                PeptideTicTab.SetRawFileIdMapping(rawFileIdMapping);

                // Pass plate mapping for batch effect correction
                PeptideTicTab.SetPlateMapping(_dataFilterService.RawFileToPlateId, _dataFilterService.PlateIdToName);


                // Initialize protein coverage panel
                LoadingOverlay.SetProgress("Preparing protein coverage...");
                await InitializeProteinCoverageAsync();

                // Subscribe to contaminant changes (unsubscribe first to avoid duplicates)
                ProteinMatrixTab.ContaminantsUpdated -= ProteinMatrixTab_ContaminantsUpdated;
                ProteinMatrixTab.ContaminantsUpdated += ProteinMatrixTab_ContaminantsUpdated;

                // Enable cell type classification if transcriptomic database is loaded
                bool cellTypeAvailable = MainControlTab.IsTranscriptomicDatabaseLoaded();
                PeptideTicTab.EnableCellTypeClassification(cellTypeAvailable);

                // Of the project's runs, not of those the plate bar leaves: with every plate unticked the colouring stays offered.
                PeptideTicTab.EnableBioConditionClassification(originalData?.BiologicalConditionPerFile.Count > 0);



                // The labels the project holds are shown as they are, those of the marker panels whether or not a reference
                // is loaded. An open or a reload computes and writes none: the header says when a pass would make them
                // otherwise now, and how many cells have none. Only a change the user made since is followed by a pass
                // here: an import (the new runs), the negative controls. The
                // Explorer is not turned to Cell Type here: that choice writes the view and colour on screen to the
                // project, and the saved ones are not on yet. The restore below turns it to Cell Type when the project
                // saved no colour mode.
                bool replaceAfterBackgroundChange = _session?.ReclassifyAfterBackgroundChange == true;
                if (await StoredLabelsAreMarkerLabelsAsync())
                {
                    LoadingOverlay.SetProgress("Loading marker classes...");
                    await ShowStoredMarkerLabelsAsync(selectCellTypeMode: false, refresh: replaceAfterBackgroundChange);
                }
                else
                {
                    LoadingOverlay.SetProgress("Reading cell types...");
                    if (cellTypeAvailable)
                        _beforeLoadClassificationForTest?.Invoke();
                    bool storedOnly = !cellTypeAvailable || !replaceAfterBackgroundChange && _session?.ClassifyNewRuns != true;
                    await AutoRunCellTypeClassificationAsync(selectCellTypeMode: false, storedOnly: storedOnly,
                        replaceStored: replaceAfterBackgroundChange);
                }

                // Restore checkbox states from database
                LoadingOverlay.SetProgress("Restoring the saved view...");
                await RestoreCheckedStatesAsync(saved);

                // The Protein Matrix is filled after the restore: its condition headers take the Explorer's condition
                // colours, which the restore has just put back, and it keeps them until it is filled again.
                ProteinMatrixTab.FollowSession(_session, () => (ProteinMatrixData(), _dataFilterService.HvpResults));
                // The views that hold a copy of the data follow the session too: rebuilt now if open, otherwise when shown.
                ExportPLPControl.FollowSession(_session, ReadExportPanelContentAsync);
                ProjectBrowserDialog.FollowSession(_session);
                PeptideTicTab.ProteinCoveragePanel.FollowSession(_session);

                // BioTessera renders only when this flag is set, and until now only an Explorer selection change
                // set it - so going straight to the BioTessera tab after a load gave a permanently blank panel.
                _bioTesseraNeedsUpdate = true;

                // The steps above redraw the Explorer without waiting for it (PCA/UMAP run in the background); the
                // project is not ready until the last redraw has finished.
                LoadingOverlay.SetProgress("Drawing the Explorer...");
                await PeptideTicTab.WhenChartIdleAsync();

                // Views that hold their own copy are rebuilt from the new data when they are on screen (after the
                // negative controls were re-applied, for example): a BioTessera map here; the export panel follows the
                // session (above), so it never exports the earlier data under a settings file describing the new removal.
                if (MainTabControl.SelectedIndex == 3)
                {
                    _bioTesseraNeedsUpdate = false;
                    LoadingOverlay.SetProgress("Updating BioTessera...");
                    await UpdateBioTesseraTabAsync();
                }
                await UpdatePipelineStatusAsync();
            }
            catch (Exception ex)
            {
                // Not under the wait screen: the user has to read and dismiss this.
                LoadingOverlay.Hide();
                MessageBox.Show($"Error loading data:\n\n{ex.Message}", "Error",
                    MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        /// <summary>The Explorer state saved with the project (each part null when none is saved).</summary>
        private async Task<SavedExplorerState> ReadSavedExplorerStateAsync()
        {
            if (_projectDatabaseService == null) return new SavedExplorerState(null, null, null);
            string? cutoff = await _projectDatabaseService.GetSettingAsync("ContaminantRatioCutoff");
            return new SavedExplorerState(
                await _projectDatabaseService.GetSettingAsync("ViewMode"),
                await _projectDatabaseService.GetSettingAsync("ColorMode"),
                double.TryParse(cutoff, System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out double value) ? value : null);
        }

        /// <summary>What the project saved about the Explorer: its view, its colour mode and the contaminant cutoff.</summary>
        private sealed record SavedExplorerState(string? View, string? Color, double? ContaminantCutoff);

        /// <summary>
        /// Restores the Explorer's legend, colours, contaminant cutoff, view and colour mode, the last three from
        /// <paramref name="saved"/>, read at the start of the load. The legend, "Hide Grey Dots", the colour mode and the
        /// view together decide which cells an embedding is built from, so they go on together, after the cells are
        /// classified: a PCA or UMAP view is then computed once, from the saved cohort. A project that saved no colour
        /// mode is shown in Cell Type when its cells have classes, without writing that choice to the project.
        /// </summary>
        private async Task RestoreCheckedStatesAsync(SavedExplorerState saved)
        {
            if (_projectDatabaseService == null) return;

            var cellTypeColors = await _projectDatabaseService.GetSettingAsync("CellTypeColors");
            var bioConditionColors = await _projectDatabaseService.GetSettingAsync("BioConditionColors");
            var plateColors = await _projectDatabaseService.GetSettingAsync("PlateColors");

            // The Explorer reads its own legend state: the unticked values, escaped (older projects: the ticked lists).
            await PeptideTicTab.RestoreLegendStateAsync(_projectDatabaseService);

            // "Hide Grey Dots" is restored with the checked sets, not separately: the two together decide which
            // cells the embedding is built from, so reopening a project with one restored and the other not would
            // show a different cohort than the user left.
            var hideGrey = await _projectDatabaseService.GetSettingAsync("HideGreyDots");
            if (!string.IsNullOrEmpty(hideGrey) && bool.TryParse(hideGrey, out bool hideGreyValue))
                PeptideTicTab.RestoreHideGreyDots(hideGreyValue);

            // The colours go on before the view and colour mode, so that whatever those draw is drawn in them.
            if (cellTypeColors != null || bioConditionColors != null || plateColors != null)
            {
                PeptideTicTab.RestoreColorMaps(cellTypeColors, bioConditionColors, plateColors);

                // Also restore plate colors to PlateFilterControl (button rectangles)
                if (!string.IsNullOrEmpty(plateColors))
                {
                    var plateColorMap = ColorMapper.ParseSavedColors(plateColors);
                    if (plateColorMap.Count > 0)
                    {
                        PlateFilterControl.RestorePlateColors(plateColorMap);

                        // Re-push updated colors to all consumers
                        PeptideTicTab.SetPlateColorMap(PlateFilterControl.GetPlateColorMap());
                        MainControlTab.SetPlateColorMap(PlateFilterControl.GetPlateColorMapById());
                        RedrawProteinGroupsCharts();   // drawn by the load's filter pass in the default colours
                    }
                }
            }

            // The cutoff is already in force in the filter service (the load set it before its pass); the slider only
            // shows it.
            if (saved.ContaminantCutoff is double cutoffValue)
                PeptideTicTab.RestoreContaminantCutoff(cutoffValue);

            // The view mode and Color-by mode decide what the Explorer is actually showing. Restoring the
            // dimensionality-reduction settings without them meant a project saved on a UMAP reopened on the
            // Peptides-vs-TIC scatter, looking nothing like the analysis that was saved.
            // With no colour mode saved, Cell Type; it is taken only when its item is enabled (the cells have classes).
            // Without labels the cells are coloured by condition instead; the saved choice stays saved.
            string colour = string.IsNullOrEmpty(saved.Color) ? "CellType" : saved.Color;
            PeptideTicTab.RestoreViewState(saved.View, colour == "CellType" && _session?.Predictions is not { Count: > 0 } ? "BioCondition" : colour);

            // One redraw at the end, with the legend, colours, view and colour mode all in place: when the view and
            // colour mode did not change, nothing else would draw the restored colours.
            PeptideTicTab.RefreshAfterRestore();
        }

        /// <summary>
        /// Resolves the import filenames recorded in the project database to paths under the project's
        /// imports folder, and reports which of them are not on disk. Only the pure filename component is
        /// used so a stored absolute path or ".." segment cannot escape the imports folder.
        /// </summary>
        private async Task<(List<string> Paths, List<string> Missing)> ResolveImportPathsAsync(
            List<string> importedFileNames, string projectDirectory)
        {
            var paths = new List<string>();
            var missing = new List<string>();

            if (importedFileNames == null)
                return (paths, missing);

            foreach (var fileName in importedFileNames)
            {
                string safeName = Path.GetFileName(fileName ?? string.Empty);
                if (string.IsNullOrEmpty(safeName))
                {
                    System.Diagnostics.Debug.WriteLine($"[ResolveImportPaths] Invalid imported filename: '{fileName}'");
                    missing.Add(string.IsNullOrWhiteSpace(fileName) ? "(blank filename in database)" : fileName);
                    continue;
                }

                string importPath = Path.Combine(projectDirectory, "imports", safeName);
                if (await _importFileExistsAsync(importPath))
                    paths.Add(importPath);
                else
                    missing.Add(safeName);
            }

            return (paths, missing);
        }

        // A test can hold a file lookup while the window opens another project.
        private Func<string, Task<bool>> _importFileExistsAsync = path => Task.Run(() => File.Exists(path));

        /// <summary>
        /// The one way every route that reads the project's imports finds them: the project open, the reload, the refresh
        /// after an import, and the coverage panel. It resolves the imports the database lists (<paramref name="recorded"/>
        /// when the caller has already read them) to files under the project's imports folder and, unless
        /// <paramref name="report"/> is false, reports those not on disk (<see cref="ReportMissingImports"/>), with the
        /// wait screen taken down while the user answers and put back under <paramref name="overlayTitle"/>.
        /// Returns the files found and how many the project lists.
        /// </summary>
        private async Task<(List<string> Paths, int Expected)> ResolveAndReportImportsAsync(string overlayTitle,
            List<string>? recorded = null, bool report = true, bool clearNoteIfNoImports = true)
        {
            recorded ??= await _parquetService.GetAllImportedParquetFilesAsync();
            int expected = recorded?.Count ?? 0;
            if (expected == 0)
            {
                if (report && clearNoteIfNoImports)
                    ReportMissingImports(null, 0, 0);
                return (new List<string>(), 0);
            }

            var resolved = await ResolveImportPathsAsync(recorded, Path.GetDirectoryName(_currentProjectPath));
            if (report)
            {
                // Don't leave the wait screen up underneath a modal the user has to answer.
                if (resolved.Missing.Count > 0)
                    LoadingOverlay.Hide();
                ReportMissingImports(resolved.Missing, expected, resolved.Paths.Count);
                if (resolved.Missing.Count > 0)
                {
                    LoadingOverlay.SetMessage(overlayTitle);
                    LoadingOverlay.Show();
                }
            }
            return (resolved.Paths, expected);
        }

        /// <summary>
        /// Records, and tells the user about, imports the database lists but that are not on disk.
        /// Everything downstream - run counts, protein counts, PCA, HVP, classification, exports - is computed
        /// on whatever survived, so a silently shortened list presents a subset as the complete project.
        /// The message names the files and the folder: "please re-import" on its own sends the user to import
        /// files that are already registered, which renames and duplicates them into a worse state.
        /// </summary>
        private void ReportMissingImports(List<string> missing, int expectedCount, int loadedCount)
        {
            _missingImports = missing?.ToList() ?? new List<string>();
            _partialDataNote = (missing != null && missing.Count > 0)
                ? $"PARTIAL DATA ({loadedCount} of {expectedCount} imports)"
                : null;
            UpdateWindowTitle();

            if (missing == null || missing.Count == 0)
                return;

            string importsFolder = Path.Combine(
                Path.GetDirectoryName(_currentProjectPath) ?? string.Empty, "imports");

            const int maxListed = 15;
            string list = string.Join(Environment.NewLine, missing.Take(maxListed).Select(m => "    " + m));
            if (missing.Count > maxListed)
                list += Environment.NewLine + $"    ... and {missing.Count - maxListed} more";

            string headline = loadedCount > 0
                ? $"{missing.Count} of the {expectedCount} imports recorded in this project were not found on disk, " +
                  $"so only {loadedCount} were loaded.\n\n" +
                  $"EVERY count, figure and export from here on reflects those {loadedCount} imports only."
                : $"None of the {expectedCount} imports recorded in this project were found on disk, " +
                  "so no data could be loaded.";

            var answer = MessageBox.Show(
                headline + "\n\nExpected in:\n" + importsFolder + "\n\nMissing:\n" + list +
                "\n\nA moved or renamed project folder is the usual cause; putting the files back is the fix. " +
                "Re-importing them would register a second copy.\n\nOpen the imports folder now?",
                loadedCount > 0 ? "Partial Data - Imports Missing" : "Data Files Missing",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);

            if (answer != MessageBoxResult.Yes)
                return;

            try
            {
                // The folder itself may be gone too, and Explorer throws on a path that does not exist.
                if (Directory.Exists(importsFolder))
                {
                    AppShell.Open(importsFolder);
                }
                else
                {
                    MessageBox.Show(
                        $"The imports folder does not exist either:\n\n{importsFolder}",
                        "Folder Not Found", MessageBoxButton.OK, MessageBoxImage.Warning);
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Could not open the folder:\n\n{ex.Message}", "Open Folder",
                    MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        /// <summary>
        /// Records, and tells the user about, runs the project registers that the files just read do not hold (another
        /// file of the same name took the place of theirs): no count, figure or export includes them, so the load is a
        /// partial one as it is when an import's file is missing.
        /// </summary>
        private void ReportRunsNotInTheirFiles(IReadOnlyList<RegisteredRuns.RunNotInItsFile> runs)
        {
            if (runs.Count == 0)
                return;
            string note = $"{runs.Count} registered {(runs.Count == 1 ? "run is" : "runs are")} not in the import files";
            _partialDataNote = string.IsNullOrEmpty(_partialDataNote) ? $"PARTIAL DATA ({note})" : $"{_partialDataNote}; {note}";
            UpdateWindowTitle();

            const int maxListed = 15;
            string list = string.Join(Environment.NewLine, runs.Take(maxListed).Select(r => $"    {r.Run}  (import {r.File})"));
            if (runs.Count > maxListed)
                list += Environment.NewLine + $"    ... and {runs.Count - maxListed} more";
            LoadingOverlay.Hide();   // not left up under a message the user has to answer
            MessageBox.Show(
                $"{runs.Count} {(runs.Count == 1 ? "run" : "runs")} of this project could not be loaded: the file of their import " +
                $"was read, but it does not hold them.\n\n{list}\n\n" +
                "EVERY count, figure and export from here on leaves them out. The usual cause is another file with the same name " +
                "in the project's imports folder. Putting the right file back and reloading the project brings the runs back.",
                "Partial Data - Runs Not Found",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }

        private long _coverageRequest;

        /// <summary>
        /// Initializes the protein coverage panel with FASTA path, parquet paths, and annotations.
        /// </summary>
        private async Task InitializeProteinCoverageAsync()
        {
            var session = _session;
            if (session == null)
                return;

            // A background file check can finish after another coverage request or project open.
            long request = ++_coverageRequest;
            bool StillCurrent() => request == _coverageRequest && IsCurrent(session);
            try
            {
                string fastaPath = await session.Database.GetFastaPathAsync();
                if (!StillCurrent())
                    return;

                if (string.IsNullOrEmpty(fastaPath) || !System.IO.File.Exists(fastaPath))
                {
                    // Returning silently left the panel showing "Select a protein and click Load" over an empty
                    // dropdown, with nothing anywhere naming the prerequisite. State it in the placeholder.
                    SetProteinCoveragePlaceholder(string.IsNullOrEmpty(fastaPath)
                        ? "Protein coverage needs the search database.\nUse Import ▸ Search Database (FASTA)... to load one."
                        : "The search database recorded for this project is no longer on disk:\n" + fastaPath +
                          "\nRe-import it with Import ▸ Search Database (FASTA)...");
                    return;
                }

                // A previous project (or a previous state of this one) may have left the no-FASTA notice up.
                SetProteinCoveragePlaceholder("Select a protein and click Load to view sequence coverage.");

                // Coverage uses the same path rules as the load and leaves missing-file reporting to the load.
                var (parquetPaths, _) = await ResolveAndReportImportsAsync("", report: false);
                if (!StillCurrent())
                    return;

                var fastaService = new FastaParserService(session.ProjectPath);
                var annotations = await fastaService.GetAllAnnotationsAsync();

                if (StillCurrent())
                    PeptideTicTab.InitializeProteinCoverage(fastaPath, parquetPaths, annotations, session.ProjectPath);


            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[InitializeProteinCoverageAsync] {ex}");
                if (StillCurrent())
                    SetProteinCoveragePlaceholder("Protein coverage could not be initialised:\n" + ex.Message);
            }
        }

        /// <summary>
        /// Sets the Protein Coverage tab's placeholder line. The panel exposes no API for this, and the
        /// placeholder is the only surface the user sees when the panel was never initialised.
        /// </summary>
        private void SetProteinCoveragePlaceholder(string message)
        {
            // Goes through the control's own public API rather than reaching into its XAML-generated field, so a
            // rename or an x:FieldModifier change cannot silently break it.
            PeptideTicTab?.ProteinCoveragePanel?.SetPlaceholderMessage(message);
        }

        /// <summary>
        /// Rebuilds the analyses from the loaded data after the negative controls, or the blanks that estimate their
        /// background, changed: the stored labels are marked for reclassification, the saved k-means clusters are
        /// cleared, and the analysis data and every view are rebuilt as after a load, which classifies the cells again
        /// (the marker cells too, see ShowStoredMarkerLabelsAsync). No project is opened or closed until it ends. The wait
        /// screen is hidden at the end, also when a step fails (the exception reaches the caller).
        /// </summary>
        private async Task RebuildAnalysisDataAsync()
        {
            using var hold = HoldProjectForChange();
            var session = _session;
            try
            {
                await SetReclassifyPendingAsync(true);
                if (_session != null)
                    _session.MarkerLabelsStale = true;
                MainControlTab.ClearCellTypePredictions();
                // Saved k-means clusters were found on the earlier data; in K-means mode they are made again below, once
                // the rebuilt data are on screen.
                try { await _projectDatabaseService.SaveKMeansAssignmentsAsync(new Dictionary<string, int>(), 0, string.Empty); }
                catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"[RebuildAnalysisData] k-means labels: {ex.Message}"); }
                if (session != null)
                    session.ReclassifyAfterBackgroundChange = true;
                var applied = await RunProjectLoadAsync(() => MainControlTab.ReapplyNegativeControlsAsync());
                if (applied.Outcome == DataLoadOutcome.Failed)
                    throw new InvalidOperationException(
                        $"{applied.Error}\n\nNo data is shown until the project data is reloaded (File, Reload Project Data).");
                await PeptideTicTab.ClusterAgainAsync();
                ProjectBrowserDialog.InvalidateMarkerDiagnostics();
                if (ProjectBrowserDialog.Visibility == Visibility.Visible)
                {
                    LoadingOverlay.SetProgress("Refreshing project browser...");
                    await ProjectBrowserDialog.RefreshConditionsAsync();
                }
            }
            catch
            {
                LoadingOverlay.Hide();
                throw;
            }
            finally
            {
                if (session != null)
                    session.ReclassifyAfterBackgroundChange = false;
            }
            LoadingOverlay.Hide();
            await UpdatePipelineStatusAsync();
        }

        private async void ProjectBrowserDialog_NegativeControlsApplied(object? sender, EventArgs e)
        {
            if (!_hasOpenProject) return;
            try
            {
                await RebuildAnalysisDataAsync();
            }
            catch (Exception ex)
            {
                LoadingOverlay.Hide();
                MessageBox.Show($"Applying the negative controls failed:\n\n{ex.Message}", "Negative Controls",
                    MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        /// <summary>
        /// True while a project load owns the wait screen. Steps that run inside a load and normally show and hide the
        /// screen themselves (the Explorer's PCA/UMAP, k-means) then only report progress on it: hiding it would
        /// uncover a window that is still loading.
        /// </summary>
        public bool IsLoadingProjectData { get; private set; }

        private async void ProjectBrowserDialog_ConditionDeleted(object? sender, ConditionDeletedEventArgs e) =>
            await ReloadAfterDeleteAsync("Condition was deleted");

        private async void ProjectBrowserDialog_ImportDeleted(object? sender, EventArgs e) =>
            await ReloadAfterDeleteAsync("The import was deleted");

        /// <summary>Reads the project again after <paramref name="what"/> from it; a failure is said, with what is already done.</summary>
        private async Task ReloadAfterDeleteAsync(string what)
        {
            try
            {
                if (!_hasOpenProject) return;
                await ReloadProjectDataAsync();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[ReloadAfterDelete] {ex}");
                MessageBox.Show(
                    $"{what} but reloading the project data failed:\n\n{ex.Message}\n\nPlease close and re-open the project.",
                    "Reload Failed",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
            }
        }

        /// <summary>
        /// Click handler for the File &gt; Reload Project Data menu item AND the F5 KeyBinding.
        /// Both routes funnel through here. Signature accepts either RoutedEventArgs (menu)
        /// or ExecutedRoutedEventArgs (KeyBinding) since both inherit from RoutedEventArgs.
        /// </summary>
        private async void ReloadProjectData_Click(object sender, RoutedEventArgs e)
        {
            if (!_hasOpenProject || IsBusy) return;

            try
            {
                await ReloadProjectDataAsync();
            }
            catch (Exception ex)
            {
                MessageBox.Show(
                    $"Reloading project data failed:\n\n{ex.Message}",
                    "Reload Failed",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
        }

        /// <summary>
        /// CanExecute for the F5 KeyBinding: a project is open and no load is running (the menu bar is disabled then too).
        /// </summary>
        private void ReloadProjectData_CanExecute(object sender, System.Windows.Input.CanExecuteRoutedEventArgs e)
        {
            e.CanExecute = _hasOpenProject && !IsBusy;
        }

        /// <summary>
        /// Re-runs the project data load chain after an in-place destructive change
        /// (e.g. cascade delete of a biological condition). Re-pulls the imported
        /// parquet list, reloads plate filter and plate mapping, and pushes the new
        /// data through MainControlTab which propagates to all dependent tabs.
        /// </summary>
        public async Task ReloadProjectDataAsync()
        {
            if (!_hasOpenProject || _parquetService == null) return;

            BeginBusy();
            try
            {
                LoadingOverlay.SetMessage("Reloading Project Data");
                LoadingOverlay.SetProgress("Refreshing imports...");
                LoadingOverlay.Show();
                await Task.Delay(50);

                // 1. Refresh plate filter and plate mapping in the data filter pipeline.
                await PlateFilterControl.LoadPlatesAsync(_currentProjectPath);
                PeptideTicTab.SetPlateColorMap(PlateFilterControl.GetPlateColorMap());
                MainControlTab.SetPlateColorMap(PlateFilterControl.GetPlateColorMapById());
                if (_dataFilterService != null)
                {
                    await _dataFilterService.LoadPlateMappingAsync(_parquetService, _plateService);
                    await _dataFilterService.LoadStoredExclusionsAsync(_projectDatabaseService);
                }

                // 2. Resolve the surviving imports back to disk paths. Imports the database lists but that are not
                //    on disk are reported, never silently dropped - the reload would otherwise quietly shrink the
                //    dataset behind every count and figure on screen.
                var (parquetPaths, expectedImportCount) = await ResolveAndReportImportsAsync("Reloading Project Data");

                // 3. Push refreshed data through MainControlTab; its existing DataLoaded
                //    event chain refreshes ScatterPlot, PeptideTic, ProteinMatrix, etc.
                LoadingOverlay.SetProgress(expectedImportCount > 0
                    ? $"Reloading data from {parquetPaths.Count} of {CountText.Of(expectedImportCount, "file")}..."
                    : "Reloading data from 0 files...");
                var load = await LoadProjectDataAsync(parquetPaths, expectedImportCount - parquetPaths.Count);

                // 4. If the user has the Project Browser dialog open, refresh its inner
                //    controls (omic / plate / conditions) too. When it's collapsed there's
                //    nothing to do; ShowWithDatabaseAsync will reload it next time it opens.
                if (ProjectBrowserDialog.Visibility == Visibility.Visible)
                {
                    LoadingOverlay.SetProgress("Refreshing project browser...");
                    await ProjectBrowserDialog.RefreshAsync();
                }

                LoadingOverlay.Hide();
                await UpdatePipelineStatusAsync();
                // The reload's callers tell the user; a failure is never passed off as a reload that worked.
                ThrowIfLoadFailed(load);
            }
            catch
            {
                LoadingOverlay.Hide();
                throw;
            }
            finally
            {
                EndBusy();
            }
        }
    }
}
