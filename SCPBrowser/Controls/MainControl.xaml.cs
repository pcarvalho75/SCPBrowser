using System;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using SCPBrowser.Models;
using SCPBrowser.Services;

namespace SCPBrowser
{
    public partial class MainControl : UserControl
    {
        public event EventHandler DataLoaded;

        private readonly ParquetDataService _dataService;

        /// <summary>The reader of the project's files: one that knows the project, so an Orion result is read with its import's options.</summary>
        private ParquetDataService ProjectDataService() =>
            string.IsNullOrEmpty(_projectDatabasePath) ? _dataService : new ParquetDataService(_projectDatabasePath);
        private readonly CellTypeClassificationManager _cellTypeClassificationManager;
        private ProteomicsData _currentData;
        private ProteomicsData? _loadedData;
        private string _currentFilePath;
        private Dictionary<string, CellTypePredictionResult> _cellTypePredictions;
        private string _projectDatabasePath;
        private ProjectDatabaseService _databaseService;
        private List<string> _allParquetFilePaths;
        public event EventHandler<int> ProteinCutoffChanged;
        public event EventHandler<int> MaxProteinCutoffChanged;
        public event EventHandler<string> RunExcludeRequested;
        public event EventHandler<string> RunRestoreRequested;
        public event EventHandler ClearExclusionsRequested;
        private Dictionary<string, int> _rawFileToPlateId;
        private Dictionary<int, string> _plateIdToName;


        public int ProteinCutoff
        {
            get => ProteinCutoffControl.Value;
            set => ProteinCutoffControl.Value = value;
        }

        public int MaxProteinCutoff
        {
            get => MaxProteinCutoffControl.Value;
            set => MaxProteinCutoffControl.Value = value;
        }

        /// <summary>
        /// The data as loaded (null before a load), after the 1% FDR filter and before negative-control background
        /// removal, for views outside this tab that report per-run or distinct identifications. This is the object the load produced,
        /// not _currentData: UpdateChart replaces _currentData with the plate-filtered copy after every filter pass,
        /// and that copy drops the runs of unselected plates (and their ProteinsPerFile/PeptidesPerFile entries).
        /// </summary>
        public ProteomicsData? LoadedData => _loadedData;

        /// <summary>
        /// What negative-control background removal did on the last load (null when the project has no negative control
        /// that changes the analyses). The analyses start from its cleaned copy; <see cref="LoadedData"/> stays as loaded.
        /// </summary>
        public BackgroundRemovalResult? BackgroundRemoval { get; private set; }

        /// <summary>
        /// The data the last load (or re-apply) handed to the analyses: the cleaned copy, or the data as loaded. Unlike
        /// GetCurrentData, which every filter pass replaces with its plate-filtered copy, this is the object built here.
        /// </summary>
        public ProteomicsData? AnalysisData { get; private set; }

        /// <summary>
        /// The runs the project registers that the last load did not find in the file of their import, although it read
        /// that file (<see cref="RegisteredRuns.NotInTheirFiles"/>). The window says so to the user.
        /// </summary>
        public IReadOnlyList<RegisteredRuns.RunNotInItsFile> RunsNotInTheirFiles { get; private set; } = [];

        public MainControl()
        {
            InitializeComponent();
            _dataService = new ParquetDataService();
            _cellTypeClassificationManager = new CellTypeClassificationManager();

            // Configure the upper limit control
            MaxProteinCutoffControl.Label = "Max. Proteins G.";
            MaxProteinCutoffControl.Maximum = 99999;
            MaxProteinCutoffControl.Value = 99999;
            MaxProteinCutoffControl.Minimum = 0;
            MaxProteinCutoffControl.Increment = 50;
            MaxProteinCutoffControl.ShowInfinityAtMax = true;
            MaxProteinCutoffControl.SetColorScheme("#fee2e2", "#dc2626", "#dc2626");

            // StatusText now carries the "no reference imported / no GO database" guidance alongside the load
            // summary, which is longer than the row is wide - without wrapping the warning is silently clipped,
            // which is the same failure U13 is fixing.
            StatusText.TextWrapping = TextWrapping.Wrap;

            // Bubble up histogram events
            ProteinHistogram.RunExcludeRequested += (s, rawFileName) => RunExcludeRequested?.Invoke(this, rawFileName);
            ProteinHistogram.RunRestoreRequested += (s, rawFileName) => RunRestoreRequested?.Invoke(this, rawFileName);
            ProteinHistogram.ClearExclusionsRequested += (s, args) => ClearExclusionsRequested?.Invoke(this, args);
        }


