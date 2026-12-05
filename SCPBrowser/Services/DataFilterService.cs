using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace SCPBrowser.Services
{
    /// <summary>
    /// Centralized service for managing data filtering across the application.
    /// Handles plate filtering, protein cutoff filtering, and future filter types.
    /// </summary>
    public class DataFilterService
    {
        // Events
        public event EventHandler FilteredDataChanged;

        // Serialization guard - prevents concurrent filter passes from corrupting state
        private readonly SemaphoreSlim _filterLock = new SemaphoreSlim(1, 1);

        // Data storage
        private ProteomicsData _originalData;
        private ProteomicsData _plateFilteredData;
        private ProteomicsData _proteinCutoffFilteredData;
        private ProteomicsData _filteredData;
        private Dictionary<string, int> _rawFileToPlateId;
        private List<HvpResult> _hvpResults;

        private Dictionary<int, string> _plateIdToName;

        // Caching flags
        private bool _plateMappingLoaded = false;

        public Dictionary<int, string> PlateIdToName => _plateIdToName;

        /// <summary>
        /// Default minimum protein groups a run must identify to enter the analysis. Runs below it are dropped
        /// before PCA, UMAP, classification and export, so this gate decides which cells reach every downstream
        /// result. 800 is a high-sensitivity-platform value: it is exposed in Settings because a less sensitive
        /// instrument needs a lower one, and a more sensitive one needs a higher one to keep empty wells out.
        /// </summary>
        public const int DefaultProteinCutoff = 800;

        /// <summary>
        /// Sentinel for "no upper bound". The Max. Proteins spinner reports this when it sits at its maximum,
        /// and every comparison against the upper cutoff treats the value as filtering disabled.
        /// </summary>
        public const int NoUpperProteinCutoff = 99999;

        // Filter settings
        private int _proteinCutoff = DefaultProteinCutoff;
        private int _upperProteinCutoff = NoUpperProteinCutoff;
        private double _contaminantRatioCutoff = 1.0; // 0.0–1.0 fraction; 1.0 = no filtering
        private List<int> _selectedPlateIds = new List<int>();

        // Public read-only access to data
        public ProteomicsData OriginalData => _originalData;
        public ProteomicsData PlateFilteredData => _plateFilteredData;
        public ProteomicsData ProteinCutoffFilteredData => _proteinCutoffFilteredData;
        public ProteomicsData FilteredData => _filteredData;
        public Dictionary<string, int> RawFileToPlateId => _rawFileToPlateId;
        public List<HvpResult> HvpResults => _hvpResults;

        /// <summary>
        /// Runs excluded by the contaminant ratio cutoff.
        /// These runs are removed from PCA/UMAP/classification but still shown as grey dots on the Explorer scatter.
        /// </summary>
        public HashSet<string> ContaminantRatioExcludedRuns { get; private set; } = new HashSet<string>();

        // The project's stored exclusions (table excluded_runs): run name and the reason recorded for it.
        private Dictionary<string, string> _storedExclusions = new(StringComparer.Ordinal);

        /// <summary>
        /// The runs the project's database excludes, each with its reason (empty when none was recorded), as loaded at
        /// open by <see cref="LoadStoredExclusionsAsync"/>. Every filter pass leaves them out of the filtered data as its
        /// last stage; the earlier stages keep them, so a view built from those can still show them grey.
        /// </summary>
        public IReadOnlyDictionary<string, string> StoredExclusions => _storedExclusions;

        /// <summary>Runs of the last filter pass that its stored-exclusion stage left out.</summary>
        public HashSet<string> StoredExclusionExcludedRuns { get; private set; } = new HashSet<string>();

        /// <summary>Reads the project's stored exclusions; the next filter pass applies them.</summary>
        public async Task LoadStoredExclusionsAsync(ProjectDatabaseService database)
        {
            var loaded = database == null ? new Dictionary<string, string>(StringComparer.Ordinal) : await database.LoadExcludedRunsAsync();
            _storedExclusions = loaded;   // swapped whole, never edited in place: a pass may be reading the old one
        }

        /// <summary>The reason recorded for a run a user leaves out by hand (histogram or Explorer grid).</summary>
        public const string ExcludedByHandReason = "excluded by hand";

        /// <summary>
        /// The runs left out of the analyses, as one set every view is given: the project's excluded_runs table. Every
        /// exclude, restore and clear of any view goes through <see cref="ExcludeRunAsync"/>, <see cref="RestoreRunAsync"/>
        /// and <see cref="ClearExclusionsAsync"/>, which write the table and then read it back, so the set never says
        /// what the project does not. A fresh copy on every call.
        /// </summary>
        public HashSet<string> ExcludedRuns => new HashSet<string>(_storedExclusions.Keys, StringComparer.Ordinal);

        /// <summary>Leaves <paramref name="run"/> out of the analyses, in the project and in this set; the next filter pass applies it.</summary>
        public async Task ExcludeRunAsync(ProjectDatabaseService database, string run, string reason = ExcludedByHandReason)
        {
            ArgumentNullException.ThrowIfNull(database);
            if (!await database.ExcludeRunAsync(run, reason))
                throw new InvalidOperationException($"The project has no run named \"{run}\".");
            await LoadStoredExclusionsAsync(database);
        }

        /// <summary>Takes <paramref name="run"/> back into the analyses, in the project and in this set.</summary>
        public async Task RestoreRunAsync(ProjectDatabaseService database, string run)
        {
            ArgumentNullException.ThrowIfNull(database);
            await database.RestoreRunAsync(run);
            await LoadStoredExclusionsAsync(database);
        }

        /// <summary>Takes every excluded run back into the analyses, whatever it was excluded for.</summary>
        public async Task ClearExclusionsAsync(ProjectDatabaseService database)
        {
            ArgumentNullException.ThrowIfNull(database);
            await database.ClearExcludedRunsAsync();
            await LoadStoredExclusionsAsync(database);
        }

        /// <summary>
        /// Reads the table again after a view that writes it on its own (the Cell Plate Viewer) has; true when the set
        /// changed, so the caller knows a filter pass is due.
        /// </summary>
        public async Task<bool> ReloadExclusionsAsync(ProjectDatabaseService database)
        {
            var before = _storedExclusions;
            await LoadStoredExclusionsAsync(database);
            var after = _storedExclusions;
            return before.Count != after.Count || before.Keys.Any(run => !after.ContainsKey(run));
        }

        // Filter settings properties
        public int ProteinCutoff
        {
            get => _proteinCutoff;
            set
            {
                if (_proteinCutoff != value)
                {
                    _proteinCutoff = value;

                }
            }
        }

        public int UpperProteinCutoff
        {
            get => _upperProteinCutoff;
            set
            {
                if (_upperProteinCutoff != value)
                {
                    _upperProteinCutoff = value;

                }
            }
        }

        public List<int> SelectedPlateIds
        {
            get => _selectedPlateIds;
            set => _selectedPlateIds = value ?? new List<int>();
        }

        /// <summary>
        /// Maximum contaminant ratio (0.0–1.0). Runs above this threshold are excluded
        /// from PCA/UMAP/classification but greyed out on the Explorer scatter.
        /// Default 1.0 = no filtering.
        /// </summary>
        public double ContaminantRatioCutoff
        {
            get => _contaminantRatioCutoff;
            set
            {
                double clamped = Math.Clamp(value, 0.0, 1.0);
                if (Math.Abs(_contaminantRatioCutoff - clamped) > 0.0001)
                {
                    _contaminantRatioCutoff = clamped;

                }
            }
        }

        /// <summary>
        /// Sets the original unfiltered data
        /// </summary>
        public void SetOriginalData(ProteomicsData data)
        {
            _originalData = data;

        }

        /// <summary>
        /// Loads the mapping of raw file names to plate IDs (cached after first load)
        /// </summary>
        public async Task LoadPlateMappingAsync(ParquetDataService parquetService, PlateService plateService = null)
        {
            // Use cache if already loaded
            if (_plateMappingLoaded && _rawFileToPlateId != null && _rawFileToPlateId.Count > 0)
            {

                return;
            }

            _rawFileToPlateId = new Dictionary<string, int>();
            _plateIdToName = new Dictionary<int, string>();

            if (parquetService == null)
                return;

            var rawFiles = await parquetService.GetRawFilesAsync().ConfigureAwait(false);
            foreach (var rf in rawFiles)
            {
                if (rf.PlateId.HasValue)
                {
                    _rawFileToPlateId[rf.RawFileName] = rf.PlateId.Value;
                }
            }

            // Load plate names if plate service is provided
            if (plateService != null)
            {
                var plates = await plateService.GetPlatesAsync().ConfigureAwait(false);
                foreach (var plate in plates)
                {
                    _plateIdToName[plate.PlateId] = plate.PlateName;
                }
            }

            _plateMappingLoaded = true;

        }

        /// <summary>
        /// Invalidates the cached plate mapping (call after data import)
        /// </summary>
        public void InvalidatePlateMappingCache()
        {
            _plateMappingLoaded = false;
            _rawFileToPlateId?.Clear();
            _plateIdToName?.Clear();

        }

        /// <summary>
        /// Applies all filters and raises the FilteredDataChanged event. The pass runs on a background task over a
        /// snapshot of its inputs taken when it starts (the loaded data, the settings, the plate map, the stored
        /// exclusions and the contaminants), so the window stays responsive while it runs; its results replace the
        /// previous ones all at once on the calling thread, so a view never reads half of one pass and half of another.
        /// </summary>
        public async Task ApplyFiltersAsync(ParquetDataService parquetService)
        {
            if (_originalData == null)
            {

                return;
            }

            await _filterLock.WaitAsync();
            try
            {
                // The plate map is read from the database on the calling thread, once, before the snapshot.
                int plateQueries = 0;
                if (_selectedPlateIds.Count > 0 && (!_plateMappingLoaded || _rawFileToPlateId == null))
                {
                    await LoadPlateMappingAsync(parquetService);
                    plateQueries = parquetService == null ? 0 : 1;
                }

                var inputs = new PassInputs(
                    _originalData,
                    new HashSet<int>(_selectedPlateIds),
                    _rawFileToPlateId == null ? new Dictionary<string, int>() : new Dictionary<string, int>(_rawFileToPlateId),
                    plateQueries,
                    _proteinCutoff,
                    _upperProteinCutoff,
                    _contaminantRatioCutoff,
                    _originalData.TargetProteinRatioPerFile,
                    _storedExclusions,
                    _originalData.ContaminantIds == null
                        ? new HashSet<string>()
                        : new HashSet<string>(_originalData.ContaminantIds, _originalData.ContaminantIds.Comparer));

                // Timed from inside the lock, so a pass waiting for the previous one does not count that wait. HVP has
                // its own line.
                PassResult result;
                using (var perf = PerfLog.Stage("filter"))
                {
                    result = await Task.Run(() => RunStages(inputs));
                    perf.Detail = $"runs in={inputs.Original.RawFileNames.Count} out={result.Filtered?.RawFileNames.Count ?? 0}";
                }
                var hvp = await Task.Run(() => ComputeHvpResults(result.Filtered));

                _plateFilteredData = result.Plates;
                _proteinCutoffFilteredData = result.ProteinCutoff;
                _filteredData = result.Filtered;
                ContaminantRatioExcludedRuns = result.ContaminantOut;
                StoredExclusionExcludedRuns = result.StoredOut;
                _hvpResults = hvp;
            }
            finally
            {
                _filterLock.Release();
            }

            // Notify listeners outside the lock to avoid deadlocks with UI handlers
            FilteredDataChanged?.Invoke(this, EventArgs.Empty);
        }

        /// <summary>What one filter pass reads, taken when it starts; nothing of the service is read after.</summary>
        private sealed record PassInputs(
            ProteomicsData Original,
            HashSet<int> Plates,
            Dictionary<string, int> RunToPlate,
            int PlateQueries,
            int ProteinCutoff,
            int UpperProteinCutoff,
            double ContaminantCutoff,
            Dictionary<string, double> Ratios,
            Dictionary<string, string> Stored,
            HashSet<string> Contaminants);

        /// <summary>What the stages of one filter pass give.</summary>
        private sealed record PassResult(
            ProteomicsData Plates,
            ProteomicsData ProteinCutoff,
            ProteomicsData Filtered,
            HashSet<string> ContaminantOut,
            HashSet<string> StoredOut);

        /// <summary>The stages of a pass, in order, over its inputs alone (so it can run off the calling thread).</summary>
        private static PassResult RunStages(PassInputs inputs)
        {
            // Step 1: Filter by plates
            var plates = FilterByPlates(inputs);

            // Step 2: Filter by protein cutoff
            var proteinCutoff = FilterByProteinCutoff(plates, inputs.ProteinCutoff, inputs.UpperProteinCutoff);

            // Step 3: Filter by contaminant ratio cutoff
            var contaminantOut = new HashSet<string>();
            var filtered = FilterByContaminantRatio(proteinCutoff, inputs, contaminantOut);

            // Step 3b: Leave out the runs the project's database excludes
            var storedOut = new HashSet<string>(StringComparer.Ordinal);
            filtered = FilterByStoredExclusions(filtered, inputs.Stored, storedOut);

            // Step 4: Remove contaminant proteins from both datasets
            ExcludeContaminants(proteinCutoff, inputs.Contaminants);
            ExcludeContaminants(filtered, inputs.Contaminants);

            return new PassResult(plates, proteinCutoff, filtered, contaminantOut, storedOut);
        }

        /// <summary>
        /// Removes contaminant proteins from the filtered ProteinQuantMatrix.
        /// Contaminants are still used for ratio calculations but excluded from PCA, UMAP, classification, etc.
        /// </summary>
        private static void ExcludeContaminants(ProteomicsData data, HashSet<string> contaminants)
        {
            if (data == null || contaminants.Count == 0)
                return;

            int removed = 0;
            foreach (var contaminantId in contaminants)
            {
                if (data.ProteinQuantMatrix.Remove(contaminantId))
                    removed++;
            }

            if (removed > 0)
            {
                data.TotalProteinGroups = data.ProteinQuantMatrix.Count;

            }
        }

        /// <summary>
        /// Computes Highly Variable Proteins for the filtered data of a pass; null when there is nothing to rank or the
        /// ranking fails.
        /// </summary>
        private static List<HvpResult> ComputeHvpResults(ProteomicsData filtered)
        {
            if (filtered == null || filtered.ProteinQuantMatrix.Count == 0)
            {

                return null;
            }

            using var perf = PerfLog.Stage("hvp",
                $"runs={filtered.RawFileNames.Count} proteins={filtered.ProteinQuantMatrix.Count}");
            try
            {
                var hvpService = new HighlyVariableProteinsService();
                return hvpService.FindHighlyVariableProteins(
                    filtered.ProteinQuantMatrix,
                    nTopProteins: 2000,
                    loessSpan: 0.3,
                    minDetectionRate: 0.05,
                    minAbsoluteDetections: 20);
            }
            catch (Exception)
            {

                return null;
            }
        }

        /// <summary>
        /// Filters proteomics data to only include raw files from selected plates
        /// </summary>
        /// <summary>
        /// The runs of the selected plates, looked up in the run-to-plate map loaded with the data (the host reloads it
        /// after every load, so runs imported after the project was opened are in it). A pass makes no database query;
        /// only a pass that finds no map loaded reads it once. A run the map does not know is left out, as a run absent
        /// from the database was before. Writes a "plates" line to the timing log with the queries it made.
        /// </summary>
        private static ProteomicsData FilterByPlates(PassInputs inputs)
        {
            // If no plates selected, return empty data
            if (inputs.Plates.Count == 0)
            {

                return CreateEmptyProteomicsData();
            }

            using var perf = PerfLog.Stage("plates");
            var allRawFilesInPlates = new HashSet<string>();
            int mapped = 0;
            foreach (var run in inputs.Original.RawFileNames)
            {
                if (inputs.RunToPlate.TryGetValue(run, out int plateId))
                {
                    mapped++;
                    if (inputs.Plates.Contains(plateId))
                        allRawFilesInPlates.Add(run);
                }
            }

            perf.Detail = $"db-queries={inputs.PlateQueries} runs mapped={mapped} of {inputs.Original.RawFileNames.Count}";
            return FilterDataByRawFiles(inputs.Original, allRawFilesInPlates);
        }

        /// <summary>
        /// Filters proteomics data to exclude raw files below the protein cutoff
        /// </summary>
        private static ProteomicsData FilterByProteinCutoff(ProteomicsData data, int cutoff, int upperCutoff)
        {
            if (data == null)
                return null;

            // Get raw files that meet both lower and upper cutoffs (the excluded runs leave at the last stage)
            var passingRawFiles = data.ProteinCountPerFile
                .Where(kvp => kvp.Value >= cutoff
                    && (upperCutoff >= NoUpperProteinCutoff || kvp.Value <= upperCutoff))
                .Select(kvp => kvp.Key)
                .ToHashSet();



            return FilterDataByRawFiles(data, passingRawFiles);
        }

        /// <summary>
        /// Filters runs whose contaminant ratio exceeds the cutoff.
        /// Excluded runs are tracked in ContaminantRatioExcludedRuns so the UI can grey them out.
        /// Uses TargetProteinRatioPerFile from OriginalData (which stores ratios pre-filtering).
        /// </summary>
        private static ProteomicsData FilterByContaminantRatio(ProteomicsData data, PassInputs inputs, HashSet<string> excluded)
        {
            if (data == null || inputs.ContaminantCutoff >= 1.0)
                return data;

            // Use ratios from OriginalData since they're computed before any filtering
            var ratios = inputs.Ratios;
            if (ratios == null || ratios.Count == 0)
                return data;

            var passingRawFiles = new HashSet<string>();
            foreach (var rawFile in data.RawFileNames)
            {
                double ratio = ratios.TryGetValue(rawFile, out double r) ? r : 0;
                if (ratio <= inputs.ContaminantCutoff)
                    passingRawFiles.Add(rawFile);
                else
                    excluded.Add(rawFile);
            }



            return FilterDataByRawFiles(data, passingRawFiles);
        }

        /// <summary>
        /// A copy of <paramref name="source"/> holding only <paramref name="runs"/>, made the way every filter stage
        /// makes its copy (all proteins of those runs are kept).
        /// </summary>
        public ProteomicsData SubsetRuns(ProteomicsData source, IEnumerable<string> runs) =>
            FilterDataByRawFiles(source, new HashSet<string>(runs, StringComparer.Ordinal));

        /// <summary>
        /// One line naming the cells the filters keep and why, for reports: for example "filtered cohort: 57 of 113
        /// runs (plates: 1 of 1 ticked; protein groups 1500 or more; contaminant ratio not filtered; 0 runs excluded
        /// by hand)". Empty before any filter pass.
        /// </summary>
        public string DescribeCohort()
        {
            if (_originalData == null || _filteredData == null)
                return string.Empty;

            var inv = System.Globalization.CultureInfo.InvariantCulture;
            int plateCount = _plateIdToName?.Count ?? 0;
            string plates = plateCount > 0
                ? string.Format(inv, "plates: {0} of {1} ticked", _selectedPlateIds.Count, plateCount)
                : string.Format(inv, "plates: {0} ticked", _selectedPlateIds.Count);
            string proteins = _upperProteinCutoff >= NoUpperProteinCutoff
                ? string.Format(inv, "protein groups {0} or more", _proteinCutoff)
                : string.Format(inv, "protein groups {0} or more and {1} or fewer", _proteinCutoff, _upperProteinCutoff);
            string contaminants = _contaminantRatioCutoff >= 1.0
                ? "contaminant ratio not filtered"
                // In full (round-trip): the slider gives a continuous cutoff and the filter compares it unrounded.
                : string.Format(inv, "contaminant ratio {0} or less ({1} runs above it)",
                    _contaminantRatioCutoff.ToString("R", inv), ContaminantRatioExcludedRuns.Count);
            var loaded = new HashSet<string>(_originalData.RawFileNames, StringComparer.Ordinal);
            int byHand = _storedExclusions.Keys.Count(loaded.Contains);

            return string.Format(inv, "filtered cohort: {0} of {1} runs ({2}; {3}; {4}; {5} runs excluded by hand)",
                _filteredData.RawFileNames.Count, _originalData.RawFileNames.Count, plates, proteins, contaminants, byHand);
        }

        /// <summary>
        /// Leaves out the runs the project's database excludes, and records which runs of this pass that were.
        /// </summary>
        private static ProteomicsData FilterByStoredExclusions(ProteomicsData data, Dictionary<string, string> stored, HashSet<string> removed)
        {
            if (data != null && stored.Count > 0)
                foreach (string run in data.RawFileNames)
                    if (stored.ContainsKey(run))
                        removed.Add(run);
            if (data == null || removed.Count == 0)
                return data;
            return FilterDataByRawFiles(data, new HashSet<string>(data.RawFileNames.Where(r => !removed.Contains(r)), StringComparer.Ordinal));
        }

        /// <summary>
        /// Filters proteomics data to only include specific raw files
        /// </summary>
        private static ProteomicsData FilterDataByRawFiles(ProteomicsData source, HashSet<string> allowedRawFiles)
        {
            var filtered = new ProteomicsData
            {
                RawFileNames = source.RawFileNames.Where(rf => allowedRawFiles.Contains(rf)).ToList(),
                ProteinCountPerFile = source.ProteinCountPerFile
                    .Where(kvp => allowedRawFiles.Contains(kvp.Key))
                    .ToDictionary(kvp => kvp.Key, kvp => kvp.Value),
                PeptideCountPerFile = source.PeptideCountPerFile
                    .Where(kvp => allowedRawFiles.Contains(kvp.Key))
                    .ToDictionary(kvp => kvp.Key, kvp => kvp.Value),
                TotalIonCurrentPerFile = source.TotalIonCurrentPerFile
                    .Where(kvp => allowedRawFiles.Contains(kvp.Key))
                    .ToDictionary(kvp => kvp.Key, kvp => kvp.Value),
                TargetProteinRatioPerFile = source.TargetProteinRatioPerFile
                    .Where(kvp => allowedRawFiles.Contains(kvp.Key))
                    .ToDictionary(kvp => kvp.Key, kvp => kvp.Value),
                BiologicalConditionPerFile = source.BiologicalConditionPerFile
                    .Where(kvp => allowedRawFiles.Contains(kvp.Key))
                    .ToDictionary(kvp => kvp.Key, kvp => kvp.Value),
                ProteinToGeneMap = new Dictionary<string, string>(source.ProteinToGeneMap),
                ProteinQuantMatrix = new Dictionary<string, Dictionary<string, double>>(),
                ContaminantIds = new HashSet<string>(source.ContaminantIds, StringComparer.OrdinalIgnoreCase),
                IsGeneMatrix = source.IsGeneMatrix, // preserve the gene-matrix flag through filtering (drives the axis relabel)
                // The per-run identification lists (shared arrays, not copies), so the filtered data can still report
                // distinct counts over its own runs, also after a second filter stage.
                ProteinsPerFile = source.ProteinsPerFile
                    .Where(kvp => allowedRawFiles.Contains(kvp.Key))
                    .ToDictionary(kvp => kvp.Key, kvp => kvp.Value),
                PeptidesPerFile = source.PeptidesPerFile
                    .Where(kvp => allowedRawFiles.Contains(kvp.Key))
                    .ToDictionary(kvp => kvp.Key, kvp => kvp.Value),
                PeptideProteinGroupsPerFile = source.PeptideProteinGroupsPerFile
                    .Where(kvp => allowedRawFiles.Contains(kvp.Key))
                    .ToDictionary(kvp => kvp.Key, kvp => kvp.Value)
            };

            // Filter protein quant matrix
            foreach (var protein in source.ProteinQuantMatrix)
            {
                var filteredRawFiles = protein.Value
                    .Where(kvp => allowedRawFiles.Contains(kvp.Key))
                    .ToDictionary(kvp => kvp.Key, kvp => kvp.Value);

                if (filteredRawFiles.Count > 0)
                {
                    filtered.ProteinQuantMatrix[protein.Key] = filteredRawFiles;
                }
            }

            // Update totals
            filtered.TotalRawFiles = filtered.RawFileNames.Count;
            filtered.TotalProteinGroups = filtered.ProteinQuantMatrix.Count;
            // Distinct peptides of the runs kept. It was the source's whole-dataset count, so it ignored the filter, and
            // after a second filter stage (whose source is a filtered copy without that set) it was 0.
            filtered.TotalPeptides = filtered.CountDistinctAcrossRuns(filtered.RawFileNames).Peptides
                                     ?? source.AllPeptideSequences.Count;

            return filtered;
        }

        /// <summary>
        /// Creates an empty ProteomicsData object
        /// </summary>
        private static ProteomicsData CreateEmptyProteomicsData()
        {
            return new ProteomicsData
            {
                RawFileNames = new List<string>(),
                ProteinCountPerFile = new Dictionary<string, int>(),
                PeptideCountPerFile = new Dictionary<string, int>(),
                TotalIonCurrentPerFile = new Dictionary<string, double>(),
                TargetProteinRatioPerFile = new Dictionary<string, double>(),
                BiologicalConditionPerFile = new Dictionary<string, string>(),
                ProteinQuantMatrix = new Dictionary<string, Dictionary<string, double>>(),
                ProteinToGeneMap = new Dictionary<string, string>(),
                TotalRawFiles = 0,
                TotalProteinGroups = 0,
                TotalPeptides = 0,
                ContaminantIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            };
        }

        public void Clear()
        {
            _originalData = null;
            _plateFilteredData = null;
            _proteinCutoffFilteredData = null;
            _filteredData = null;
            _rawFileToPlateId = null;
            _plateIdToName = null;
            _hvpResults = null;
            _selectedPlateIds = new List<int>();
            _proteinCutoff = DefaultProteinCutoff;
            _upperProteinCutoff = NoUpperProteinCutoff;
            _contaminantRatioCutoff = 1.0;
            ContaminantRatioExcludedRuns = new HashSet<string>();
            _storedExclusions = new Dictionary<string, string>(StringComparer.Ordinal);
            StoredExclusionExcludedRuns = new HashSet<string>();
        }
    }
}