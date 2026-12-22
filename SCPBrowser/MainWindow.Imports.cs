using Microsoft.Win32;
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
    /// What the user brings in: plates, cellenONE runs, search results, matrices, references, FASTA; and the Cell Plate Viewer.
    /// </summary>
    public partial class MainWindow
    {
        // ==================== IMPORT MENU ====================

        private async void ImportPlateMetadata_Click(object sender, RoutedEventArgs e)
        {
            if (!_hasOpenProject || _plateService == null)
            {
                MessageBox.Show(
                    "Please open or create a project first.",
                    "No Project Open",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                return;
            }

            if (_cellenOneImportRunning)
            {
                MessageBox.Show("A cellenONE import is already running. Please wait for it to finish.",
                    "Import in progress", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            var dialog = new NewPlateDialog { Owner = this, ExistingPlateNames = PlateFilterControl.PlateNames };
            if (dialog.ShowDialog() == true)
                await RegisterPlateAsync(dialog.PlateInfo, dialog.CellenOneRunDir, dialog.CellenOneCellCount);
        }

        /// <summary>
        /// Registers <paramref name="plate"/> in the open project, with the cellenONE run in
        /// <paramref name="cellenOneRunDir"/> when one was attached, and tells the user. No project is opened or closed
        /// until it ends. A failure is shown, never thrown.
        /// </summary>
        private async Task RegisterPlateAsync(PlateInfo plate, string? cellenOneRunDir, int cellenOneCells)
        {
            using var hold = HoldProjectForChange();
            try
            {
                // Persist the plate first so we have a plate_id to attach cellenONE cells to.
                int plateId = await _plateService.CreatePlateAsync(plate);

                // Optionally import the attached cellenONE isolation run (cells + images) against this plate.
                // A fresh plate can never have a pre-existing run, so the returned id is always a new import.
                if (!string.IsNullOrEmpty(cellenOneRunDir))
                    await RunCellenOneImportAsync(cellenOneRunDir, plateId, _currentProjectPath);

                // The new plate is in the plate bar and in every view's plate names and colours at once.
                await PlateFilterControl.LoadPlatesAsync(_currentProjectPath);
                PeptideTicTab.SetPlateColorMap(PlateFilterControl.GetPlateColorMap());
                MainControlTab.SetPlateColorMap(PlateFilterControl.GetPlateColorMapById());
                _dataFilterService.InvalidatePlateMappingCache();
                await _dataFilterService.LoadPlateMappingAsync(_parquetService, _plateService);
                PeptideTicTab.SetPlateMapping(_dataFilterService.RawFileToPlateId, _dataFilterService.PlateIdToName);
                RedrawProteinGroupsCharts();
                await UpdatePipelineStatusAsync();

                string msg = string.IsNullOrEmpty(cellenOneRunDir)
                    ? $"Plate '{plate.PlateName}' registered."
                    : $"Plate '{plate.PlateName}' registered with {cellenOneCells} isolated cells.";
                MessageBox.Show(msg, "Plate Registered", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                LoadingOverlay.Hide();
                MessageBox.Show(
                    $"Error registering plate:\n\n{ex.Message}",
                    "Error",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
        }

        /// <summary>True while a cellenONE import is writing; blocks a second one from starting.</summary>
        private bool _cellenOneImportRunning;

        /// <summary>
        /// Imports a cellenONE isolation run against an existing plate id, behind the shared wait screen, and
        /// returns the cellenone_run_id. Both entry points (new-plate attach and the "import into existing plate"
        /// route) funnel through here so the import behaves identically either way.
        ///
        /// The returned id is an EXISTING id when the importer deduplicated the run instead of writing it, so
        /// callers that report an outcome must compare it against the ids known before the import.
        ///
        /// The callers hold the project (<see cref="HoldProjectForChange"/>): the menu bar is off, so no second import
        /// starts mid-write, and no project is opened or closed until the run is written.
        /// </summary>
        private async Task<int> RunCellenOneImportAsync(string runDir, int plateId, string projectPath)
        {
            LoadingOverlay.SetMessage("Importing cellenONE data");
            LoadingOverlay.SetProgress("Reading run...");
            LoadingOverlay.Show();
            // Let the overlay paint before the heavy work starts.
            await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Render);

            _cellenOneImportRunning = true;
            var importer = new CellenOneImportService(projectPath);
            int runId;
            try
            {
                var progress = new Progress<string>(msg => LoadingOverlay.SetProgress(msg));
                // Run the import (file parse + 800 image decodes/thumbnails + ~65 MB write) on a background
                // thread so the UI thread stays free to render and animate the overlay. The import's WPF
                // imaging works on frozen bitmaps, which is safe off the UI thread.
                runId = await Task.Run(() => importer.ImportRunAsync(runDir, plateId, progress));
            }
            finally
            {
                _cellenOneImportRunning = false;
                LoadingOverlay.Hide();
            }

            // The files of the run that were not read and the image checks that were not made, one line each (the first 20).
            var warnings = importer.Warnings;
            if (warnings.Count > 0)
                MessageBox.Show(
                    "The cellenONE run was imported, but not all of it:\n\n" + string.Join("\n", warnings.Take(20))
                    + (warnings.Count > 20 ? $"\n... and {warnings.Count - 20} more." : string.Empty),
                    "cellenONE import", MessageBoxButton.OK, MessageBoxImage.Warning);
            return runId;
        }

        /// <summary>
        /// Attaches a cellenONE isolation run to a plate that already exists. Use this when the isolation
        /// data arrives after the plate was registered (NewPlateDialog can only attach a run at creation time).
        /// </summary>
        private async void ImportCellenOneRun_Click(object sender, RoutedEventArgs e)
        {
            if (!_hasOpenProject || _currentProjectPath == null)
            {
                MessageBox.Show("Please open or create a project first.", "No Project Open",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            if (_cellenOneImportRunning)
            {
                MessageBox.Show("A cellenONE import is already running. Please wait for it to finish.",
                    "Import in progress", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            var dialog = new ImportCellenOneRunDialog { Owner = this };

            bool hasPlates;
            try
            {
                hasPlates = await dialog.InitializeAsync(_currentProjectPath);
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Could not load the project's plates:\n\n{ex.Message}", "Error",
                    MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }

            if (!hasPlates)
            {
                MessageBox.Show(
                    "This project has no plates yet, so there is nothing to attach a run to.\n\n" +
                    "Use Import ▸ Import Plate Metadata... to register a plate first; that dialog can also " +
                    "attach the cellenONE run at the same time.",
                    "No plates",
                    MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            if (dialog.ShowDialog() != true || string.IsNullOrEmpty(dialog.RunDir))
                return;

            var knownRunIds = dialog.KnownRunIds;

            // No project is opened or closed until the import and what follows it end, so both stay with this project.
            using var hold = HoldProjectForChange();
            try
            {
                int runId = await RunCellenOneImportAsync(dialog.RunDir, dialog.SelectedPlateId, _currentProjectPath);

                // The importer returns an EXISTING run id when it deduplicated instead of writing, so report what
                // actually happened rather than assuming the cells were added.
                bool wasSkipped = knownRunIds.Contains(runId);

                if (wasSkipped)
                {
                    MessageBox.Show(
                        $"This run is already imported for '{dialog.SelectedPlateName}': it was deduplicated and " +
                        "nothing was added. The existing cells were left untouched.",
                        "Already Imported", MessageBoxButton.OK, MessageBoxImage.Information);
                    return;
                }

                // The importer leaves isolated_cells.raw_file_id NULL on purpose - the reconcile step links cells
                // to their MS runs. On this route the MS data is usually already imported, so reconciling is
                // immediately actionable and the import is only half-useful without it.
                var answer = MessageBox.Show(
                    $"Imported {dialog.CellCount} isolated cells into '{dialog.SelectedPlateName}'.\n\n" +
                    "These cells are not yet linked to their MS runs. Open Reconcile Cells ↔ Runs now?",
                    "cellenONE Import Complete",
                    MessageBoxButton.YesNo, MessageBoxImage.Information);

                // Preselect the run just imported. Without this the reconcile dialog opens on whichever run has the
                // newest acquisition date - typically NOT the late-arriving run imported here - and its Apply
                // clears that other run's links before writing, discarding existing (possibly hand-made) matches.
                if (answer == MessageBoxResult.Yes)
                    await OpenReconcileDialogAsync(runId);
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Error importing cellenONE run:\n\n{ex.Message}", "Error",
                    MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private async void ImportParquet_Click(object sender, RoutedEventArgs e) =>
            await ReportingFailuresAsync("The import of search results could not be started.", ImportSearchResultsAsync);

        private async Task ImportSearchResultsAsync()
        {
            if (!_hasOpenProject || _parquetService == null)
            {
                MessageBox.Show(
                    "Please open or create a project first.",
                    "No Project Open",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                return;
            }

            // Keep formats separate: a project mixing parquet + xlsx would load only one of them. Block the mix.
            var existingXlsxCheck = await _parquetService.GetAllImportedParquetFilesAsync();
            if (existingXlsxCheck != null && existingXlsxCheck.Any(f => f.EndsWith(".xlsx", StringComparison.OrdinalIgnoreCase)))
            {
                MessageBox.Show(
                    "This project already contains an Excel gene-matrix import, which can't be combined with search results from Orion or DIA-NN.\n\nPlease create a new project for search results.",
                    "Cannot mix import formats",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                return;
            }

            // The dialog's Import button stays disabled until a plate is selected, and a brand-new project has no
            // plates, so without this the user assigns every condition by hand and then finds Import dead. Block
            // early with the same message the cellenONE route gives.
            try
            {
                var plates = _plateService != null ? await _plateService.GetPlatesAsync() : null;
                if (plates == null || plates.Count == 0)
                {
                    MessageBox.Show(
                        "This project has no plates yet, and each imported run has to be assigned to one.\n\n" +
                        "Use Import ▸ Import Plate Metadata... to register a plate first.",
                        "No plates",
                        MessageBoxButton.OK, MessageBoxImage.Information);
                    return;
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Could not load the project's plates:\n\n{ex.Message}", "Error",
                    MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }

            string projectDirectory = Path.GetDirectoryName(_currentProjectPath);

            var dialog = new ImportParquetDialog(
                _parquetService,
                _plateService,
                projectDirectory)
            {
                Owner = this
            };

            if (dialog.ShowDialog() == true)
            {
                // The plates and every import read again and loaded (a failure is shown, not thrown).
                await RefreshAfterImportAsync();
            }
        }

        private async void ImportGeneMatrix_Click(object sender, RoutedEventArgs e) =>
            await ReportingFailuresAsync("The import of an Excel gene matrix could not be started.", ImportGeneMatrixAsync);

        private async Task ImportGeneMatrixAsync()
        {
            if (!_hasOpenProject || _parquetService == null)
            {
                MessageBox.Show(
                    "Please open or create a project first.",
                    "No Project Open",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                return;
            }

            // Keep formats separate: a project mixing parquet + xlsx would load only one of them. Block the mix.
            var existingImports = await _parquetService.GetAllImportedParquetFilesAsync();
            if (existingImports != null && existingImports.Any(f => !f.EndsWith(".xlsx", StringComparison.OrdinalIgnoreCase)))
            {
                MessageBox.Show(
                    "This project already contains search results. Excel gene-matrix intensities aren't comparable to them, so the two can't be combined in one project.\n\nPlease create a new project for the Excel gene matrix.",
                    "Cannot mix import formats",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                return;
            }

            string projectDirectory = Path.GetDirectoryName(_currentProjectPath);

            var dialog = new ImportGeneMatrixDialog(_parquetService, _plateService, projectDirectory)
            {
                Owner = this
            };

            if (dialog.ShowDialog() == true)
            {
                // The same refresh as after a report import (it reads every import, whatever its format).
                await RefreshAfterImportAsync();
            }
        }

        /// <summary>
        /// After an import (a report or a gene matrix) has been written: reads the plates and every import of the project
        /// again and loads them, through <see cref="ResolveAndReportImportsAsync"/>. A failure is shown, never thrown: the
        /// import itself is already stored.
        /// </summary>
        private async Task RefreshAfterImportAsync()
        {
            using var hold = HoldProjectForChange();
            try
            {
                LoadingOverlay.SetMessage("Refreshing Data");
                LoadingOverlay.SetProgress("Reloading plates...");
                LoadingOverlay.Show();

                await PlateFilterControl.LoadPlatesAsync(_currentProjectPath);
                PeptideTicTab.SetPlateColorMap(PlateFilterControl.GetPlateColorMap());
                MainControlTab.SetPlateColorMap(PlateFilterControl.GetPlateColorMapById());

                // Same rule as project open: a shortened list must never pass for the whole project.
                var (paths, expected) = await ResolveAndReportImportsAsync("Refreshing Data", clearNoteIfNoImports: false);
                if (expected > 0)
                {
                    if (paths.Count > 0)
                    {
                        // The user brought these runs in, so those without a call get one; the stored calls stay as they are.
                        if (_session != null)
                            _session.ClassifyNewRuns = true;
                        LoadingOverlay.SetProgress($"Loading {CountText.Of(paths.Count, "import")}...");
                        ThrowIfLoadFailed(await LoadProjectDataAsync(paths));
                    }
                    else
                        ShowNoProjectData();   // no data file is on disk: nothing of the earlier load stays on screen
                }

                LoadingOverlay.Hide();
                await UpdatePipelineStatusAsync();
            }
            catch (Exception ex)
            {
                LoadingOverlay.Hide();
                MessageBox.Show(
                    $"Data imported but error refreshing display:\n\n{ex.Message}\n\nTry closing and reopening the project.",
                    "Refresh Error",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
            }
            finally
            {
                if (_session != null)
                    _session.ClassifyNewRuns = false;
            }
        }

        private async void ImportOmicProfile_Click(object sender, RoutedEventArgs e)
        {
            // Project check - menu item is disabled when no project is open
            if (!_hasOpenProject || _projectDatabaseService == null)
            {
                MessageBox.Show(
                    "Please open or create a project first.\n\nOmic profile import requires an active project.",
                    "No Project Open",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                return;
            }

            // Get the project directory
            string projectDirectory = Path.GetDirectoryName(_currentProjectPath);

            // Unified file dialog accepting all supported reference formats
            var fileDialog = new OpenFileDialog
            {
                Filter = "All supported formats|*.tsv;*.txt;*.orn;*.parquet;*.pref|" +
                        "TSV files (*.tsv)|*.tsv|" +
                        "Orion results (*.orn)|*.orn|" +
                        "Parquet files (*.parquet)|*.parquet|" +
                        "Proteomics Reference (*.pref)|*.pref|" +
                        "Text files (*.txt)|*.txt|" +
                        "All files (*.*)|*.*",
                Title = "Select Omic Reference File",
                InitialDirectory = projectDirectory
            };

            if (!FilePicker.Show(fileDialog))
                return;

            string selectedFilePath = fileDialog.FileName;
            string extension = Path.GetExtension(selectedFilePath).ToLowerInvariant();

            switch (extension)
            {
                case ".orn":
                case ".parquet":
                    await ImportOmicProfile_FromParquet(selectedFilePath);
                    break;

                case ".pref":
                    await ImportOmicProfile_FromPref(selectedFilePath);
                    break;

                case ".tsv":
                case ".txt":
                    await ImportOmicProfile_FromTsv(selectedFilePath, projectDirectory);
                    break;

                default:
                    MessageBox.Show(
                        $"Unrecognized file extension '{extension}'.\n\n" +
                        "Choose a count table (.tsv or .txt), an Orion result (.orn), a DIA-NN report (.parquet), or a proteomics reference (.pref).",
                        "Unsupported File",
                        MessageBoxButton.OK,
                        MessageBoxImage.Warning);
                    break;
            }
        }

        private async Task ImportOmicProfile_FromTsv(string expressionFilePath, string projectDirectory)
        {
            // Step 2: Select Cell Metadata file
            var metadataDialog = new OpenFileDialog
            {
                Filter = "TSV files (*.tsv)|*.tsv|Text files (*.txt)|*.txt|All files (*.*)|*.*",
                Title = $"Select Cell Metadata TSV File (columns: {TranscriptomicTsvParser.MetadataColumns})",
                InitialDirectory = projectDirectory
            };

            if (!FilePicker.Show(metadataDialog))
                return;

            await ImportCountTableAsync(expressionFilePath, metadataDialog.FileName);
        }

        /// <summary>
        /// Imports a count table and its cell metadata as the project's reference and tells the user what was imported and
        /// what was left out. Files that give no usable reference are refused before the old one is touched.
        /// </summary>
        private async Task ImportCountTableAsync(string expressionFilePath, string metadataFilePath)
        {
            // The import writes this project's reference and removes its labels: it stays bound to this project, and
            // no project can be opened or closed until it ends.
            var session = _session;
            if (session == null) return;
            using var hold = HoldProjectForChange();
            try
            {
                LoadingOverlay.SetMessage("Importing Omic Reference Data");
                LoadingOverlay.Show();

                var progressReporter = new LoadingOverlayProgressReporter(LoadingOverlay);
                string referenceDatabasePath = session.ReferenceDatabasePath;
                bool hadLabels = await new ProjectDatabaseService(referenceDatabasePath).CountClassifiedRunsAsync() > 0;

                var importSummary = await TranscriptomicConverterUtility.ConvertTsvToSqliteAsync(
                    expressionFilePath,
                    metadataFilePath,
                    referenceDatabasePath,
                    progressReporter);
                // What could not be read, or was left out, stays on screen after the wait screen closes.
                string skippedNote = importSummary.Describe() is string skipped ? "\n\n" + skipped : "";

                LoadingOverlay.Hide();

                var referenceService = new ReferenceDataService();
                var loadedDatabase = await referenceService.LoadTranscriptomicDataAsync(referenceDatabasePath);

                if (loadedDatabase == null)
                {
                    MessageBox.Show("Import completed but no cell type profiles were found in the data." + skippedNote,
                        "Import Warning", MessageBoxButton.OK, MessageBoxImage.Warning);
                }
                else
                {
                    MessageBox.Show(
                        $"Reference data imported successfully!\n\n" +
                        $"Cell Types: {loadedDatabase.TotalCellTypes}\n" +
                        $"Total Cells: {loadedDatabase.TotalCellsText}\n" +
                        $"Unique Features: {loadedDatabase.TotalGenes:N0}\n\n" +
                        $"Database: {Path.GetFileName(referenceDatabasePath)}" + skippedNote,
                        "Import Complete",
                        MessageBoxButton.OK,
                        skippedNote.Length > 0 ? MessageBoxImage.Warning : MessageBoxImage.Information);
                }



                await CompleteReferenceReplacementAsync(session, hadLabels);
            }
            catch (Exception ex)
            {
                LoadingOverlay.Hide();

                MessageBox.Show(
                    $"Error importing reference data:\n\n{ex.Message}",
                    "Import Error",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
        }

        private async Task ImportOmicProfile_FromPref(string prefFilePath)
        {
            // Bound to this project, and no project can be opened or closed until it ends (see the TSV import).
            var session = _session;
            if (session == null) return;
            using var hold = HoldProjectForChange();
            try
            {
                LoadingOverlay.SetMessage("Importing Proteomics Reference (.pref)");
                LoadingOverlay.Show();

                var progressReporter = new LoadingOverlayProgressReporter(LoadingOverlay);
                string referenceDatabasePath = session.ReferenceDatabasePath;
                bool hadLabels = await new ProjectDatabaseService(referenceDatabasePath).CountClassifiedRunsAsync() > 0;
                if (_beforeReferenceWriteForTest != null)
                    await _beforeReferenceWriteForTest();

                var referenceService = new ReferenceDataService();
                await referenceService.WriteProteomicsReferenceAsync(
                    referenceDatabasePath,
                    prefFilePath,
                    clearExistingData: true,
                    progress: progressReporter);

                LoadingOverlay.Hide();

                var loadedDatabase = await referenceService.LoadTranscriptomicDataAsync(referenceDatabasePath);

                MessageBox.Show(
                    $"Proteomics reference imported successfully!\n\n" +
                    $"Cell Types: {loadedDatabase.TotalCellTypes}\n" +
                    $"Total Cells: {loadedDatabase.TotalCellsText}\n" +
                    $"Proteins: {loadedDatabase.TotalGenes:N0}\n\n" +
                    (loadedDatabase.IsMarkerPanel ? MarkerPanel.Recommendation + "\n\n" : "") +
                    $"Database: {Path.GetFileName(referenceDatabasePath)}",
                    "Import Complete",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);



                await CompleteReferenceReplacementAsync(session, hadLabels);
            }
            catch (Exception ex)
            {
                LoadingOverlay.Hide();

                MessageBox.Show(
                    $"Error importing proteomics reference:\n\n{ex.Message}",
                    "Import Error",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
        }

        /// <summary>
        /// The project's negative controls applied to data read from a parquet outside the load (a reference built from
        /// labelled runs): when the file holds this project's blank runs, the same plan as the analyses cleans it and
        /// blanks left out of the analyses lose their labels. An external dataset has no blank of this project and comes
        /// back unchanged.
        /// </summary>
        private async Task<(ProteomicsData Data, Dictionary<string, string> Labels, string Note)> ApplyProjectNegativeControlsAsync(
            ProteomicsData data, Dictionary<string, string> labels)
        {
            if (_projectDatabaseService == null || string.IsNullOrEmpty(_projectReferenceDatabasePath))
                return (data, labels, string.Empty);
            var settings = await NegativeControlSettings.LoadAsync(_projectDatabaseService);
            if (!settings.ChangesAnalysis)
                return (data, labels, string.Empty);

            var service = new ParquetDataService(_projectReferenceDatabasePath);
            await service.PopulateBiologicalConditionsAsync(data);
            var runToPlate = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var rf in await service.GetRawFilesAsync())
                if (rf.PlateId.HasValue)
                    runToPlate[rf.RawFileName] = rf.PlateId.Value;
            var plateNames = (await new PlateService(_projectReferenceDatabasePath).GetPlatesAsync()).ToDictionary(p => p.PlateId, p => p.PlateName);
            var excluded = await service.GetExcludedRunNamesAsync();   // a failed read ends the import, it is not "none excluded"

            var plan = BackgroundRemovalService.BuildPlan(data, settings, runToPlate, plateNames, excluded);
            if (plan.BlankRuns.Count == 0)
                return (data, labels, string.Empty);
            var result = await Task.Run(() => BackgroundRemovalService.Apply(data, plan));
            var kept = labels.Where(kv => !result.ExcludedBlankRuns.Contains(kv.Key)).ToDictionary(kv => kv.Key, kv => kv.Value);
            return (result.Cleaned ?? data, kept, result.ShortNote());
        }

        /// <summary>
        /// What the import from labelled runs does once its dialog has given the runs: the project's negative controls
        /// applied, the reference built with its own scale, and both written to the project database.
        /// </summary>
        private async Task<(ParsedTranscriptomicData Parsed, Dictionary<string, string> Labels, string RemovalNote)> BuildReferenceFromRunsAsync(
            ProteomicsData loadedData, Dictionary<string, string> runCellTypeMap, string referenceDatabasePath, IProgressReporter progressReporter)
        {
            // A reference built from this project's own runs gets the same negative-control background removal as
            // the cells it will classify; otherwise the profiles would still carry the background proteins.
            progressReporter.ReportMessage("Applying negative controls...");
            var (referenceData, referenceLabels, removalNote) =
                await ApplyProjectNegativeControlsAsync(loadedData, runCellTypeMap);

            // Build CellTypeProfiles from labeled parquet data
            progressReporter.ReportMessage("Computing expression profiles...");
            var referenceService = new ReferenceDataService();
            var parsedData = referenceService.BuildProteomicReferenceWithScale(referenceData, referenceLabels);

            // Write to project DB (same path as TSV flow)
            progressReporter.ReportMessage("Writing reference to database...");
            await referenceService.WriteTranscriptomicDataAsync(
                referenceDatabasePath,
                parsedData,
                clearExistingData: true,
                progress: progressReporter);
            return (parsedData, referenceLabels, removalNote);
        }

        /// <summary>
        /// What a reference built from runs holds. Its proteins are those of all its cell types together, as the other two
        /// imports count them: a profile holds only the proteins its own type detects.
        /// </summary>
        private static string ReferenceBuiltMessage(ParsedTranscriptomicData reference, int runs, string removalNote, string databasePath) =>
            $"Proteomic reference built successfully!\n\n" +
            $"Cell Types: {reference.CellTypeProfiles.Count}\n" +
            $"Total Runs: {runs}\n" +
            $"Proteins: {TranscriptomicDatabase.FromParsed(reference).TotalGenes:N0}\n\n" +
            (removalNote.Length > 0 ? removalNote + "\n\n" : "") +
            $"Database: {Path.GetFileName(databasePath)}";

        private async Task ImportOmicProfile_FromParquet(string parquetFilePath)
        {
            var dialog = new ParquetReferenceLabelDialog(parquetFilePath, _currentProjectPath)
            {
                Owner = this
            };

            if (dialog.ShowDialog() != true || !dialog.BuildSuccessful)
                return;

            // Bound to this project, and no project can be opened or closed until it ends (see the TSV import).
            var session = _session;
            if (session == null) return;
            using var hold = HoldProjectForChange();
            try
            {
                LoadingOverlay.SetMessage("Building Proteomic Reference");
                LoadingOverlay.Show();

                var progressReporter = new LoadingOverlayProgressReporter(LoadingOverlay);
                string referenceDatabasePath = session.ReferenceDatabasePath;
                bool hadLabels = await new ProjectDatabaseService(referenceDatabasePath).CountClassifiedRunsAsync() > 0;
                var (parsedData, referenceLabels, removalNote) = await BuildReferenceFromRunsAsync(
                    dialog.LoadedData, dialog.RunCellTypeMap, referenceDatabasePath, progressReporter);

                LoadingOverlay.Hide();

                MessageBox.Show(
                    ReferenceBuiltMessage(parsedData, referenceLabels.Count, removalNote, referenceDatabasePath),
                    "Import Complete",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);



                await CompleteReferenceReplacementAsync(session, hadLabels);
            }
            catch (Exception ex)
            {
                LoadingOverlay.Hide();

                MessageBox.Show(
                    $"Error building proteomic reference:\n\n{ex.Message}",
                    "Build Error",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
        }

        private async void ImportFasta_Click(object sender, RoutedEventArgs e)
        {
            if (!_hasOpenProject || _projectDatabaseService == null)
            {
                MessageBox.Show(
                    "Please open or create a project first.",
                    "No Project Open",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                return;
            }

            var dialog = new OpenFileDialog
            {
                Filter = "FASTA files (*.fasta;*.fa;*.faa)|*.fasta;*.fa;*.faa|All files (*.*)|*.*",
                Title = "Select Search Database FASTA File"
            };

            if (!FilePicker.Show(dialog))
                return;

            await ImportFastaFileAsync(dialog.FileName);
        }

        // Reads a FASTA file (project, file, progress) into the project; a test sees where it runs.
        private Func<string, string, IProgress<string>, Task<FastaParserService.FastaImport>> _importFasta = async (project, file, progress) =>
        {
            var database = new ProjectDatabaseService(project);
            await database.EnsureProteinAnnotationsTableExistsAsync();
            await database.MigrateProteinAnnotationsAddSourceColumnAsync();
            return await new FastaParserService(project).ImportFastaAsync(file, progress);
        };

        /// <summary>Imports the protein annotations of a FASTA file into the open project (File > Import FASTA).</summary>
        private async Task ImportFastaFileAsync(string fileName)
        {
            // Large files take a while: no project is opened or closed until the annotations are in and shown.
            using var hold = HoldProjectForChange();
            try
            {
                LoadingOverlay.SetMessage("Importing FASTA Database...");
                LoadingOverlay.SetProgress("Parsing protein headers...");
                LoadingOverlay.Show();

                var progress = new Progress<string>(msg =>
                {
                    Dispatcher.Invoke(() => LoadingOverlay.SetProgress(msg));
                });

                // Records the file as the project's FASTA (the coverage viewer's) with its annotations, together; a
                // file with no protein entry is refused before anything changes. On a worker thread: the rows of a whole
                // proteome take seconds to write, and SQLite waits on the thread that calls it.
                string project = _currentProjectPath;
                var imported = await Task.Run(() => _importFasta(project, fileName, progress));

                // Reload annotations into memory and refresh the matrix
                await ProteinMatrixTab.LoadProteinAnnotationsAsync(_currentProjectPath);
                ProteinMatrixTab.RebuildFromSession();

                // Re-initialize protein coverage with new FASTA
                await InitializeProteinCoverageAsync();

                LoadingOverlay.Hide();
                await UpdatePipelineStatusAsync();

                MessageBox.Show(
                    $"Successfully imported {imported.Proteins:N0} protein annotations from:\n\n{Path.GetFileName(fileName)}" +
                    (imported.RepeatedText.Length == 0 ? "" : $"\n\n{imported.RepeatedText}"),
                    "FASTA Import Complete",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                LoadingOverlay.Hide();
                MessageBox.Show(
                    $"Error importing FASTA file:\n\n{ex.Message}",
                    "Import Error",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
        }

        private async void CellViewer_Click(object sender, RoutedEventArgs e)
        {
            if (!_hasOpenProject || _currentProjectPath == null)
            {
                MessageBox.Show("Please open or create a project first.", "No Project Open", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            CloseCellPlateViewer();   // one viewer, of the open project
            var viewer = new Controls.CellPlateViewerControl();
            var window = new Window
            {
                Title = "Cell Plate Viewer",
                Content = viewer,
                Width = 1150,
                Height = 740,
                Owner = this,
                WindowStartupLocation = WindowStartupLocation.CenterOwner
            };
            // The viewer loads its first run while its window opens; the load reports its own failures in the viewer.
            var loading = viewer.Initialize(_currentProjectPath);
            string viewerProject = _currentProjectPath;
            viewer.RunsExcluded += async (s, args) => await TakeViewerExclusionsAsync(viewerProject);
            window.Closed += (_, _) => { if (ReferenceEquals(_cellPlateViewerWindow, window)) _cellPlateViewerWindow = null; };
            _cellPlateViewerWindow = window;
            window.Show();
            await loading;
        }

        // The Cell Plate Viewer window open on the current project, if any; it closes when the project goes.
        private Window? _cellPlateViewerWindow;

        /// <summary>Closes the Cell Plate Viewer of the open project, if one is open.</summary>
        private void CloseCellPlateViewer()
        {
            var window = _cellPlateViewerWindow;
            _cellPlateViewerWindow = null;
            window?.Close();
        }

        private async void ReconcileCells_Click(object sender, RoutedEventArgs e)
        {
            if (!_hasOpenProject || _currentProjectPath == null)
            {
                MessageBox.Show("Please open or create a project first.", "No Project Open", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            await OpenReconcileDialogAsync();
            // A Cell Plate Viewer left open shows the links as they are now.
            if (_cellPlateViewerWindow?.Content is Controls.CellPlateViewerControl viewer)
                await viewer.ReloadRunAsync();
        }

        /// <summary>
        /// Opens the cell/run reconcile dialog, optionally preselecting a run. Preselection matters after a
        /// cellenONE import: the dialog otherwise defaults to the newest-acquired run, and its Apply clears the
        /// selected run's links before writing.
        /// </summary>
        private async Task OpenReconcileDialogAsync(int? preselectRunId = null)
        {
            var dlg = new ReconcileCellsDialog { Owner = this };
            // The dialog loads its run while it is shown; the load reports its own failures in the dialog.
            var loading = dlg.Initialize(_currentProjectPath, preselectRunId);
            dlg.ShowDialog();
            await loading;
        }
    }
}