        private void ProteinCutoffControl_ValueChanged(object sender, int newValue)
        {
            if (_currentData != null)
            {
                ProteinHistogram.UpdateChart(_currentData, newValue, _rawFileToPlateId, _plateIdToName, MaxProteinCutoffControl.Value);
            }

            // Bubble up to MainWindow
            ProteinCutoffChanged?.Invoke(this, newValue);
        }

        private void MaxProteinCutoffControl_ValueChanged(object sender, int newValue)
        {
            if (_currentData != null)
            {
                ProteinHistogram.UpdateChart(_currentData, ProteinCutoffControl.Value, _rawFileToPlateId, _plateIdToName, newValue);
            }

            // Bubble up to MainWindow
            MaxProteinCutoffChanged?.Invoke(this, newValue);
        }

        /// <summary>
        /// Loads the reference of the project at <paramref name="databasePath"/> into the classification manager, after a
        /// reference import replaced it, and forgets the labels this control holds. The stored labels made with the
        /// replaced reference went with it, in the same transaction as the new reference's write
        /// (ReferenceDataService.WriteTranscriptomicDataAsync), so nothing here deletes or can leave one behind. The path
        /// is the project the import was made for, never read from the window.
        /// </summary>
        public async System.Threading.Tasks.Task ReloadTranscriptomicReferenceAsync(string databasePath)
        {
            _cellTypePredictions = null;
            if (string.IsNullOrEmpty(databasePath) || !File.Exists(databasePath))
                return;
            try
            {
                StatusText.Text = "Reloading reference database...";
                await _cellTypeClassificationManager.LoadDatabaseAsync(databasePath);

                if (_cellTypeClassificationManager.IsLoaded)
                {
                    var db = _cellTypeClassificationManager.Database;
                    StatusText.Text = $"Reference reloaded: {db.TotalGenes:N0} features, {db.CellsText}, {db.TotalCellTypes} cell types";
                }
                else
                {
                    StatusText.Text = "No reference profiles imported yet.";
                }
            }
            catch (Exception ex)
            {
                StatusText.Text = $"Error reloading reference: {ex.Message}";
            }
        }

        private async System.Threading.Tasks.Task LoadTranscriptomicReferenceAsync()
        {
            // Get the project database path (contains both project and reference data)
            var mainWindow = Window.GetWindow(this) as MainWindow;
            if (mainWindow == null || !mainWindow.HasOpenProject)
            {
                _cellTypePredictions = null;
                return;
            }

            var databasePath = mainWindow.ProjectReferenceDatabasePath;

            // Reload whenever the reference SOURCE differs from what is loaded. This control and its manager are
            // single instances that live for the window's lifetime, and opening a project never closes the previous
            // one, so short-circuiting on "IsLoaded" alone kept project A's reference in memory for project B - and
            // B's cells were then classified against A's profiles, B's stored classifications overwritten with the
            // result, and B's legend coloured from A's cell types. Nothing warned.
            if (_cellTypeClassificationManager.IsLoaded
                && string.Equals(_cellTypeClassificationManager.LoadedReferencePath, databasePath,
                                 StringComparison.OrdinalIgnoreCase))
            {
                // The right reference for this project is already loaded.
                return;
            }

            // A different project's reference (or none) is loaded: drop any predictions computed against it so a
            // stale set cannot be displayed while the correct one is being built.
            _cellTypePredictions = null;

            if (File.Exists(databasePath))
            {
                try
                {
                    StatusText.Text = "Loading reference database...";
                    await _cellTypeClassificationManager.LoadDatabaseAsync(databasePath);

                    if (_cellTypeClassificationManager.IsLoaded)
                    {
                        var db = _cellTypeClassificationManager.Database;
                        StatusText.Text = $"Reference loaded: {db.TotalGenes:N0} features, {db.CellsText}, {db.TotalCellTypes} cell types";
                    }
                    else
                    {
                        // No reference profiles imported yet — normal initial state, no error dialog
                        _cellTypePredictions = null;
                        // Name the menu path that actually exists: there is no "Reference" menu, the importer lives
                        // under Import. Guidance that points at a menu the user cannot find reads as a dead end on
                        // the one step that gates the whole classification half of the pipeline.
                        StatusText.Text = "No reference profiles imported: use Import → Omic Profile... to import omic data.";
                    }
                }
                catch (Exception ex)
                {
                    MessageBox.Show($"Could not load reference database: {ex.Message}\n\nContinuing without cell type predictions.",
                        "Reference Load Error",
                        MessageBoxButton.OK,
                        MessageBoxImage.Warning);

                    _cellTypePredictions = null;
                    StatusText.Text = "Reference database not available";
                }
            }
            else
            {
                _cellTypePredictions = null;
            }
        }


