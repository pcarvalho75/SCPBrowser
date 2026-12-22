using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using SCPBrowser.Services;

namespace SCPBrowser
{
    /// <summary>
    /// Filter passes started by the user: the protein cutoffs, the plate bar, the contaminant ratio cutoff, the
    /// contaminant list and the excluded runs. (A project load runs its pass under its own wait screen.)
    /// </summary>
    public partial class MainWindow
    {
        private System.Windows.Threading.DispatcherTimer _proteinCutoffDebounceTimer;
        private const int ProteinCutoffDebounceDelayMs = 300;
        private const string SETTING_PROTEIN_CUTOFF = "ProteinCutoff";
        private const string SETTING_UPPER_PROTEIN_CUTOFF = "UpperProteinCutoff";
        private int _pendingProteinCutoff;
        private System.Windows.Threading.DispatcherTimer _maxProteinCutoffDebounceTimer;
        private int _pendingMaxProteinCutoff;

        // Passes started here that are still running, and whether the wait screen is up because of them.
        private int _filterPassesRunning;
        private bool _filterPassShowsWaitScreen;

        /// <summary>
        /// Runs one filter pass with the wait screen up, saying what changed. The pass itself runs off the UI thread, so
        /// the screen keeps moving and the window answers.
        /// </summary>
        private Task ApplyFiltersWithWaitScreenAsync(DataFilterService filters, ParquetDataService parquet, string what) =>
            WithFilterWaitScreenAsync("Applying filters", $"After a change of {what}...", () => filters.ApplyFiltersAsync(parquet));

        /// <summary>
        /// Runs <paramref name="work"/> (a filter pass and what goes with it) with the wait screen up. Work that overlaps
        /// shares one wait screen, taken down when the last of it ends, whichever path started it; a screen another step
        /// put up (a project load) is left to that step, title included.
        /// </summary>
        private async Task WithFilterWaitScreenAsync(string title, string progress, Func<Task> work)
        {
            if (_filterPassesRunning++ == 0 && LoadingOverlay.Visibility != Visibility.Visible)
            {
                _filterPassShowsWaitScreen = true;
                LoadingOverlay.SetMessage(title);
                LoadingOverlay.SetProgress(progress);
                LoadingOverlay.Show();
            }
            try
            {
                await work();
            }
            finally
            {
                if (--_filterPassesRunning == 0 && _filterPassShowsWaitScreen)
                {
                    _filterPassShowsWaitScreen = false;
                    if (!_projectLoadInProgress)   // then the screen is the opening project's, which takes it down
                        LoadingOverlay.Hide();
                }
            }
        }

        private async void DataFilterService_FilteredDataChanged(object? sender, EventArgs e)
        {
            var session = _session;
            try
            {
                if (!_hasOpenProject) return;
                // Capture services up-front so a mid-flight CloseProject that nulls
                // them doesn't NPE us further down.
                var filterService = _dataFilterService;
                var parquetService = _parquetService;
                if (filterService == null || parquetService == null) return;

                RefreshAllTabsWithFilteredData();

                // Re-check after the await: project may have been closed while we
                // were suspended.
                if (!_hasOpenProject) return;
            }
            catch (Exception ex)
            {
                ReportFailure(session, "The views could not be brought up to date after a change of the filters, so some of them " +
                    "still show the data from before it. File, Reload Project Data reads everything again.", ex);
            }
        }

        private void MainControlTab_ProteinCutoffChanged(object? sender, int newCutoff)
        {
            // Use debouncing to avoid excessive filter operations when dragging slider.
            // Timer and Tick handler are wired once in the constructor; here we just
            // update the pending value and restart the timer.
            _pendingProteinCutoff = newCutoff;
            _proteinCutoffDebounceTimer?.Stop();
            _proteinCutoffDebounceTimer?.Start();
        }

