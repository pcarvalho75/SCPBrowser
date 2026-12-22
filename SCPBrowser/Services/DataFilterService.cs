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

        /// <summary>
        /// Takes excluded runs back into the analyses: every one, whatever it was excluded for, or with
        /// <paramref name="onlyReason"/> those excluded for that reason alone.
        /// </summary>
        public async Task ClearExclusionsAsync(ProjectDatabaseService database, string? onlyReason = null)
        {
            ArgumentNullException.ThrowIfNull(database);
            await database.ClearExcludedRunsAsync(onlyReason);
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
            _dataGeneration++;   // a pass started on the data before publishes nothing
        }

        // Bumped whenever the loaded data is replaced or cleared; a pass publishes only if it is unchanged.
        private long _dataGeneration;

        // Let a test change the loaded data at the moment a pass's stages start, and close the project at the moment the
        // plate map's query has answered, on the thread each runs on.
        private Action _beforeStagesForTest;
        private Action _afterPlateQueryForTest;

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

            // Read into maps of its own and put in place at the end, and only if the data is still the data it was read
            // for: a close (or another load) while the database answers must not have a map filled under it.
            long generation = _dataGeneration;
            var runToPlate = new Dictionary<string, int>();
            var plateNames = new Dictionary<int, string>();

            if (parquetService == null)
            {
                _rawFileToPlateId = runToPlate;
                _plateIdToName = plateNames;
                return;
            }

            var rawFiles = await parquetService.GetRawFilesAsync().ConfigureAwait(false);
            _afterPlateQueryForTest?.Invoke();
            foreach (var rf in rawFiles)
            {
                if (rf.PlateId.HasValue)
                {
                    runToPlate[rf.RawFileName] = rf.PlateId.Value;
                }
            }

            // Load plate names if plate service is provided
            if (plateService != null)
            {
                var plates = await plateService.GetPlatesAsync().ConfigureAwait(false);
                foreach (var plate in plates)
                {
                    plateNames[plate.PlateId] = plate.PlateName;
                }
            }

            if (generation != _dataGeneration)
                return;
            _rawFileToPlateId = runToPlate;
            _plateIdToName = plateNames;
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
            var original = _originalData;
            long generation = _dataGeneration;
            if (original == null)
            {

                return;
            }

            bool published = false;
            await _filterLock.WaitAsync();
            try
            {
                // A pass that waited behind another may find the project closed or other data loaded: it does nothing.
                if (generation != _dataGeneration)
                    return;

                // The plate map is read from the database on the calling thread, once, before the snapshot.
                int plateQueries = 0;
                if (_selectedPlateIds.Count > 0 && (!_plateMappingLoaded || _rawFileToPlateId == null))
                {
                    await LoadPlateMappingAsync(parquetService);
                    plateQueries = parquetService == null ? 0 : 1;
                    if (generation != _dataGeneration)
                        return;
                }

                // The contaminant ratios and ids are copied here, once: the stages filter by these copies and the copies
                // they make carry them, whatever the window gives the loaded data while the pass runs.
                var inputs = new PassInputs(
                    original,
                    new HashSet<int>(_selectedPlateIds),
                    _rawFileToPlateId == null ? new Dictionary<string, int>() : new Dictionary<string, int>(_rawFileToPlateId),
                    plateQueries,
                    _proteinCutoff,
                    _upperProteinCutoff,
                    _contaminantRatioCutoff,
                    original.TargetProteinRatioPerFile == null
                        ? new Dictionary<string, double>()
                        : new Dictionary<string, double>(original.TargetProteinRatioPerFile),
                    _storedExclusions,
                    original.ContaminantIds == null
                        ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                        : new HashSet<string>(original.ContaminantIds, original.ContaminantIds.Comparer),
                    _beforeStagesForTest);

                // Timed from inside the lock, so a pass waiting for the previous one does not count that wait. HVP has
                // its own line.
                PassResult result;
                using (var perf = PerfLog.Stage("filter"))
                {
                    long allocatedBefore = GC.GetTotalAllocatedBytes(precise: false);
                    result = await Task.Run(() => RunStages(inputs));
                    // Allocated in the whole process while the stages ran: the copies of the pass, and anything else that
                    // ran at the same time.
                    long allocatedMb = (GC.GetTotalAllocatedBytes(precise: false) - allocatedBefore) / (1024 * 1024);
                    perf.Detail = $"runs in={inputs.Original.RawFileNames.Count} out={result.Filtered?.RawFileNames.Count ?? 0} allocated={allocatedMb} MB";
                }
                var hvp = await Task.Run(() => ComputeHvpResults(result.Filtered));

                // The project was closed, or other data loaded, while the pass ran: its results belong to nothing now.
                if (generation != _dataGeneration)
                    return;

                _plateFilteredData = result.Plates;
                _proteinCutoffFilteredData = result.ProteinCutoff;
                _filteredData = result.Filtered;
                ContaminantRatioExcludedRuns = result.ContaminantOut;
                StoredExclusionExcludedRuns = result.StoredOut;
                _hvpResults = hvp;
                published = true;
            }
            finally
            {
                _filterLock.Release();
            }

            // Notify listeners outside the lock to avoid deadlocks with UI handlers
            if (published)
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
            HashSet<string> Contaminants,
            Action BeforeStages);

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
            inputs.BeforeStages?.Invoke();

            // The runs of each stage are worked out first; then each stage's copy is made once, straight from the loaded
            // data for its runs, never as a copy of a copy. With no plate ticked the later stages copy the empty data, as
            // the plate stage gives it.
            // Step 1: Filter by plates
            var plates = FilterByPlates(inputs);
            var source = inputs.Plates.Count == 0 ? plates : inputs.Original;
            var ratios = inputs.Plates.Count == 0 ? plates.TargetProteinRatioPerFile : inputs.Ratios;
            var contaminants = inputs.Plates.Count == 0 ? plates.ContaminantIds : inputs.Contaminants;

            // Step 2: Filter by protein cutoff
            var cutoffRuns = ProteinCutoffRuns(plates, inputs.ProteinCutoff, inputs.UpperProteinCutoff);

            // Step 3: Filter by contaminant ratio cutoff (on only with a cutoff below 1 and ratios to compare)
            bool contaminantStageOn = inputs.ContaminantCutoff < 1.0 && inputs.Ratios != null && inputs.Ratios.Count > 0;
            var contaminantOut = new HashSet<string>();
            if (contaminantStageOn)
                foreach (string run in source.RawFileNames)
                    if (cutoffRuns.Contains(run) && (inputs.Ratios.TryGetValue(run, out double ratio) ? ratio : 0) > inputs.ContaminantCutoff)
                        contaminantOut.Add(run);

            // Step 3b: Leave out the runs the project's database excludes
            var storedOut = new HashSet<string>(StringComparer.Ordinal);
            if (inputs.Stored.Count > 0)
                foreach (string run in source.RawFileNames)
                    if (cutoffRuns.Contains(run) && !contaminantOut.Contains(run) && inputs.Stored.ContainsKey(run))
                        storedOut.Add(run);

            // The copies. The filtered data is the protein-cutoff copy itself when neither later stage ran, as before.
            var proteinCutoff = FilterDataByRawFiles(source, cutoffRuns, ratios, contaminants, peptideFallback: plates);
            var filtered = !contaminantStageOn && storedOut.Count == 0
                ? proteinCutoff
                : FilterDataByRawFiles(source,
                    new HashSet<string>(cutoffRuns.Where(r => !contaminantOut.Contains(r) && !storedOut.Contains(r))),
                    ratios, contaminants, peptideFallback: plates);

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
                    // A protein group identified without a value has no variance to rank.
                    filtered.ProteinQuantMatrix.Where(row => row.Value.Count > 0).ToDictionary(row => row.Key, row => row.Value),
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
            return FilterDataByRawFiles(inputs.Original, allRawFilesInPlates, inputs.Ratios, inputs.Contaminants);
        }

        /// <summary>
        /// Filters proteomics data to exclude raw files below the protein cutoff
        /// </summary>
        private static HashSet<string> ProteinCutoffRuns(ProteomicsData data, int cutoff, int upperCutoff)
        {
            // Runs that meet both lower and upper cutoffs (the excluded runs leave at the last stage)
            return data.ProteinCountPerFile
                .Where(kvp => kvp.Value >= cutoff
                    && (upperCutoff >= NoUpperProteinCutoff || kvp.Value <= upperCutoff))
                .Select(kvp => kvp.Key)
                .ToHashSet();
        }

        /// <summary>
        /// A copy of <paramref name="source"/> holding only <paramref name="runs"/>, made the way every filter stage
        /// makes its copy (all proteins of those runs are kept).
        /// </summary>
        public ProteomicsData SubsetRuns(ProteomicsData source, IEnumerable<string> runs) =>
            FilterDataByRawFiles(source, new HashSet<string>(runs, StringComparer.Ordinal), source.TargetProteinRatioPerFile, source.ContaminantIds);

        /// <summary>
        /// One line naming the cells the filters keep and why, for reports: for example "filtered cohort: 57 of 113
        /// runs (plates: 1 of 1 ticked; protein groups 1500 or more; contaminant ratio not filtered; 3 runs excluded:
        /// 2 "cellenONE QC: discarded", 1 "excluded by hand", 1 of them already left out by the filters before)". Empty
        /// before any filter pass.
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
            return string.Format(inv, "filtered cohort: {0} of {1} runs ({2}; {3}; {4}; {5})",
                _filteredData.RawFileNames.Count, _originalData.RawFileNames.Count, plates, proteins, contaminants,
                DescribeExclusions(_storedExclusions.Where(run => loaded.Contains(run.Key)).ToList(), StoredExclusionExcludedRuns));
        }

        /// <summary>
        /// The runs the project excludes, counted by the reason recorded for them, and how many of them an earlier filter had
        /// left out already (<paramref name="leftOutHere"/> are the ones it had not).
        /// </summary>
        private static string DescribeExclusions(IReadOnlyCollection<KeyValuePair<string, string>> excluded, IReadOnlySet<string> leftOutHere)
        {
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            string count = string.Format(inv, "{0} {1} excluded", excluded.Count, excluded.Count == 1 ? "run" : "runs");
            if (excluded.Count == 0)
                return count;
            var reasons = excluded.GroupBy(run => run.Value, StringComparer.Ordinal)
                .OrderByDescending(group => group.Count()).ThenBy(group => group.Key, StringComparer.Ordinal)
                .Select(group => string.Format(inv, "{0} {1}", group.Count(), group.Key.Length == 0 ? "with no reason recorded" : $"\"{group.Key}\""));
            int earlier = excluded.Count(run => !leftOutHere.Contains(run.Key));
            return $"{count}: {string.Join(", ", reasons)}"
                + (earlier > 0 ? string.Format(inv, ", {0} of them already left out by the filters before", earlier) : "");
        }

        /// <summary>
        /// Filters proteomics data to only include specific raw files
        /// </summary>
        private static ProteomicsData FilterDataByRawFiles(ProteomicsData source, HashSet<string> allowedRawFiles,
            Dictionary<string, double> ratios, HashSet<string> contaminants, ProteomicsData peptideFallback = null)
        {
            // Each map is copied in the source's order with room for the runs kept, so a copy never grows and rehashes.
            int kept = source.RawFileNames.Count(allowedRawFiles.Contains);
            Dictionary<string, T> Kept<T>(Dictionary<string, T> map)
            {
                var copy = new Dictionary<string, T>(Math.Min(kept, map.Count));
                foreach (var entry in map)
                    if (allowedRawFiles.Contains(entry.Key))
                        copy.Add(entry.Key, entry.Value);
                return copy;
            }

            var filtered = new ProteomicsData
            {
                RawFileNames = source.RawFileNames.Where(rf => allowedRawFiles.Contains(rf)).ToList(),
                ProteinCountPerFile = Kept(source.ProteinCountPerFile),
                PeptideCountPerFile = Kept(source.PeptideCountPerFile),
                TotalIonCurrentPerFile = Kept(source.TotalIonCurrentPerFile),
                TargetProteinRatioPerFile = Kept(ratios),
                ProteinSignalPerFile = Kept(source.ProteinSignalPerFile),
                BiologicalConditionPerFile = Kept(source.BiologicalConditionPerFile),
                ProteinToGeneMap = new Dictionary<string, string>(source.ProteinToGeneMap),
                ProteinQuantMatrix = new Dictionary<string, Dictionary<string, double>>(source.ProteinQuantMatrix.Count),
                ContaminantIds = new HashSet<string>(contaminants, StringComparer.OrdinalIgnoreCase),
                IsGeneMatrix = source.IsGeneMatrix, // preserve the gene-matrix flag through filtering (drives the axis relabel)
                // The per-run identification lists (shared arrays, not copies), so the filtered data can still report
                // distinct counts over its own runs, also after a second filter stage.
                ProteinsPerFile = Kept(source.ProteinsPerFile),
                PeptidesPerFile = Kept(source.PeptidesPerFile),
                PeptideProteinGroupsPerFile = Kept(source.PeptideProteinGroupsPerFile),
                // What the numbers are stays with the runs that are kept. A plate or a cutoff must not forget the
                // filter, the protein-value label or which identifications Parallax added.
                IdentificationFilter = source.IdentificationFilter,
                ProteinQuantityLabel = source.ProteinQuantityLabel,
                ParallaxAddedPerFile = Kept(source.ParallaxAddedPerFile),
                ParallaxExcludedRuns = new HashSet<string>(
                    source.ParallaxExcludedRuns.Where(allowedRawFiles.Contains), StringComparer.Ordinal),
                FilterRecordPerFile = Kept(source.FilterRecordPerFile),
            };

            // The proteins of the runs kept, in the source's order: with a value there, or identified there without one.
            var rows = source.ProteinQuantMatrix.Select(row => (Protein: row.Key, Values: Kept(row.Value))).ToList();
            var identified = source.IdentifiedIn(filtered.RawFileNames, rows.Where(row => row.Values.Count == 0).Select(row => row.Protein));
            foreach (var (protein, values) in rows)
                if (values.Count > 0 || identified.Contains(protein))
                    filtered.ProteinQuantMatrix[protein] = values;

            // Update totals
            filtered.TotalRawFiles = filtered.RawFileNames.Count;
            filtered.TotalProteinGroups = filtered.ProteinQuantMatrix.Count;
            // Distinct peptides of the runs kept. It was the source's whole-dataset count, so it ignored the filter, and
            // after a second filter stage (whose source is a filtered copy without that set) it was 0.
            filtered.TotalPeptides = filtered.CountDistinctAcrossRuns(filtered.RawFileNames).Peptides
                                     ?? (peptideFallback ?? source).AllPeptideSequences.Count;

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

        /// <summary>
        /// Drops the loaded data and every stage built from it, so no run is held anywhere, and keeps the open project's
        /// settings: the cutoffs, the selected plates, the plate map and the stored exclusions. A pass still running or
        /// waiting publishes nothing. Raises <see cref="FilteredDataChanged"/>, so what follows the filtered data learns
        /// there is none. What a load that found no data or failed leaves.
        /// </summary>
        public void ClearData()
        {
            _originalData = null;
            _dataGeneration++;   // a pass still running or waiting publishes nothing
            _plateFilteredData = null;
            _proteinCutoffFilteredData = null;
            _filteredData = null;
            _hvpResults = null;
            ContaminantRatioExcludedRuns = new HashSet<string>();
            StoredExclusionExcludedRuns = new HashSet<string>();
            FilteredDataChanged?.Invoke(this, EventArgs.Empty);
        }

        public void Clear()
        {
            _originalData = null;
            _dataGeneration++;   // a pass still running or waiting publishes nothing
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