        public void SetDatabaseService(ProjectDatabaseService db)
        {
            _databaseService = db;
        }

        /// <summary>
        /// Drops every in-memory copy of the cell-type predictions: this control's own set and the classification
        /// manager's cache. Deleting the database rows alone is not enough - the manager is a session-lifetime
        /// singleton, so its cache would keep serving the deleted classifications to the plots and the export,
        /// which is the opposite of what "clear classifications" tells the user it did.
        /// </summary>
        public void ClearCellTypePredictions()
        {
            _cellTypePredictions = null;
            _cellTypeClassificationManager?.ClearCache();
        }

        public bool IsTranscriptomicDatabaseLoaded()        {
            return _cellTypeClassificationManager.IsLoaded;
        }


        /// <summary>
        /// Reads the project's data files and builds the analysis data from them, then raises DataLoaded. Returns how it
        /// ended: with no file to read, or when reading or building fails, this tab keeps no data of an earlier load
        /// (see <see cref="ClearLoadedData"/>), DataLoaded is not raised, and the caller publishes the empty state to the
        /// other views and tells the user of a failure.
        /// </summary>
        public async Task<DataLoadResult> LoadDataFromProject(List<string> parquetFilePaths, string databasePath)
        {
            _projectDatabasePath = databasePath; // Store it
            _loadedData = null; // the previous project's data must not stand in for this one's
            RunsNotInTheirFiles = [];

            if (parquetFilePaths == null || parquetFilePaths.Count == 0)
            {
                // No data has been imported yet, or the last of it was deleted: nothing of an earlier load stays.
                ClearLoadedData();
                StatusText.Text = "Project open, no data yet. Start with Import ▸ Import Plate Metadata... "
                                + "(a plate must exist before search results can be imported).";

                // Step 1 is registering a PLATE, not importing the parquet: the parquet dialog's Import button
                // stays disabled until a plate exists, so the previous wording sent every new user into a dead
                // end on their first action. The steps below are the order the app actually enforces.
                MessageBox.Show(
                    "This project has no data yet.\n\n" +
                    "To get started:\n" +
                    "1. Import ▸ Import Plate Metadata... to register a plate\n" +
                    "     (you can attach a cellenONE isolation run here, or later via\n" +
                    "      Import ▸ Import cellenONE Run into Existing Plate...)\n" +
                    "2. Import ▸ Search Results (Orion or DIA-NN)... to select your search results\n" +
                    "3. Assign each run's plate and biological condition\n" +
                    "4. Click Import",
                    "No Data Available",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);

                return DataLoadResult.NoData;
            }

            // Store first file path for reload functionality
            _currentFilePath = parquetFilePaths[0];

            // Store all paths for potential future use
            _allParquetFilePaths = parquetFilePaths;

            return await LoadDataAsync();
        }

        /// <summary>
        /// Drops the data of the last load (as loaded, the analysis data built from it, its background removal, the
        /// files it came from and its labels) and clears the summary cards and the charts. The project stays open with
        /// its database and plate colours. What this tab holds when a load found no data or failed.
        /// </summary>
        public void ClearLoadedData()
        {
            _currentData = null;
            _loadedData = null;
            AnalysisData = null;
            BackgroundRemoval = null;
            _currentFilePath = null;
            _allParquetFilePaths = null;
            ClearCellTypePredictions();
            StatusPanel.Visibility = Visibility.Collapsed;
            TotalRunsText.Text = "0";
            TotalProteinsText.Text = "0";
            TotalPeptidesText.Text = "0";
            TotalPlatesText.Text = "0";
            PeptidesCaptionText.Text = "Peptides";
            ProteinHistogram.Clear();
            ProteinDistribution.Clear();
        }