        private async Task ApplyProteinCutoffAsync(int newCutoff)
        {
            if (!_hasOpenProject) return;
            try
            {
                // One wait screen with the other filter paths, for the save and the pass: a pass of the upper cutoff that
                // overlaps this one keeps it up until both end. Restoring the saved cutoff at project open fires this from
                // the debounce timer in the middle of the load, whose wait screen is already up (and held): the shared
                // screen leaves its title and progress alone.
                await WithFilterWaitScreenAsync("Applying Filter", "Filtering by protein count...", async () =>
                {
                    // Allow UI to render the overlay
                    await Task.Delay(50);

                    // Save to database
                    if (_projectDatabaseService != null)
                    {
                        await _projectDatabaseService.SetSettingAsync(SETTING_PROTEIN_CUTOFF, newCutoff.ToString());
                    }

                    // Apply filters via service. A load in progress runs its own one pass with the cutoffs the controls
                    // show; this one would be a second.
                    if (_dataFilterService.OriginalData != null && !IsLoadingProjectData)
                    {
                        _dataFilterService.ProteinCutoff = newCutoff;
                        await _dataFilterService.ApplyFiltersAsync(_parquetService);
                    }
                });
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[ApplyProteinCutoffAsync] {ex}");
                MessageBox.Show($"Error applying protein cutoff:\n\n{ex.Message}", "Error",
                    MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void MainControlTab_MaxProteinCutoffChanged(object? sender, int newUpperCutoff)
        {
            // Debounced for the same reason as the lower cutoff: each change triggers a full re-filter.
            _pendingMaxProteinCutoff = newUpperCutoff;
            _maxProteinCutoffDebounceTimer?.Stop();
            _maxProteinCutoffDebounceTimer?.Start();
        }

        private async Task ApplyMaxProteinCutoffAsync(int newUpperCutoff)
        {
            // A debounced pass can land after the project was closed, so re-check rather than assume.
            if (!_hasOpenProject || _dataFilterService == null) return;
            try
            {
                if (_projectDatabaseService != null)
                {
                    await _projectDatabaseService.SetSettingAsync(SETTING_UPPER_PROTEIN_CUTOFF, newUpperCutoff.ToString());
                }

                // A load in progress runs its own one pass with the cutoffs the controls show; this one would be a second.
                if (!IsLoadingProjectData)
                {
                    _dataFilterService.UpperProteinCutoff = newUpperCutoff;
                    await ApplyFiltersWithWaitScreenAsync(_dataFilterService, _parquetService, "the upper protein cutoff");
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[ApplyMaxProteinCutoffAsync] {ex}");
                MessageBox.Show($"Error applying upper protein cutoff:\n\n{ex.Message}", "Error",
                    MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        /// <summary>
        /// The protein cutoffs restored at open are set on the filter service directly, and moving their controls to the
        /// same values started a debounced re-apply, which would run a second filter pass during the load. That re-apply
        /// is cancelled; the filter service takes what the controls show, and a change still waiting is saved, as its
        /// own pass would have saved it.
        /// </summary>
        private async Task TakePendingProteinCutoffsAsync()
        {
            bool lowerPending = _proteinCutoffDebounceTimer?.IsEnabled == true;
            bool upperPending = _maxProteinCutoffDebounceTimer?.IsEnabled == true;
            _proteinCutoffDebounceTimer?.Stop();
            _maxProteinCutoffDebounceTimer?.Stop();

            _dataFilterService.ProteinCutoff = MainControlTab.ProteinCutoff;
            _dataFilterService.UpperProteinCutoff = MainControlTab.MaxProteinCutoff;
            if (_projectDatabaseService == null)
                return;
            // The restore itself starts the wait as well: the value the project holds already is not written again.
            if (lowerPending)
                await SaveIfChangedAsync(SETTING_PROTEIN_CUTOFF, MainControlTab.ProteinCutoff.ToString(), "800");
            if (upperPending)
                await SaveIfChangedAsync(SETTING_UPPER_PROTEIN_CUTOFF, MainControlTab.MaxProteinCutoff.ToString(), "99999");
        }

        private async Task SaveIfChangedAsync(string setting, string value, string unset)
        {
            if (await _projectDatabaseService.GetSettingAsync(setting, unset) != value)
                await _projectDatabaseService.SetSettingAsync(setting, value);
        }

        private async void PlateFilterControl_PlateSelectionChanged(object? sender, PlateSelectionChangedEventArgs e)
        {
            try
            {
                if (!_hasOpenProject) return;


                if (_dataFilterService?.OriginalData == null)
                {

                    return;
                }

                _dataFilterService.SelectedPlateIds = e.SelectedPlateIds;
                await ApplyFiltersWithWaitScreenAsync(_dataFilterService, _parquetService, "the plate bar");
            }
            catch (Exception ex)
            {

                await Dispatcher.InvokeAsync(() =>
                {
                    MessageBox.Show($"Error filtering data:\n\n{ex.Message}", "Error",
                        MessageBoxButton.OK, MessageBoxImage.Error);
                });
            }
        }

        private async void PlateFilterControl_PlateColorChanged(object? sender, PlateColorChangedEventArgs e) =>
            await ReportingFailuresAsync("The new plate colours could not be shown everywhere, or not be saved with the project.",
                () => SpreadPlateColorsAsync(e));

        private async Task SpreadPlateColorsAsync(PlateColorChangedEventArgs e)
        {
            if (!_hasOpenProject) return;



            // Propagate updated color map to PeptideTicControl and refresh its chart (drawn at once; its save ends below)
            var explorerColoursSaved = PeptideTicTab.UpdatePlateColors(e.FullColorMap);

            // Propagate updated color map to histogram/distribution via MainControl
            MainControlTab.SetPlateColorMap(PlateFilterControl.GetPlateColorMapById());

            RedrawProteinGroupsCharts();
            await explorerColoursSaved;
        }

        /// <summary>Draws the histogram and the distribution of the Protein Groups tab again, with the plate colours and names set now.</summary>
        private void RedrawProteinGroupsCharts()
        {
            if (_dataFilterService?.FilteredData == null)
                return;
            var dataForBarChart = _dataFilterService.PlateFilteredData ?? _dataFilterService.FilteredData;
            MainControlTab.UpdateChart(dataForBarChart, _dataFilterService.RawFileToPlateId, _dataFilterService.PlateIdToName);
        }

        /// <summary>Gives every tab the result of the last filter pass.</summary>
        private void RefreshAllTabsWithFilteredData()
        {
            if (!_hasOpenProject || _dataFilterService?.FilteredData == null)
                return;

            // Bar chart shows plate-filtered data (all bars) with visual cutoff
            MainControlTab.SetExcludedRuns(_dataFilterService.ExcludedRuns);
            MainControlTab.SetContaminantExclusions(_dataFilterService.ContaminantRatioExcludedRuns, _dataFilterService.ContaminantRatioCutoff);
            RedrawProteinGroupsCharts();

            // Pass HVP results to PeptideTicTab before updating chart
            PeptideTicTab.SetHvpResults(_dataFilterService.HvpResults);

            // Pass plate mapping for batch effect correction (plate = batch)
            PeptideTicTab.SetPlateMapping(_dataFilterService.RawFileToPlateId, _dataFilterService.PlateIdToName);

            // PeptideTicTab gets protein-cutoff-filtered data (broader) so Explorer scatter
            // can show contaminant-excluded runs as grey dots.
            // PCA/UMAP will skip excluded runs via ContaminantRatioExcludedRuns in ScatterPlotOptions.
            var dataForExplorer = _dataFilterService.ProteinCutoffFilteredData ?? _dataFilterService.FilteredData;
            PeptideTicTab.SetContaminantRatioExcludedRuns(_dataFilterService.ContaminantRatioExcludedRuns);
            PeptideTicTab.SetExcludedRuns(_dataFilterService.StoredExclusions);
            PeptideTicTab.UpdateChart(dataForExplorer, clearSelections: false);

            _bioTesseraNeedsUpdate = true;
        }

        private async void ProteinMatrixTab_ContaminantsUpdated(object? sender, EventArgs e) =>
            await ReportingFailuresAsync("The contaminant list is saved, but not everything on screen follows it. " +
                "File, Reload Project Data applies it everywhere.", RecomputeContaminantRatiosAsync);

        private async Task RecomputeContaminantRatiosAsync()
        {
            var originalData = _dataFilterService?.OriginalData;
            if (originalData == null || !_hasOpenProject) return;
            var session = _session;
            bool listChanged = !(originalData.ContaminantIds ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase))
                .SetEquals(ProteinMatrixTab.ContaminantIds);

            SetContaminantRatios(originalData);

            // Re-apply filters so PCA/UMAP/classification/HVP exclude contaminants. The pass's event draws the Explorer again
            // with the new ratios (excluded runs stay in it, grey) and keeps what is selected there.
            await ApplyFiltersWithWaitScreenAsync(_dataFilterService, _parquetService, "the contaminant list");

            // The classifiers read the data without the contaminants, so labels made with the earlier list are stale: they
            // are no longer shown or exported, and the next classification recomputes them (marker labels at once).
            if (listChanged && IsCurrent(session))
                await InvalidateLabelsAfterContaminantsAsync();
        }

        /// <summary>
        /// After a new contaminant list: the labels shown were made from the earlier input, so the cells are classified again,
        /// as after a change of the negative controls. The calls this replaces are kept in the project; a project that had
        /// none gets none.
        /// </summary>
        private async Task InvalidateLabelsAfterContaminantsAsync()
        {
            using var hold = HoldProjectForChange();
            await SetReclassifyPendingAsync(true);
            // Forgetting the labels turns a Cell Type colouring away; it comes back with the labels, and no other colouring
            // the user has on is changed.
            bool colouredByCellType = ExplorerColourMode() == "CellType";
            bool again = _session?.Predictions is { Count: > 0 } && MainControlTab.IsTranscriptomicDatabaseLoaded();
            ForgetCellTypeLabels();
            try
            {
                if (_session is { } session && await StoredLabelsAreMarkerLabelsAsync())
                {
                    session.MarkerLabelsStale = true;
                    LoadingOverlay.SetMessage("Applying Contaminants...");
                    LoadingOverlay.SetProgress("Classifying cells on their markers again...");
                    LoadingOverlay.Show();
                    await ShowStoredMarkerLabelsAsync(selectCellTypeMode: colouredByCellType, refresh: true);
                }
                else
                {
                    if (again)
                    {
                        LoadingOverlay.SetMessage("Applying Contaminants...");
                        LoadingOverlay.SetProgress("Classifying cells again...");
                        LoadingOverlay.Show();
                    }
                    await AutoRunCellTypeClassificationAsync(selectCellTypeMode: colouredByCellType, storedOnly: !again, replaceStored: again);
                }
            }
            finally
            {
                LoadingOverlay.Hide();
            }
            await UpdatePipelineStatusAsync();
        }

        /// <summary>
        /// Gives <paramref name="originalData"/> the contaminants marked in the Protein Matrix and each run's contaminant
        /// ratio, which the next filter pass uses for its contaminant stages.
        /// </summary>
        private void SetContaminantRatios(ProteomicsData originalData)
        {
            var contaminantIds = ProteinMatrixTab.ContaminantIds;
            originalData.ContaminantIds = new HashSet<string>(contaminantIds, StringComparer.OrdinalIgnoreCase);

            // The ratio is a QC of the sample as injected, so it comes from the data as loaded, for the runs the analyses
            // keep. Negative-control background removal takes out exactly the proteins that make a cell look dirty
            // (keratins and trypsin are frequent in blanks): from the cleaned data the ratio would fall toward 0 and the
            // contaminant cutoff would stop removing contaminated cells.
            var measured = MainControlTab.LoadedData ?? originalData;

            // Build a NEW dictionary to avoid mutating one that FilterByContaminantRatio may be iterating
            var newRatios = new Dictionary<string, double>();
            if (contaminantIds.Count > 0)
            {
                foreach (var rawFile in originalData.RawFileNames)
                    newRatios[rawFile] = measured.SignalShare(rawFile, contaminantIds);
            }

            // Atomic swap - safe even if ApplyFiltersAsync is reading the old reference
            originalData.TargetProteinRatioPerFile = newRatios;
        }

        /// <summary>
        /// What the Protein Matrix shows after a load: the runs the filter pass keeps, with every protein row the loaded
        /// data has for them. The pass takes the contaminant rows out of its data; the matrix keeps every contaminant of
        /// the loaded data, because it is where a contaminant is unmarked: also one that no kept run detects (its runs
        /// filtered out by a plate, a cutoff or the contaminant cutoff itself), with empty cells.
        /// </summary>
        private ProteomicsData? ProteinMatrixData()
        {
            var filtered = _dataFilterService.FilteredData;
            var loaded = _dataFilterService.OriginalData;
            if (filtered == null || loaded == null)
                return null;   // no data loaded: the matrix holds none
            var runs = new HashSet<string>(filtered.RawFileNames, StringComparer.Ordinal);
            // The matrix lists quantities: a protein group identified without one in these runs is counted elsewhere.
            var rows = new Dictionary<string, Dictionary<string, double>>(
                filtered.ProteinQuantMatrix.Where(row => row.Value.Count > 0), filtered.ProteinQuantMatrix.Comparer);
            foreach (string protein in loaded.ContaminantIds)
            {
                if (rows.ContainsKey(protein) || !loaded.ProteinQuantMatrix.TryGetValue(protein, out var perRun))
                    continue;
                rows[protein] = perRun.Where(v => runs.Contains(v.Key)).ToDictionary(v => v.Key, v => v.Value);
            }

            return new ProteomicsData
            {
                RawFileNames = filtered.RawFileNames,
                BiologicalConditionPerFile = filtered.BiologicalConditionPerFile,
                ProteinToGeneMap = filtered.ProteinToGeneMap,
                ContaminantIds = new HashSet<string>(loaded.ContaminantIds, StringComparer.OrdinalIgnoreCase),
                ProteinQuantMatrix = rows,
                IsGeneMatrix = filtered.IsGeneMatrix,
                RowsAreProteinGroups = filtered.RowsAreProteinGroups,
                TotalRawFiles = filtered.RawFileNames.Count,
                TotalProteinGroups = rows.Count,
                // What the numbers are stays with the runs the matrix shows, so its status can say so.
                IdentificationFilter = filtered.IdentificationFilter,
                ProteinQuantityLabel = filtered.ProteinQuantityLabel,
                ParallaxAddedPerFile = filtered.ParallaxAddedPerFile,
                ParallaxExcludedRuns = filtered.ParallaxExcludedRuns,
                FilterRecordPerFile = filtered.FilterRecordPerFile,
            };
        }

        private async void PeptideTicTab_ContaminantRatioCutoffChanged(object? sender, double cutoff)
        {
            if (!_hasOpenProject || _dataFilterService == null) return;
            var session = _session;
            double before = _dataFilterService.ContaminantRatioCutoff;
            bool saved = false;
            try
            {
                // Saved with the project first: the cutoff removes cells from the embedding, so a figure made with it
                // has to reopen with the same cohort (as Hide Grey Dots and the checked populations already do), and a
                // cutoff that could not be saved is not put in force.
                if (_projectDatabaseService != null)
                    await _projectDatabaseService.SetSettingAsync("ContaminantRatioCutoff",
                        cutoff.ToString("R", System.Globalization.CultureInfo.InvariantCulture));
                saved = true;
                _dataFilterService.ContaminantRatioCutoff = cutoff;
                await ApplyFiltersWithWaitScreenAsync(_dataFilterService, _parquetService, "the contaminant ratio cutoff");
            }
            catch (Exception ex)
            {
                if (!saved && IsCurrent(session))
                    PeptideTicTab.RestoreContaminantCutoff(before);   // the slider shows the cutoff in force
                ReportFailure(session, saved
                    ? "The new contaminant ratio cutoff is saved, but the cells could not be filtered with it. File, Reload Project Data applies it."
                    : "The new contaminant ratio cutoff could not be saved, so it was not applied. The slider is back at the cutoff in force.", ex);
            }
        }
    }
}
