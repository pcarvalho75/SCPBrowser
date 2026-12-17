using System;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using SCPBrowser.GOTools;
using SCPBrowser.Models;
using SCPBrowser.Services;

namespace SCPBrowser
{
    public partial class MainControl : UserControl
    {
        public event EventHandler DataLoaded;

        private readonly ParquetDataService _dataService;
        private readonly CellTypeClassificationManager _cellTypeClassificationManager;
        private ProteomicsData _currentData;
        private ProteomicsData? _loadedData;
        private string _currentFilePath;
        private string _currentFileDirectory;
        private Dictionary<string, CellTypePredictionResult> _cellTypePredictions;
        private readonly GoEnrichmentManager _goEnrichmentManager;
        private Dictionary<string, RunGoEnrichmentResult> _goEnrichmentResults;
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

        public MainControl()
        {
            InitializeComponent();
            _dataService = new ParquetDataService();
            _cellTypeClassificationManager = new CellTypeClassificationManager();
            _goEnrichmentManager = new GoEnrichmentManager();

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
        /// Reloads the reference database (call after importing new omic data).
        ///
        /// Also DISCARDS the existing cell-type classifications. Importing a reference replaces the profiles
        /// wholesale (the writer runs with clearExistingData), so every stored label was produced by a reference
        /// that no longer exists. Leaving them behind is not a cosmetic staleness problem: those labels keep
        /// colouring the UMAP, feeding the confidence map and going out in the PLP export, while the UI reports the
        /// import succeeded - i.e. results attributed to a reference that was never used to produce them.
        /// Returns true when stored classifications were discarded, so the caller can offer to reclassify.
        /// </summary>
        public async System.Threading.Tasks.Task<bool> ReloadTranscriptomicReferenceAsync()
        {
            var mainWindow = Window.GetWindow(this) as MainWindow;
            if (mainWindow == null || !mainWindow.HasOpenProject)
                return false;

            var databasePath = mainWindow.ProjectReferenceDatabasePath;
            bool clearedClassifications = false;

            if (File.Exists(databasePath))
            {
                try
                {
                    StatusText.Text = "Reloading reference database...";

                    // Drop labels derived from the OUTGOING reference before the new one is loaded. LoadDatabaseAsync
                    // clears the in-memory cache; this clears the persisted rows, which would otherwise be reloaded
                    // and served as if they matched the new reference.
                    try
                    {
                        var classificationService = new Services.CellTypeClassificationService(databasePath);
                        var importId = await new Services.ParquetDataService(databasePath).GetMostRecentImportIdAsync();
                        if (importId.HasValue)
                        {
                            var existing = await classificationService.LoadCellTypeClassificationsAsync();
                            if (existing != null && existing.Count > 0)
                            {
                                await classificationService.DeleteAllCellTypeClassificationsAsync();
                                clearedClassifications = true;
                            }
                        }
                    }
                    catch
                    {
                        // Never let cleanup failure block the reference import; the reference itself still loads and
                        // the (now possibly stale) labels are recomputed on the next classification pass.
                    }

                    await _cellTypeClassificationManager.LoadDatabaseAsync(databasePath);
                    _cellTypePredictions = null;

                    if (_cellTypeClassificationManager.IsLoaded)
                    {
                        var db = _cellTypeClassificationManager.Database;
                        StatusText.Text = $"Reference reloaded: {db.TotalGenes:N0} features, {db.TotalCells:N0} cells, {db.TotalCellTypes} cell types";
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

            return clearedClassifications;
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
                        StatusText.Text = $"Reference loaded: {db.TotalGenes:N0} features, {db.TotalCells:N0} cells, {db.TotalCellTypes} cell types";
                    }
                    else
                    {
                        // No reference profiles imported yet — normal initial state, no error dialog
                        _cellTypePredictions = null;
                        // Name the menu path that actually exists: there is no "Reference" menu, the importer lives
                        // under Import. Guidance that points at a menu the user cannot find reads as a dead end on
                        // the one step that gates the whole classification half of the pipeline.
                        StatusText.Text = "No reference profiles imported — use Import → Omic Profile... to import omic data.";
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


        /// <summary>
        /// The GO enrichment parameters the analysis runs with: the project's stored values, read the same in every
        /// culture, or the user's defaults where the project has none.
        /// </summary>
        public static async System.Threading.Tasks.Task<(double PValueCutoff, int MinimumOverlap)> ReadGoParametersAsync(ProjectDatabaseService db)
        {
            double pValueCutoff = Settings.Default.GOPValueCutoff;
            int minOverlap = Settings.Default.GOMinimumOverlap;
            if (db != null)
            {
                var pStr = await db.GetSettingAsync("GOPValueCutoff");
                var mStr = await db.GetSettingAsync("GOMinimumOverlap");
                if (pStr != null && PersistedNumber.TryRead(pStr, out double p)) pValueCutoff = p;
                if (mStr != null && PersistedNumber.TryRead(mStr, out int m)) minOverlap = m;
            }
            return (pValueCutoff, minOverlap);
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

            if (parquetFilePaths == null || parquetFilePaths.Count == 0)
            {
                // No data has been imported yet, or the last of it was deleted: nothing of an earlier load stays.
                ClearLoadedData();
                StatusText.Text = "Project open — no data yet. Start with Import ▸ Import Plate Metadata... "
                                + "(a plate must exist before a parquet file can be imported).";

                // Step 1 is registering a PLATE, not importing the parquet: the parquet dialog's Import button
                // stays disabled until a plate exists, so the previous wording sent every new user into a dead
                // end on their first action. The steps below are the order the app actually enforces.
                MessageBox.Show(
                    "This project has no data yet.\n\n" +
                    "To get started:\n" +
                    "1. Import ▸ Import Plate Metadata...  — register a plate\n" +
                    "     (you can attach a cellenONE isolation run here, or later via\n" +
                    "      Import ▸ Import cellenONE Run into Existing Plate...)\n" +
                    "2. Import ▸ Parquet File...  — select your DIA-NN parquet\n" +
                    "3. Assign each run's plate and biological condition\n" +
                    "4. Click Import",
                    "No Data Available",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);

                return DataLoadResult.NoData;
            }

            // Store first file path for reload functionality
            _currentFilePath = parquetFilePaths[0];
            _currentFileDirectory = Path.GetDirectoryName(parquetFilePaths[0]);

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
            _currentFileDirectory = null;
            _allParquetFilePaths = null;
            _goEnrichmentResults = null;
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
        /// Builds ProteomicsData from one or more Excel gene-matrix files (unioning genes/runs if several). A file named in
        /// <paramref name="keepLastValue"/> was imported before the rows of a repeated gene were added together: it is read
        /// as its stored quantities hold it (the last row's value), and its repeated genes go to <paramref name="keptGenes"/>.
        /// </summary>
        private static ProteomicsData LoadXlsxMatrices(List<string> paths, IReadOnlySet<string> keepLastValue, ICollection<string> keptGenes)
        {
            ProteomicsData Read(string p)
            {
                bool keep = keepLastValue.Contains(Path.GetFileName(p));
                var repeated = new List<string>();
                var d = XlsxGeneMatrixParser.Parse(p, repeated, sumRepeatedRows: !keep);
                if (keep)
                    foreach (var gene in repeated)
                        keptGenes.Add(gene);
                return d;
            }

            if (paths.Count == 1)
                return Read(paths[0]);

            var merged = new ProteomicsData { IsGeneMatrix = true };
            foreach (var p in paths)
            {
                var d = Read(p);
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
                    mainWindow.LoadingOverlay.SetMessage(loadingXlsx ? "Loading Excel Gene Matrix..." : "Loading Parquet Files...");
                    mainWindow.LoadingOverlay.SetProgress("Reading data structure...");
                    mainWindow.LoadingOverlay.Show();
                }

                StatusText.Text = "Loading data...";

                // Use the SAME columns the import persisted and the reference was built from. This path previously
                // read Ms1.Area / Modified.Sequence while every other path used Precursor.Quantity /
                // Stripped.Sequence, so the analysis matrix, the stored quant, and any parquet-derived reference
                // were three different quantities carrying the same labels - and the profile classifier and the
                // marker classifier scored cells on different ones.
                var mapping = new ColumnMapping
                {
                    RawFileColumn = "Run",
                    ProteinGroupColumn = "Protein.Group",
                    PeptideColumn = ColumnMapping.DefaultPeptideColumn,
                    TotalIonCurrentColumn = ColumnMapping.DefaultQuantityColumn,
                };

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
                        // Each file is read by the rule its import recorded: one reading for every view and the stored
                        // quantities, and the user is told which repeated genes keep the last row's value.
                        var keepLastValue = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        if (!string.IsNullOrEmpty(_projectDatabasePath))
                            foreach (var (file, recorded) in await new ParquetDataService(_projectDatabasePath).GetImportColumnMappingsAsync())
                                if (!GeneMatrixImport.SumsRepeatedRows(recorded))
                                    keepLastValue.Add(file);
                        var keptGenes = new List<string>();
                        _currentData = await System.Threading.Tasks.Task.Run(() => LoadXlsxMatrices(xlsxPaths, keepLastValue, keptGenes));
                        if (keptGenes.Count > 0)
                            MessageBox.Show(GeneMatrixImport.KeptReadingMessage(keptGenes.Distinct(StringComparer.Ordinal).ToList()),
                                "Repeated genes", MessageBoxButton.OK, MessageBoxImage.Information);
                    }
                    else if (_allParquetFilePaths != null && _allParquetFilePaths.Count > 1)
                    {
                        if (mainWindow != null)
                        {
                            mainWindow.LoadingOverlay.SetProgress($"Loading {_allParquetFilePaths.Count} parquet files...");
                        }
                        _currentData = await _dataService.LoadMultipleParquetFilesAsync(_allParquetFilePaths, mapping);
                    }
                    else
                    {
                        _currentData = await _dataService.LoadParquetFileAsync(_currentFilePath, mapping);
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
                    RegisteredRuns.KeepOnly(_currentData, await dataServiceWithDb.GetAllRawFileNamesAsync());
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

            var settings = await NegativeControlSettings.LoadAsync(new ProjectDatabaseService(_projectDatabasePath));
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
                PeptidesCaptionText.Text = _currentData.IsGeneMatrix ? "Genes" : "Peptides";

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
                    ? $"{loadSummary} — {string.Join("; ", missing)}"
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
            _currentFileDirectory = null;
            _allParquetFilePaths = null;
            _cellTypePredictions = null;
            _goEnrichmentResults = null;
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

        public string GetCurrentFileDirectory()
        {
            return _currentFileDirectory;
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

        public Dictionary<string, RunGoEnrichmentResult> GetGoEnrichmentResults()
        {
            return _goEnrichmentResults;
        }

        public Dictionary<string, System.Windows.Media.Color> GetGoTermColorMap()
        {
            return _goEnrichmentManager.IsLoaded && _goEnrichmentResults != null
                ? _goEnrichmentManager.GenerateGoTermColorMap(_goEnrichmentResults)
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