        /// <summary>
        /// Builds ProteomicsData from one or more Excel gene-matrix files (unioning genes/runs if several). Each file is read
        /// the way its import recorded, <paramref name="readings"/>, so that its stored quantities agree; what an earlier
        /// way of reading leaves out or keeps is told to the user through <paramref name="keptGenes"/> (its repeated genes)
        /// and <paramref name="keptUnread"/> and <paramref name="keptOther"/> (a message per file).
        /// </summary>
        private static ProteomicsData LoadXlsxMatrices(List<string> paths, IReadOnlyDictionary<string, GeneMatrixReading> readings,
            ICollection<string> keptGenes, ICollection<string> keptUnread, ICollection<string> keptOther)
        {
            ProteomicsData Read(string p)
            {
                string file = Path.GetFileName(p);
                var reading = readings.GetValueOrDefault(file) ?? GeneMatrixReading.Current;
                var notes = new GeneMatrixNotes();
                var d = XlsxGeneMatrixParser.Parse(p, notes, reading);
                if (!reading.SumsRepeatedRows)
                    foreach (var gene in notes.RepeatedGenes)
                        keptGenes.Add(gene);
                if (!reading.TextNumbersWithEitherSeparator && notes.Unread.Count > 0)
                    keptUnread.Add(GeneMatrixImport.KeptUnreadMessage(file, notes.Unread));
                if (GeneMatrixImport.KeptMessage(file, notes, reading) is { } kept)
                    keptOther.Add(kept);
                return d;
            }

            if (paths.Count == 1)
                return Read(paths[0]);

            var merged = new ProteomicsData { IsGeneMatrix = true };
            foreach (var p in paths)
            {
                var d = Read(p);
                merged.RowsAreProteinGroups |= d.RowsAreProteinGroups;
                foreach (var run in d.RawFileNames)
                    if (!merged.RawFileNames.Contains(run)) merged.RawFileNames.Add(run);
                foreach (var kv in d.ProteinCountPerFile) merged.ProteinCountPerFile[kv.Key] = kv.Value;
                foreach (var kv in d.PeptideCountPerFile) merged.PeptideCountPerFile[kv.Key] = kv.Value;
                foreach (var kv in d.ProteinsPerFile) merged.ProteinsPerFile[kv.Key] = kv.Value;
                foreach (var kv in d.TotalIonCurrentPerFile) merged.TotalIonCurrentPerFile[kv.Key] = kv.Value;
                foreach (var kv in d.BiologicalConditionPerFile) merged.BiologicalConditionPerFile[kv.Key] = kv.Value;
                foreach (var kv in d.ProteinToGeneMap) merged.ProteinToGeneMap[kv.Key] = kv.Value;
                foreach (var kv in d.ProteinQuantMatrix)
                {
                    if (!merged.ProteinQuantMatrix.TryGetValue(kv.Key, out var inner))
                    { inner = new Dictionary<string, double>(); merged.ProteinQuantMatrix[kv.Key] = inner; }
                    foreach (var rv in kv.Value) inner[rv.Key] = rv.Value;
                }
            }
            merged.RawFileNames.Sort(StringComparer.Ordinal);
            merged.TotalRawFiles = merged.RawFileNames.Count;
            merged.TotalProteinGroups = merged.ProteinQuantMatrix.Count;
            merged.TotalPeptides = merged.TotalProteinGroups;
            return merged;
        }

        private async System.Threading.Tasks.Task<DataLoadResult> LoadDataAsync()
        {
            try
            {
                // Get reference to the loading overlay from MainWindow
                var mainWindow = Window.GetWindow(this) as MainWindow;

                bool loadingXlsx = ((_allParquetFilePaths != null && _allParquetFilePaths.Count > 0)
                        ? _allParquetFilePaths
                        : new List<string> { _currentFilePath })
                    .Any(p => p != null && p.EndsWith(".xlsx", StringComparison.OrdinalIgnoreCase));

                if (mainWindow != null)
                {
                    mainWindow.LoadingOverlay.SetMessage(loadingXlsx ? "Loading Excel Gene Matrix..." : "Loading Search Results...");
                    mainWindow.LoadingOverlay.SetProgress("Reading data structure...");
                    mainWindow.LoadingOverlay.Show();
                }

                StatusText.Text = "Loading data...";

                // Use the SAME columns the import persisted and the reference was built from. This path previously
                // read Ms1.Area / Modified.Sequence while every other path used Precursor.Quantity /
                // Stripped.Sequence, so the analysis matrix, the stored quant, and any parquet-derived reference
                // were three different quantities carrying the same labels - and the profile classifier and the
                // marker classifier scored cells on different ones.
                var mapping = ColumnMapping.CreateDiannDefault();

                if (mainWindow != null)
                {
                    mainWindow.LoadingOverlay.SetProgress("Parsing proteomics data...");
                }

                // Route by source format. Excel gene-matrix imports (.xlsx) build ProteomicsData directly via
                // XlsxGeneMatrixParser; DIA-NN parquet imports go through the existing reader (this branch unchanged).
                var loadPaths = (_allParquetFilePaths != null && _allParquetFilePaths.Count > 0)
                    ? _allParquetFilePaths
                    : new List<string> { _currentFilePath };
                bool isXlsx = loadPaths.Any(p => p != null && p.EndsWith(".xlsx", StringComparison.OrdinalIgnoreCase));

                using (var perf = PerfLog.Stage("parse"))
                {
                    if (isXlsx)
                    {
                        if (mainWindow != null)
                            mainWindow.LoadingOverlay.SetProgress("Reading Excel gene matrix...");
                        var xlsxPaths = loadPaths.Where(p => p != null && p.EndsWith(".xlsx", StringComparison.OrdinalIgnoreCase)).ToList();
                        // Each file is read by the rules its import recorded: one reading for every view and the stored
                        // quantities, and the user is told what an earlier reading keeps.
                        var readings = new Dictionary<string, GeneMatrixReading>(StringComparer.OrdinalIgnoreCase);
                        if (!string.IsNullOrEmpty(_projectDatabasePath))
                            foreach (var (file, recorded) in await new ParquetDataService(_projectDatabasePath).GetImportColumnMappingsAsync())
                                readings[file] = GeneMatrixReading.FromRecord(recorded);
                        var keptGenes = new List<string>();
                        var keptUnread = new List<string>();
                        var keptOther = new List<string>();
                        _currentData = await System.Threading.Tasks.Task.Run(() => LoadXlsxMatrices(xlsxPaths, readings, keptGenes, keptUnread, keptOther));
                        if (keptOther.Count > 0)
                            MessageBox.Show(string.Join("\n\n", keptOther), "Excel Matrix Imported Earlier", MessageBoxButton.OK, MessageBoxImage.Information);
                        if (keptUnread.Count > 0)
                            MessageBox.Show(string.Join("\n\n", keptUnread), "Cells Not Read", MessageBoxButton.OK, MessageBoxImage.Warning);
                        if (keptGenes.Count > 0)
                            MessageBox.Show(GeneMatrixImport.KeptReadingMessage(keptGenes.Distinct(StringComparer.Ordinal).ToList()),
                                "Repeated genes", MessageBoxButton.OK, MessageBoxImage.Information);
                    }
                    else if (_allParquetFilePaths != null && _allParquetFilePaths.Count > 1)
                    {
                        if (mainWindow != null)
                        {
                            mainWindow.LoadingOverlay.SetProgress($"Loading {_allParquetFilePaths.Count} result files...");
                        }
                        _currentData = await ProjectDataService().LoadMultipleParquetFilesAsync(_allParquetFilePaths, mapping);
                    }
                    else
                    {
                        _currentData = await ProjectDataService().LoadParquetFileAsync(_currentFilePath, mapping);
                    }

                    perf.Detail = $"format={(isXlsx ? "xlsx" : "parquet")} files={loadPaths.Count} "
                                + $"runs={_currentData?.RawFileNames.Count ?? 0} proteins={_currentData?.ProteinQuantMatrix.Count ?? 0}";
                }

                // The project's runs are the ones its database registers: a run a file still holds after its condition was
                // deleted (the file is shared with the runs left) reaches neither the analyses, the cards nor the
                // classification. Then the conditions the database records are put on the runs.
                if (!string.IsNullOrEmpty(_projectDatabasePath))
                {
                    var dataServiceWithDb = new ParquetDataService(_projectDatabasePath);
                    var registered = await dataServiceWithDb.GetRawFilesAsync();
                    var fileOfImport = (await dataServiceWithDb.GetImportRecordsAsync()).ToDictionary(r => r.ImportId, r => r.FileName);
                    RunsNotInTheirFiles = RegisteredRuns.NotInTheirFiles(_currentData, registered, fileOfImport, loadPaths);
                    RegisteredRuns.KeepOnly(_currentData, registered.Select(run => run.RawFileName).ToHashSet(StringComparer.Ordinal));
                    await dataServiceWithDb.PopulateBiologicalConditionsAsync(_currentData);
                }
                _loadedData = _currentData;

                await CompleteLoadAsync(mainWindow, loadReferences: true);
                return DataLoadResult.Success;
            }
            catch (Exception ex)
            {
                var mainWindow = Window.GetWindow(this) as MainWindow;
                if (mainWindow != null)
                {
                    mainWindow.LoadingOverlay.Hide();
                }

                // Neither the earlier load's data nor a part of this one stays: the caller shows the error.
                ClearLoadedData();
                StatusText.Text = "Error loading file";
                return DataLoadResult.Failure(ex.Message);
            }
        }

        /// <summary>
        /// Rebuilds the analysis data from the data already loaded, after the negative controls or their background
        /// removal changed, and raises DataLoaded so every view is rebuilt from it, as after a load. No file is read again.
        /// </summary>
        public async Task<DataLoadResult> ReapplyNegativeControlsAsync()
        {
            if (_loadedData == null)
                return DataLoadResult.NoData;
            var mainWindow = Window.GetWindow(this) as MainWindow;
            mainWindow?.LoadingOverlay.SetMessage("Applying Negative Controls...");
            mainWindow?.LoadingOverlay.SetProgress("Removing background...");
            mainWindow?.LoadingOverlay.Show();
            try
            {
                _currentData = _loadedData;
                await CompleteLoadAsync(mainWindow, loadReferences: false);
                return DataLoadResult.Success;
            }
            catch (Exception ex)
            {
                // Analysis data built for the earlier settings must not stay under the new ones: the caller shows the error.
                ClearLoadedData();
                StatusText.Text = "Error preparing the loaded data";
                return DataLoadResult.Failure(ex.Message);
            }
        }

        // Background removal from the project's negative controls, on the data as loaded. Returns the data the
        // analyses start from: a cleaned copy, or the loaded data itself when no negative control changes anything.
        private async Task<ProteomicsData> BuildAnalysisDataAsync(ProteomicsData loaded)
        {
            BackgroundRemoval = null;
            if (string.IsNullOrEmpty(_projectDatabasePath))
                return loaded;

            NegativeControlSettings settings;
            try
            {
                settings = await NegativeControlSettings.LoadAsync(new ProjectDatabaseService(_projectDatabasePath));
            }
            catch (UnreadableSettingException ex)
            {
                // The blanks would count as cells: the user decides whether the project is shown that way.
                if (MessageBox.Show($"{ex.Message}\n\nWithout them no run is known to be a blank: the blanks count as cells and no " +
                        "background is removed. Show the project that way? What is stored stays until you set the negative controls " +
                        "again (Project Browser, Conditions) and press Apply.\n\nNo loads no data.",
                        "Negative Controls Not Readable", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
                    throw;
                return loaded;
            }
            if (!settings.ChangesAnalysis)
                return loaded;

            var runToPlate = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var rf in await new ParquetDataService(_projectDatabasePath).GetRawFilesAsync())
                if (rf.PlateId.HasValue)
                    runToPlate[rf.RawFileName] = rf.PlateId.Value;
            var plateNames = (await new PlateService(_projectDatabasePath).GetPlatesAsync())
                .ToDictionary(p => p.PlateId, p => p.PlateName);
            // A blank excluded by hand in the Explorer is one the user judged bad, so it never estimates the background.
            HashSet<string> excludedRuns;
            try { excludedRuns = await new ParquetDataService(_projectDatabasePath).GetExcludedRunNamesAsync(); }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[BuildAnalysisDataAsync] excluded runs unreadable: {ex.Message}");
                excludedRuns = new HashSet<string>();
            }

            var plan = BackgroundRemovalService.BuildPlan(loaded, settings, runToPlate, plateNames, excludedRuns);
            if (plan.BlankRuns.Count == 0)
            {
                // The marked conditions have no loaded run (renamed or re-imported): a copy would equal the data as
                // loaded. The summary still reports it in the status line.
                BackgroundRemoval = BackgroundRemovalService.Summarize(loaded, plan);
                return loaded;
            }
            var result = await System.Threading.Tasks.Task.Run(() => BackgroundRemovalService.Apply(loaded, plan));
            BackgroundRemoval = result;
            return result.Cleaned ?? loaded;
        }

        // The part of a load that follows reading the files: negative-control background removal, the summary cards,
        // the histogram, references and GO enrichment, then DataLoaded. Also run on its own when the negative controls
        // are re-applied (loadReferences false: the reference database has not changed).
        private async Task CompleteLoadAsync(MainWindow? mainWindow, bool loadReferences)
        {
            try
            {
                mainWindow?.LoadingOverlay.SetProgress("Applying negative controls...");
                _currentData = await BuildAnalysisDataAsync(_loadedData!);
                AnalysisData = _currentData;

                // Set plate count
                if (!string.IsNullOrEmpty(_projectDatabasePath))
                {
                    var plateService = new PlateService(_projectDatabasePath);
                    var plates = await plateService.GetPlatesAsync();
                    TotalPlatesText.Text = plates.Count.ToString();
                }
                else
                {
                    TotalPlatesText.Text = _allParquetFilePaths?.Count.ToString() ?? "1";
                }

                TotalRunsText.Text = _currentData.TotalRawFiles.ToString();
                TotalProteinsText.Text = _currentData.TotalProteinGroups.ToString();
                TotalPeptidesText.Text = _currentData.TotalPeptides.ToString();
                // A gene matrix has no peptide dimension — the "Peptides" card shows the detected-gene count, so
                // relabel it honestly (see XlsxGeneMatrixParser: PeptideCountPerFile is substituted with gene counts).
                PeptidesCaptionText.Text = !_currentData.IsGeneMatrix ? "Peptides" : _currentData.RowsAreProteinGroups ? "Protein groups" : "Genes";

                UpdateChart(_currentData);

                StatusPanel.Visibility = Visibility.Visible;

                if (mainWindow != null)
                {
                    mainWindow.LoadingOverlay.SetProgress("Loading reference databases...");
                }

                if (loadReferences)
                    await LoadTranscriptomicReferenceAsync();

                // The reference loader reports a missing reference into StatusText, and this line used to overwrite
                // that unconditionally, so the warning that gates the classification half of the pipeline was never
                // seen. Carry it forward next to the run count instead of silently claiming an unqualified success.
                var loadSummary = $"Loaded successfully: {_currentData.TotalRawFiles} runs";
                var missing = new List<string>();
                if (!_cellTypeClassificationManager.IsLoaded)
                    missing.Add("no reference profile imported (Import → Omic Profile...)");
                StatusText.Text = missing.Count > 0
                    ? $"{loadSummary}; {string.Join("; ", missing)}"
                    : loadSummary;
                string? removal = BackgroundRemoval?.Describe();
                if (!string.IsNullOrEmpty(removal))
                    StatusText.Text += $" | Negative controls: {removal}";

                if (mainWindow != null)
                {
                    mainWindow.LoadingOverlay.Hide();
                }

                // *** CRITICAL FIX: Raise the DataLoaded event after everything is loaded ***

                DataLoaded?.Invoke(this, EventArgs.Empty);
            }
            catch
            {
                // The caller clears what this load built and reports the error with the load's outcome.
                mainWindow?.LoadingOverlay.Hide();
                throw;
            }
        }

        public async Task<Dictionary<string, CellTypePredictionResult>> GetCellTypePredictionsAsync(
            ProteomicsData proteomicsData,
            string projectDatabasePath,
            int importId,
            IProgressReporter progressReporter,
            Dictionary<string, HashSet<string>> keyMarkers = null,
            bool forceRecompute = false,
            HashSet<string> excludedCellTypes = null,
            Dictionary<string, double> priorWeights = null,
            IReadOnlyDictionary<string, Dictionary<string, MarkerDeclaration>> markerOptions = null)
        {
            // Stored predictions served without a recompute also write a line; the detail says whether one was asked for.
            Dictionary<string, CellTypePredictionResult> predictions;
            using (var perf = PerfLog.Stage("classification",
                       $"runs={proteomicsData?.RawFileNames.Count ?? 0} forceRecompute={forceRecompute}"))
            {
                predictions = await _cellTypeClassificationManager.GetOrComputePredictionsAsync(
                    proteomicsData,
                    projectDatabasePath,
                    importId,
                    progressReporter,
                    keyMarkers,
                    forceRecompute,
                    excludedCellTypes,
                    priorWeights,
                    markerOptions,
                    // Every run the open loaded: the stored labels of an import whose file is missing are kept.
                    loadedRuns: _loadedData?.RawFileNames);
                perf.Detail += $" labelled={predictions?.Count ?? 0}";
            }

            // Store in memory for future use
            _cellTypePredictions = predictions;

            return predictions;
        }

        public void UpdateChart(ProteomicsData data, Dictionary<string, int> rawFileToPlateId = null, Dictionary<int, string> plateIdToName = null)
        {
            _currentData = data;
            _rawFileToPlateId = rawFileToPlateId;
            _plateIdToName = plateIdToName;

            // Set snap-down value so first down-click from infinity lands on the actual data max
            if (data != null && data.ProteinCountPerFile.Count > 0)
            {
                int dataMax = data.ProteinCountPerFile.Values.Max();
                MaxProteinCutoffControl.SnapDownValue = dataMax;
            }

            ProteinHistogram.UpdateChart(data, ProteinCutoffControl.Value, rawFileToPlateId, plateIdToName, MaxProteinCutoffControl.Value);
            ProteinDistribution.UpdateChart(data, rawFileToPlateId, plateIdToName);
        }

        private void ChartViewRadio_Checked(object sender, System.Windows.RoutedEventArgs e)
        {
            // Guard against calls during InitializeComponent before controls exist
            if (ProteinHistogram == null || ProteinDistribution == null)
                return;

            if (PerRunViewRadio.IsChecked == true)
            {
                ProteinHistogram.Visibility = System.Windows.Visibility.Visible;
                ProteinDistribution.Visibility = System.Windows.Visibility.Collapsed;
            }
            else
            {
                ProteinHistogram.Visibility = System.Windows.Visibility.Collapsed;
                ProteinDistribution.Visibility = System.Windows.Visibility.Visible;
            }
        }

        public void SetExcludedRuns(HashSet<string> excludedRuns)
        {
            ProteinHistogram.SetExcludedRuns(excludedRuns);
        }

        /// <summary>The runs the contaminant-ratio cutoff leaves out, and the cutoff, for the histogram to grey and explain.</summary>
        public void SetContaminantExclusions(IEnumerable<string> runs, double cutoff) => ProteinHistogram.SetContaminantExclusions(runs, cutoff);

        /// <summary>
        /// What the Protein Groups tab shows: its per-run bar chart (the runs, the bars greyed out, plates and plate
        /// colours) and the cutoff boxes. Reads only.
        /// </summary>
        /// <summary>
        /// Forgets what the Protein Groups tab keeps of the open project (its data, file paths, classifications, GO
        /// results, database and plate maps) and clears its charts, so nothing of it shows under the next project.
        /// Registered as this tab's reset for a project switch.
        /// </summary>
        public void ResetForProjectSwitch()
        {
            _currentData = null;
            _loadedData = null;
            AnalysisData = null;
            BackgroundRemoval = null;
            _currentFilePath = null;
            _allParquetFilePaths = null;
            _cellTypePredictions = null;
            _projectDatabasePath = null;
            _databaseService = null;
            _rawFileToPlateId = null;
            _plateIdToName = null;
            ProteinHistogram.Clear();
            ProteinDistribution.Clear();
        }

        public Models.ViewState DescribeState()
        {
            var state = ProteinHistogram.DescribeState("Protein Groups");
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            state.Facts["proteinCutoffBox"] = ProteinCutoff.ToString(inv);
            state.Facts["upperProteinCutoffBox"] = MaxProteinCutoff.ToString(inv);
            state.Facts["runsCard"] = TotalRunsText.Text ?? string.Empty;
            return state;
        }

        /// <summary>
        /// Sets the plate color map for both histogram and distribution controls
        /// </summary>
        public void SetPlateColorMap(Dictionary<int, System.Windows.Media.Color> colorMap)
        {
            ProteinHistogram.SetPlateColorMap(colorMap);
            ProteinDistribution.SetPlateColorMap(colorMap);
        }

        public ProteomicsData GetCurrentData()
        {
            return _currentData;
        }

        public Dictionary<string, CellTypePredictionResult> GetCellTypePredictions()
        {
            return _cellTypePredictions;
        }

        public Dictionary<string, System.Windows.Media.Color> GetCellTypeColorMap()
        {
            return _cellTypeClassificationManager.IsLoaded
                ? _cellTypeClassificationManager.GenerateCellTypeColorMap()
                : new Dictionary<string, System.Windows.Media.Color>();
        }

        public async Task ExportClassificationDiagnosticsAsync(
            string outputPath,
            Dictionary<string, CellTypePredictionResult> predictions,
            ProteomicsData proteomicsData,
            IProgressReporter progress = null)
        {
            await _cellTypeClassificationManager.ExportClassificationDiagnosticsAsync(
                outputPath, predictions, proteomicsData, progress, _projectDatabasePath);
        }

        public async Task ExportGenePresenceByCellTypeAsync(
            string outputPath,
            Dictionary<string, CellTypePredictionResult> predictions,
            ProteomicsData proteomicsData,
            IProgressReporter progress = null)
        {
            await _cellTypeClassificationManager.ExportGenePresenceByCellTypeAsync(
                outputPath, predictions, proteomicsData, progress, _projectDatabasePath);
        }
    }
}
