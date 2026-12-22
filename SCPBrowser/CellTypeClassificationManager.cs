using SCPBrowser.Services;
using System;
using System.Diagnostics;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace SCPBrowser
{
    /// <summary>
    /// Manages transcriptomic reference data and cell type classification for proteomics runs
    /// Handles database loading, predictions, caching, and persistence
    /// </summary>
    public class CellTypeClassificationManager
    {
        private readonly ReferenceDataService _referenceService;
        private TranscriptomicDatabase _database;
        private IClassifier _classifier;
        private Dictionary<string, CellTypePredictionResult> _cachedPredictions;
        // The in-memory cache is only valid for the (import, method) it was computed for. This manager is a
        // session-lifetime singleton reused across project opens, so without these keys a cache built for project A
        // (or a different method) would be served for project B — showing the wrong cell-type calls.
        private int _cachedImportId = -1;
        private string _cachedMethod;

        // import_id is a per-database AUTOINCREMENT, so project A and project B both have import 1. Keying the
        // cache on (importId, method) alone therefore COLLIDES across projects and can serve A's predictions for
        // B. The reference source path disambiguates them.
        private string _cachedProjectPath;

        /// <summary>
        /// Raised by every classification pass when it starts, by a change of method and by a reference load. A pass
        /// that finds it raised since it started has been overtaken: it stores nothing and does not become current.
        /// </summary>
        private long _passVersion;

        /// <summary>One pass at a time checks that it is current, stores its rows and becomes the cache.</summary>
        private readonly SemaphoreSlim _storeGate = new SemaphoreSlim(1, 1);

        /// <summary>
        /// Path of the reference database currently loaded into <see cref="_database"/>, or null if none. This
        /// manager is a session-lifetime singleton reused across project opens, so the loaded reference must be
        /// identified by WHERE IT CAME FROM - otherwise opening a second project keeps the first project's
        /// reference and classifies the new project's cells against it.
        /// </summary>
        public string LoadedReferencePath { get; private set; }

        public bool IsLoaded => _database != null;
        public TranscriptomicDatabase Database => _database;

        /// <summary>
        /// The reference whose last load failed, and why, or null when the last load did not fail. A failed load leaves
        /// no reference loaded, so the classification can say why it cannot run instead of asking for an import.
        /// </summary>
        public (string Path, string Reason)? LastLoadFailure { get; private set; }

        /// <summary>Raised by every reference load; a load that ends after a later one began assigns nothing.</summary>
        private long _loadVersion;

        /// <summary>
        /// Whether the loaded reference is the one stored in <paramref name="projectDatabasePath"/>: a reference is only
        /// ever used for the project it was loaded from.
        /// </summary>
        public bool HoldsReferenceOf(string projectDatabasePath) =>
            IsLoaded && SameFile(LoadedReferencePath, projectDatabasePath);

        private const string AnotherProjectsReference =
            "The loaded reference belongs to another project. Open the project again to load its own reference.";

        /// <summary>Refuses to use the loaded reference for <paramref name="projectDatabasePath"/> when it is another project's (null: no check).</summary>
        private void ThrowIfAnotherProjectsReference(string projectDatabasePath)
        {
            if (projectDatabasePath != null && !HoldsReferenceOf(projectDatabasePath))
                throw new InvalidOperationException(AnotherProjectsReference);
        }

        private static bool SameFile(string a, string b)
        {
            if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b)) return false;
            try { return string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase); }
            catch (Exception) { return string.Equals(a, b, StringComparison.OrdinalIgnoreCase); }
        }
        public bool HasPredictions => _cachedPredictions != null && _cachedPredictions.Count > 0;
        public bool IsReady => IsLoaded && _classifier != null;

        /// <summary>"Profile" (profile correlation), "Quantitative" (QScore) or "Standard" (shipped CellTypePredictor),
        /// as <see cref="ClassifierMethods"/> names them. Set from the project setting before classifying; changing it
        /// rebuilds the active classifier over the loaded reference.</summary>
        public string ClassificationMethod { get; private set; } = "Standard";

        public CellTypeClassificationManager()
        {
            _referenceService = new ReferenceDataService();
        }

        /// <summary>Selects the classifier method and rebuilds it over the loaded reference (no-op if unchanged).</summary>
        public void SetClassificationMethod(string method)
        {
            method = ClassifierMethods.Normalize(method, ClassifierMethods.Standard);
            if (method == ClassificationMethod && _classifier != null) return;

            if (_database != null)
            {
                // Build into a local first so a failed build can never leave ClassificationMethod and _classifier
                // out of sync (label "Quantitative" while a Standard classifier is actually running). Reflect the
                // ACTUAL method built — a <2-class reference falls the redesign back to Standard.
                var built = BuildClassifier(method);
                if (built == null) return;               // keep the current, working classifier on failure
                _classifier = built;
                ClassificationMethod = built.MethodName;
            }
            else
            {
                ClassificationMethod = method;            // no reference yet — build when it loads
            }
            _cachedPredictions = null;                    // cached calls were produced by the previous method
            Interlocked.Increment(ref _passVersion);      // a pass still running for the previous method is overtaken
        }

        private IClassifier BuildClassifier(string method)
        {
            try
            {
                // The Profile and QScore classifiers require at least two reference classes; a degenerate single-class
                // reference transparently falls back to Standard (which tolerates it) rather than throwing.
                return ClassifierMethods.Create(method, _database);
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// Loads transcriptomic database from file
        /// </summary>
        public async Task LoadDatabaseAsync(string databasePath)
        {
            // The previous reference, its classifier, the cache built against it and any pass still running with it are
            // dropped before the new one is read, so a load that fails leaves nothing loaded: never the previous
            // project's reference for the new project. This manager outlives a single project.
            long load = Interlocked.Increment(ref _loadVersion);
            _database = null;
            _classifier = null;
            LoadedReferencePath = null;
            LastLoadFailure = null;
            Interlocked.Increment(ref _passVersion);      // a pass still running against the previous reference is overtaken
            _cachedPredictions = null;
            _cachedImportId = -1;
            _cachedMethod = null;
            _cachedProjectPath = null;
            _cachedData = null;
            _cachedParameters = null;

            TranscriptomicDatabase loaded;
            try
            {
                if (!File.Exists(databasePath))
                    throw new FileNotFoundException("Reference database not found", databasePath);
                loaded = await _referenceService.LoadTranscriptomicDataAsync(databasePath);
            }
            catch (Exception ex)
            {
                if (Interlocked.Read(ref _loadVersion) == load)
                    LastLoadFailure = (databasePath, ex.Message);
                throw;
            }
            // A later load started while this one read its file: that one decides what is loaded.
            if (Interlocked.Read(ref _loadVersion) != load)
                return;
            _database = loaded;

            // Null means the database exists but has no reference profiles imported yet — normal initial state
            if (_database == null)
            {
                _classifier = null;
                LoadedReferencePath = null;
                return;
            }

            LoadedReferencePath = databasePath;
            _classifier = BuildClassifier(ClassificationMethod);


        }

        private (TranscriptomicDatabase Reference, ReferenceScale Scale) _referenceScale;

        /// <summary>
        /// Puts Profile results on the reference's own scale: a call's confidence becomes the percentile of its decision
        /// margin among the margins the call's own reference cells reach, and a cell whose correlation with its call ranks
        /// at or below the not-in-reference threshold among that class's reference cells is called Unassigned (its scores
        /// keep the class it resembles most first). The raw decision margin and every class's correlation stay as
        /// computed. Without a scale (a reference given as profiles) nothing changes: the confidence stays the raw margin.
        /// </summary>
        public static void ApplyReferenceScale(IDictionary<string, CellTypePredictionResult> predictions, ReferenceScale scale)
        {
            if (scale == null || predictions == null) return;
            foreach (var result in predictions.Values)
            {
                if (result?.TopCellType == null || result.TopScore == null
                    || !string.Equals(result.ScorerMethod, ClassifierMethods.Profile, StringComparison.OrdinalIgnoreCase))
                    continue;
                string call = result.TopCellType;
                double percentile = scale.MarginPercentile(call, result.DecisionMargin);
                if (!double.IsNaN(percentile))
                {
                    result.MarginPercentile = percentile;
                    result.Confidence = percentile;
                }
                if (scale.IsNotInReference(call, result.TopScore.SpearmanCorrelation))
                    result.TopCellType = CellTypePredictionResult.Unassigned;
            }
            RankAgainstReference(predictions, scale);
        }

        /// <summary>
        /// Sets on each Profile result the rank of its correlation with its best class among that class's reference cells
        /// (<see cref="CellTypePredictionResult.UnlikeReferenceRank"/> of <see cref="CellTypePredictionResult.UnlikeReferenceOf"/>),
        /// from the reference's own scale: what the hover says of a cell unlike the reference. Changes no label and no
        /// stored value; without a scale nothing is set.
        /// </summary>
        public static void RankAgainstReference(IDictionary<string, CellTypePredictionResult> predictions, ReferenceScale scale)
        {
            if (scale == null || predictions == null) return;
            foreach (var result in predictions.Values)
            {
                if (result == null || !string.Equals(result.ScorerMethod, ClassifierMethods.Profile, StringComparison.OrdinalIgnoreCase))
                    continue;
                var (best, score) = ClassifierMethods.BestClass(result);
                int n = best == null || score == null ? 0 : scale.HeldOutCorrelations(best);
                double p = n == 0 ? double.NaN : scale.NotInReferenceP(best, score.SpearmanCorrelation);
                if (double.IsNaN(p)) continue;
                result.UnlikeReferenceOf = n + 1;
                result.UnlikeReferenceRank = (int)Math.Round(p * (n + 1));
            }
        }

        /// <summary>
        /// The reference's own scale for the Profile classifier: the held-out cells kept with the reference since it was
        /// built from the same values as its profiles (<see cref="ReferenceScale.FromHeldOut"/>). It is never rebuilt
        /// from the data being classified, whose values can have changed under the same run names since. Null for a
        /// reference without kept cells (given as profiles, or stored before the scale was kept): the raw margin stays.
        /// Made once per reference.
        /// </summary>
        public ReferenceScale ReferenceScaleOf(TranscriptomicDatabase reference)
        {
            var cached = _referenceScale;
            if (cached.Reference != null && ReferenceEquals(cached.Reference, reference))
                return cached.Scale;
            var scale = reference?.HeldOutCells is { Count: > 0 } cells ? ReferenceScale.FromHeldOut(cells) : null;
            _referenceScale = (reference, scale);
            return scale;
        }

        /// <summary>
        /// The cell-type calls of the project for the runs of <paramref name="proteomicsData"/>. A stored call is never
        /// replaced here unless <paramref name="forceRecompute"/> asks for it: calls the project holds are given as they are
        /// stored, whatever they were made from, and each says why a pass would make it otherwise now
        /// (<see cref="CellTypePredictionResult.MadeOtherwise"/>). Cells without a call are classified and stored beside them,
        /// but only with calls of one kind: when the stored ones were made otherwise, the others are left without a call.
        /// </summary>
        /// <param name="forceRecompute">If true, every run is classified again and the new calls replace the stored ones,
        /// which the project keeps as an earlier set (<see cref="EarlierCallsService"/>)</param>
        /// <param name="excludedCellTypes">Cell types to exclude from classification</param>
        /// <param name="loadedRuns">Every run the open loaded, classified or not (a negative control left out of the
        /// analysis was loaded). A stored label of a project run outside it belongs to an import that was not loaded,
        /// its file missing: that label is neither served nor erased, so it is there again when the file is back. Null:
        /// every stored run counts as loaded.</param>
        /// <param name="storedOnly">True for an open, a reload or a change of view: nothing is computed and nothing is
        /// written, and runs without a stored call are left out.</param>
        /// <param name="appendRuns">When an import triggers the request, only the runs of that import can get a new call.</param>
        public async Task<Dictionary<string, CellTypePredictionResult>> GetOrComputePredictionsAsync(
            ProteomicsData proteomicsData,
            string projectDatabasePath,
            int importId,
            IProgressReporter progressReporter = null,
            Dictionary<string, HashSet<string>> keyMarkers = null,
            bool forceRecompute = false,
            HashSet<string> excludedCellTypes = null,
            Dictionary<string, double> priorWeights = null,
            IReadOnlyDictionary<string, Dictionary<string, MarkerDeclaration>> markerOptions = null,
            IEnumerable<string> loadedRuns = null,
            bool storedOnly = false,
            IReadOnlySet<string> appendRuns = null)
        {
            if (proteomicsData == null)
                throw new ArgumentNullException(nameof(proteomicsData));
            forceRecompute = forceRecompute && !storedOnly;
            var requestedRuns = new HashSet<string>(proteomicsData.RawFileNames, StringComparer.Ordinal);
            var loaded = loadedRuns == null ? null : new HashSet<string>(loadedRuns, StringComparer.Ordinal);

            // 0. Resolve the active classification method from the project. An explicit setting always wins; with no
            //    setting, a project that ALREADY has classifications keeps the method that produced them (opening it
            //    never silently re-runs the classifier) while a project with none uses the default, Profile
            //    (ProjectClassificationMethod). Each read is guarded independently so a transient failure of one doesn't
            //    lose the other.
            string setting = null;
            try { setting = await new Services.ProjectDatabaseService(projectDatabasePath).GetSettingAsync("classification_method", null); }
            catch { /* setting unreadable: the stored method below is tried */ }

            if (!string.IsNullOrEmpty(setting))
            {
                SetClassificationMethod(setting);
            }
            else
            {
                // The method of the stored classifications (marker assignments do not count: no profile method made
                // them), QScore for rows that name none, else the default.
                string resolved = null;
                try { resolved = await Services.ProjectClassificationMethod.FromStoredAsync(projectDatabasePath); }
                catch { /* stored method unreadable: leave the current method unchanged (conservative) */ }

                if (resolved != null) SetClassificationMethod(resolved);
            }

            // One input for the profile classifier and the marker panels: the protein groups the project marks as
            // contaminants are left out of what the classifier reads, as the marker panels leave them out. The run
            // fingerprints are made from that input, so a change of the list is a change of the input.
            var original = proteomicsData;
            var contaminants = await new CellTypeClassificationService(projectDatabasePath).GetAppliedContaminantsAsync();
            proteomicsData = WithoutProteinGroups(original, contaminants);
            string contaminantKey = string.Join("\n", contaminants.OrderBy(c => c, StringComparer.OrdinalIgnoreCase));

            // The parameters a pass would run with now (the method and its settings, key markers, priors, exclusions):
            // a stored or cached call is served only for these.
            long lookupVersion = Interlocked.Read(ref _passVersion);
            var lookupReference = _database;
            string lookupMethod = ClassificationMethod;
            var cached = _cachedPredictions;
            var lookupClassifier = ClassifierMethods.WithMarkerOptions(_classifier, markerOptions);
            string parametersNow = ClassificationParameters.ForProfileMethod(
                lookupClassifier, lookupReference, keyMarkers, excludedCellTypes, priorWeights);
            // The same settings as an earlier calculation of the method wrote them, for the fingerprints of its calls.
            string ParametersOf(int calculation) => calculation == 0 ? parametersNow : ClassificationParameters.ForProfileMethod(
                lookupClassifier, lookupReference, keyMarkers, excludedCellTypes, priorWeights, calculation);

            // 1. Check if already in memory cache, but ONLY if it was computed for THIS import and the active method,
            //    from this very data with these parameters.
            if (!forceRecompute && cached != null && cached.Count > 0
                && _cachedImportId == importId
                && requestedRuns.SetEquals(cached.Keys)
                && ReferenceEquals(_cachedData, original)
                && string.Equals(_cachedParameters, parametersNow, StringComparison.Ordinal)
                && string.Equals(_cachedContaminants, contaminantKey, StringComparison.OrdinalIgnoreCase)
                && string.Equals(_cachedMethod, ClassificationMethod, StringComparison.OrdinalIgnoreCase)
                // import_id is per-database, so it repeats across projects; without the project path a cache built
                // for project A would be served for project B's import of the same number.
                && string.Equals(_cachedProjectPath, projectDatabasePath, StringComparison.OrdinalIgnoreCase))
            {
                bool matches = await InputsMatchAsync(cached, requestedRuns, proteomicsData, ParametersOf, lookupReference);
                ThrowIfLookupSuperseded(lookupVersion);
                if (matches)
                    return cached;
            }

            // 2. Check if transcriptomic database is loaded
            if (!storedOnly && !IsLoaded)
            {
                throw new InvalidOperationException(LastLoadFailure is { } failure && SameFile(failure.Path, projectDatabasePath)
                    ? $"The reference of this project could not be read, so no cell was classified: {failure.Reason}"
                    : "Reference database is not loaded. Please import omic reference data first.");
            }
            // A reference loaded for another project is never used for this one.
            if (!storedOnly && !HoldsReferenceOf(projectDatabasePath))
                throw new InvalidOperationException(AnotherProjectsReference + " No cell of this project was classified.");

            // 3. The calls the project holds are given as they are (skip if the user asked to classify again).
            Dictionary<string, CellTypePredictionResult> held = null;   // those a pass over the runs without a call adds to
            if (!forceRecompute)
            {
                progressReporter?.ReportMessage("Checking for existing cell type classifications...");

                var stored = await new CellTypeClassificationService(projectDatabasePath).LoadCellTypeClassificationsAsync();
                ThrowIfLookupSuperseded(lookupVersion);
                var served = stored.Where(kv => requestedRuns.Contains(kv.Key)).ToDictionary(kv => kv.Key, kv => kv.Value);
                if (storedOnly && (served.Count == 0 || !HoldsReferenceOf(projectDatabasePath)))
                    return served;
                // Outside a bounded import, without any of the old runs loaded we cannot confirm these calls belong
                // beside a new pass. An import classifies only its own runs and leaves every earlier call stored.
                if (appendRuns == null && served.Count == 0 && stored.Count > 0)
                    return served;
                if (served.Count > 0)
                {
                    bool dataChanged = await new Services.ProjectDatabaseService(projectDatabasePath)
                        .GetSettingAsync(ClassificationSettingsStore.ReclassifyPendingSetting, null) == "True";
                    await NameOriginsAsync(served, proteomicsData, ParametersOf, lookupReference, lookupMethod, contaminants.Count, dataChanged);
                    ThrowIfLookupSuperseded(lookupVersion);

                    // The rank a cell unlike the reference is shown with is not stored: it comes from the reference's scale.
                    RankAgainstReference(served, ReferenceScaleOf(lookupReference));
                    await Task.Run(() => MarkerPanel.Count(served, proteomicsData, lookupReference));
                    ThrowIfLookupSuperseded(lookupVersion);

                    // Runs added since (an import) are classified beside calls that a pass would make again as they are.
                    var without = proteomicsData.RawFileNames.Where(run => !served.ContainsKey(run)).ToList();
                    if (storedOnly || without.Count == 0
                        || served.Values.Any(call => call.InputFingerprint == null || ClassifierMethods.WhyOtherwise(call) != null))
                    {
                        _cachedPredictions = served;
                        _cachedImportId = importId;
                        _cachedMethod = lookupMethod;
                        _cachedProjectPath = projectDatabasePath;
                        _cachedData = original;
                        _cachedParameters = parametersNow;
                        _cachedContaminants = contaminantKey;
                        return _cachedPredictions;
                    }
                    held = served;
                    proteomicsData = OfRuns(proteomicsData, without);
                }
            }

            if (!forceRecompute && appendRuns != null)
            {
                var added = proteomicsData.RawFileNames.Where(appendRuns.Contains).ToList();
                if (added.Count == 0)
                    return held ?? new Dictionary<string, CellTypePredictionResult>();
                proteomicsData = OfRuns(proteomicsData, added);
            }

            // 4. Need to compute predictions

            progressReporter?.ReportMessage("Computing cell type predictions...");

            // On a background task, so the window and its wait screen stay responsive. The user's settings are copied
            // here first, so a change made while the task runs cannot reach it half way; progress messages go back to
            // the thread that asked.
            var markersCopy = keyMarkers?.ToDictionary(kv => kv.Key, kv => new HashSet<string>(kv.Value, GeneNameUtility.Comparer));
            var excludedCopy = excludedCellTypes == null ? null : new HashSet<string>(excludedCellTypes, excludedCellTypes.Comparer);
            var priorsCopy = priorWeights == null ? null : new Dictionary<string, double>(priorWeights, priorWeights.Comparer);
            var reporter = OnCallingThread(progressReporter);

            // The pass is bound now, before it is queued, to the classifier, the reference and the method it scores
            // with; nothing it does later reads the manager's current state, which another project or method may have
            // replaced by the time it ends.
            // The key markers' strengths and directions (the Profile method uses them; the others are unchanged).
            var classifier = ClassifierMethods.WithMarkerOptions(_classifier, markerOptions);
            var reference = _database;
            string method = classifier?.MethodName ?? ClassificationMethod;
            // A method change while an import is missing is refused before the pass, not after it: the missing runs keep
            // labels of another method, which only a pass over their files can replace (KeptLabels says so).
            if (loaded != null)
                KeptLabels(await new CellTypeClassificationService(projectDatabasePath).GetStoredRunMethodsAsync(),
                    method, proteomicsData.RawFileNames, loaded);
            string parameters = ClassificationParameters.ForProfileMethod(classifier, reference, markersCopy, excludedCopy, priorsCopy);
            ThrowIfLookupSuperseded(lookupVersion);
            long pass = Interlocked.Increment(ref _passVersion);
            var predictions = await Task.Run(() =>
            {
                string referenceDigest = ReferenceDigestOf(reference);
                var results = ClassifyRuns(classifier, reference, proteomicsData, reporter, markersCopy, excludedCopy, priorsCopy,
                    (run, values) => ClassificationInputs.RunFingerprint(run, values, parameters, referenceDigest));
                if (string.Equals(method, ClassifierMethods.Profile, StringComparison.OrdinalIgnoreCase))
                    ApplyReferenceScale(results, ReferenceScaleOf(reference));
                return results;
            });

            await _storeGate.WaitAsync();
            try
            {
                // Overtaken while it ran (by a later pass, another method or another reference): it stores nothing and
                // does not replace the newer results.
                if (Interlocked.Read(ref _passVersion) != pass)
                    throw new ClassificationSupersededException();

                // 5. Save to database (delete old ones first if forcing recompute)
                progressReporter?.ReportMessage("Saving classifications to database...");

                var saveCellTypeService = new CellTypeClassificationService(projectDatabasePath);
                // One replacement: the labels of unloaded runs are retained (if they used another method, the files are
                // required before switching), every other stored label goes to the project's earlier calls, and if the save
                // fails the previous labels stay as they were.
                var kept = loaded == null
                    ? new List<string>()
                    : KeptLabels(await saveCellTypeService.GetStoredRunMethodsAsync(), method, proteomicsData.RawFileNames, loaded);
                // Only a pass the user asked for replaces; any other adds the calls of runs that had none.
                if (forceRecompute)
                    await saveCellTypeService.ReplaceCellTypeClassificationsAsync(predictions, method, parameters, kept);
                else
                    await saveCellTypeService.SaveCellTypeClassificationsAsync(predictions, method, parameters, onlyNew: true);
                foreach (var (run, call) in held ?? new Dictionary<string, CellTypePredictionResult>())
                    predictions.TryAdd(run, call);

                // 6. Store in cache (keyed to this project + import + method, this data and these parameters) and return
                _cachedPredictions = predictions;
                _cachedImportId = importId;
                _cachedMethod = method;
                _cachedProjectPath = projectDatabasePath;
                _cachedData = original;
                _cachedParameters = parameters;
                _cachedContaminants = contaminantKey;
                return predictions;
            }
            finally
            {
                _storeGate.Release();
            }
        }

        /// <summary>The data, the parameters and the contaminant list the cached calls were made from or served for.</summary>
        private ProteomicsData _cachedData;
        private string _cachedParameters;
        private string _cachedContaminants;

        /// <summary>
        /// <paramref name="data"/> without the protein groups in <paramref name="proteinGroups"/>, for the classifiers to
        /// read; <paramref name="data"/> itself when none of them is in it. The copy shares the runs' values, the gene
        /// map and what the values are with the original, which is not changed.
        /// </summary>
        public static ProteomicsData WithoutProteinGroups(ProteomicsData data, IReadOnlySet<string> proteinGroups)
        {
            if (data == null || proteinGroups == null || proteinGroups.Count == 0
                || !data.ProteinQuantMatrix.Keys.Any(proteinGroups.Contains))
                return data;
            return new ProteomicsData
            {
                RawFileNames = data.RawFileNames,
                TotalRawFiles = data.TotalRawFiles,
                BiologicalConditionPerFile = data.BiologicalConditionPerFile,
                ProteinToGeneMap = data.ProteinToGeneMap,
                IsGeneMatrix = data.IsGeneMatrix,
                RowsAreProteinGroups = data.RowsAreProteinGroups,
                ContaminantIds = data.ContaminantIds,
                IdentificationFilter = data.IdentificationFilter,
                ProteinQuantityLabel = data.ProteinQuantityLabel,
                ParallaxAddedPerFile = data.ParallaxAddedPerFile,
                ParallaxExcludedRuns = data.ParallaxExcludedRuns,
                ProteinQuantMatrix = data.ProteinQuantMatrix.Where(kv => !proteinGroups.Contains(kv.Key))
                    .ToDictionary(kv => kv.Key, kv => kv.Value),
            };
        }

        /// <summary>The runs <paramref name="runs"/> of <paramref name="data"/> alone, sharing their values with it.</summary>
        private static ProteomicsData OfRuns(ProteomicsData data, List<string> runs) => new()
        {
            RawFileNames = runs,
            TotalRawFiles = runs.Count,
            ProteinToGeneMap = data.ProteinToGeneMap,
            IsGeneMatrix = data.IsGeneMatrix,
            ProteinQuantMatrix = data.ProteinQuantMatrix,
        };

        private sealed record ReferenceFingerprint(TranscriptomicDatabase Reference, string Digest);
        private ReferenceFingerprint _referenceDigest;

        private void ThrowIfLookupSuperseded(long expectedVersion)
        {
            if (Interlocked.Read(ref _passVersion) != expectedVersion)
                throw new ClassificationSupersededException();
        }

        /// <summary>The digest of <paramref name="reference"/> (ClassificationInputs.ReferenceDigest), made once per reference.</summary>
        private string ReferenceDigestOf(TranscriptomicDatabase reference)
        {
            var cached = Volatile.Read(ref _referenceDigest);
            if (cached != null && ReferenceEquals(cached.Reference, reference))
                return cached.Digest;
            string digest = ClassificationInputs.ReferenceDigest(reference);
            Volatile.Write(ref _referenceDigest, new ReferenceFingerprint(reference, digest));
            return digest;
        }

        /// <summary>
        /// Says on each stored call of <paramref name="served"/> why a pass would make it otherwise now
        /// (<see cref="CellTypePredictionResult.MadeOtherwise"/>): another method, settings or data, or for a call that carries
        /// no fingerprint what the program itself has changed since (<see cref="StoredCallOrigin"/>).
        /// </summary>
        private async Task NameOriginsAsync(Dictionary<string, CellTypePredictionResult> served, ProteomicsData data,
            Func<int, string> parametersOf, TranscriptomicDatabase reference, string method, int contaminants, bool dataChanged)
        {
            var comparable = new List<string>();
            foreach (var (run, call) in served)
            {
                string made = Services.ProjectClassificationMethod.StoredRowMethod(call.ScorerMethod) ?? "Standard";
                if (!string.Equals(made, method, StringComparison.OrdinalIgnoreCase))
                    call.MadeOtherwise = StoredCallOrigin.OtherMethod(made, method);
                else if (call.InputFingerprint == null)
                    call.MadeOtherwise = StoredCallOrigin.WithoutFingerprint(call.ClassifiedAt, !data.IsGeneMatrix, contaminants);
                else
                    comparable.Add(run);
            }
            bool profile = !ClassifierMethods.AppliesPriors(method);
            foreach (var made in comparable.GroupBy(run => (served[run].CalculationVersion,
                         RecordedPriors: profile ? StoredCallOrigin.RecordedPriors(served[run].Parameters) : null)))
            {
                string parameters = StoredCallOrigin.WithRecordedProfilePriors(parametersOf(made.Key.CalculationVersion), made.Key.RecordedPriors);
                var current = await Task.Run(() =>
                    ClassificationInputs.RunFingerprints(data, made, parameters, ReferenceDigestOf(reference)));
                foreach (string run in made)
                    if (!current.TryGetValue(run, out var fingerprint) || !string.Equals(served[run].InputFingerprint, fingerprint, StringComparison.Ordinal))
                        served[run].MadeOtherwise = StoredCallOrigin.OtherInput(served[run].Parameters, parameters, dataChanged);
            }
        }

        /// <summary>
        /// Whether every call of the memory cache was made from the input it would be given for: the run's values in
        /// <paramref name="data"/>, <paramref name="reference"/> and the parameters, as the calculation that made the call
        /// writes them (<paramref name="parametersOf"/>). Calls that carry no fingerprint, all of them, count as matching.
        /// </summary>
        private async Task<bool> InputsMatchAsync(IReadOnlyDictionary<string, CellTypePredictionResult> stored,
            IReadOnlyCollection<string> runs, ProteomicsData data, Func<int, string> parametersOf, TranscriptomicDatabase reference)
        {
            int fingerprinted = runs.Count(run => stored[run].InputFingerprint != null);
            if (fingerprinted == 0) return true;
            if (fingerprinted != runs.Count) return false;

            foreach (var made in runs.GroupBy(run => stored[run].CalculationVersion))
            {
                string parameters = parametersOf(made.Key);
                var current = await Task.Run(() =>
                    ClassificationInputs.RunFingerprints(data, made, parameters, ReferenceDigestOf(reference)));
                if (!made.All(run => current.TryGetValue(run, out var fingerprint) &&
                        string.Equals(stored[run].InputFingerprint, fingerprint, StringComparison.Ordinal)))
                    return false;
            }
            return true;
        }

        /// <summary>
        /// Why a pass is refused when the runs of a missing import keep labels of another method: the table holds one
        /// method, and their labels can be replaced only from their files.
        /// </summary>
        public const string MissingImportMethodChange =
            "Some runs whose import file is missing keep labels made with another classification method, so the cells were " +
            "not classified again and every stored label is kept. Restore the missing import files before changing the classification method.";

        /// <summary>
        /// Retains labels of unloaded runs. A method change needs those runs available so it can replace all labels.
        /// </summary>
        public static List<string> KeptLabels(IEnumerable<KeyValuePair<string, string>> storedMethods, string method,
            IEnumerable<string> passRuns, IReadOnlySet<string> loadedRuns)
        {
            // One pair per stored row: an older project can hold two rows for one run name, and each is checked.
            var pass = new HashSet<string>(passRuns, StringComparer.Ordinal);
            var kept = storedMethods.Where(kv => !pass.Contains(kv.Key) && !loadedRuns.Contains(kv.Key)).ToList();
            if (kept.Any(kv => !string.Equals(Services.ProjectClassificationMethod.StoredRowMethod(kv.Value) ?? "Standard",
                                             method, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException(MissingImportMethodChange);
            return kept.Select(kv => kv.Key).Distinct(StringComparer.Ordinal).ToList();
        }

        /// <summary>
        /// Predicts cell types for all runs in the proteomics data
        /// </summary>
        public Dictionary<string, CellTypePredictionResult> PredictCellTypesForAllRuns(
            ProteomicsData proteomicsData,
            IProgressReporter progressReporter = null,
            Dictionary<string, HashSet<string>> keyMarkers = null,
            HashSet<string> excludedCellTypes = null,
            Dictionary<string, double> priorWeights = null)
        {
            if (!IsLoaded)
                throw new InvalidOperationException("Reference database not loaded");

            var results = ClassifyRuns(_classifier, _database, proteomicsData, progressReporter, keyMarkers, excludedCellTypes, priorWeights);
            if (string.Equals(_classifier?.MethodName, ClassifierMethods.Profile, StringComparison.OrdinalIgnoreCase))
                ApplyReferenceScale(results, ReferenceScaleOf(_database));
            return results;
        }

        /// <summary>
        /// Classifies every run of <paramref name="proteomicsData"/> with <paramref name="classifier"/> against
        /// <paramref name="reference"/>, using nothing else of the manager, so a pass is bound to what it was started
        /// with. Throws <see cref="GeneOverlapException"/> when the reference shares too few genes with the data.
        /// Compiled fully optimized from the first call: unoptimized code keeps every temporary reported live to the
        /// end of the method, which would hold one run's abundances of an earlier block for the whole pass.
        /// </summary>
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static Dictionary<string, CellTypePredictionResult> ClassifyRuns(
            IClassifier classifier,
            TranscriptomicDatabase reference,
            ProteomicsData proteomicsData,
            IProgressReporter progressReporter,
            Dictionary<string, HashSet<string>> keyMarkers,
            HashSet<string> excludedCellTypes,
            Dictionary<string, double> priorWeights,
            Func<string, IReadOnlyDictionary<string, double>, string> fingerprint = null)
        {
            var predictions = new Dictionary<string, CellTypePredictionResult>();

            if (proteomicsData == null || proteomicsData.RawFileNames == null)
            {
                return predictions;
            }

            bool ready = reference != null && classifier != null;
            var runs = proteomicsData.RawFileNames.ToList();
            int totalRuns = proteomicsData.TotalRawFiles;
            var overlap = new GeneOverlap(ReferenceGenes(reference), reference?.IsMarkerPanel == true, classifier?.MethodName);
            int done = 0, reportEvery = Math.Max(1, runs.Count / 100);
            using var perf = PerfLog.Stage("classify runs",
                $"runs={runs.Count} method={classifier?.MethodName ?? "none"} threads={Environment.ProcessorCount}");

            // Gene names are resolved once per protein group; abundances are built in one pass per block of runs, so
            // memory stays bounded however many runs the project holds. Within a block, runs are classified in
            // parallel: each run's result depends on that run alone, so it equals the result of one run at a time.
            var geneNames = ResolveGeneNames(proteomicsData);
            const int RunsPerPass = 256;
            for (int start = 0; start < runs.Count; start += RunsPerPass)
            {
                int end = Math.Min(runs.Count, start + RunsPerPass);
                var abundancesByRun = ExtractGeneAbundances(proteomicsData,
                    runs.Skip(start).Take(end - start).Where(r => !string.IsNullOrEmpty(r)), geneNames: geneNames);
                var results = new CellTypePredictionResult[end - start];
                Parallel.For(start, end, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount) }, i =>
                {
                    string runName = runs[i];
                    if (!ready || string.IsNullOrEmpty(runName))
                    {
                        results[i - start] = new CellTypePredictionResult();
                    }
                    else
                    {
                        var values = abundancesByRun[runName];
                        var prediction = classifier.PredictCellType(values, keyMarkers, excludedCellTypes, priorWeights);
                        if (prediction != null && fingerprint != null)
                            prediction.InputFingerprint = fingerprint(runName, values);
                        results[i - start] = prediction;
                    }
                    int n = Interlocked.Increment(ref done);
                    if (n == runs.Count || n % reportEvery == 0)
                        progressReporter?.ReportProgress($"Classifying run {n} of {totalRuns}");
                });

                // In run order, as before: the overlap count, then the results. The block's abundances are then let go,
                // before the next block, so a pass never holds more than one block of them; the dictionary is emptied as
                // well, so that nothing still pointing at it (the finished loop's closure) keeps the runs' abundances.
                for (int i = start; i < end; i++)
                {
                    if (ready && !string.IsNullOrEmpty(runs[i])) overlap.Add(abundancesByRun[runs[i]].Keys);
                    if (runs[i] != null) predictions[runs[i]] = results[i - start];
                }
                abundancesByRun.Clear();
            }

            // Labels from a reference that shares too few genes with the data mean nothing, so none is returned.
            overlap.ThrowIfTooSmall();
            MarkerPanel.Count(predictions, proteomicsData, reference);
            return predictions;
        }

        /// <summary>
        /// A reporter that hands every message to <paramref name="reporter"/> on the calling thread (posted to its
        /// synchronization context), so work on a background task can report to a window. Without a context, or
        /// without a reporter, it returns the reporter as it is.
        /// </summary>
        private static IProgressReporter OnCallingThread(IProgressReporter reporter)
        {
            var context = System.Threading.SynchronizationContext.Current;
            return reporter == null || context == null ? reporter : new PostingReporter(reporter, context);
        }

        private sealed class PostingReporter : IProgressReporter
        {
            private readonly IProgressReporter _inner;
            private readonly System.Threading.SynchronizationContext _context;
            public PostingReporter(IProgressReporter inner, System.Threading.SynchronizationContext context) { _inner = inner; _context = context; }
            public void ReportMessage(string message) => _context.Post(_ => _inner.ReportMessage(message), null);
            public void ReportProgress(string progressDetail) => _context.Post(_ => _inner.ReportProgress(progressDetail), null);
        }

        /// <summary>Every gene of a reference, compared with the shared gene-name comparer.</summary>
        internal static HashSet<string> ReferenceGenes(TranscriptomicDatabase reference)
        {
            var genes = new HashSet<string>(GeneNameUtility.Comparer);
            if (reference?.CellTypeProfiles == null) return genes;
            foreach (var profile in reference.CellTypeProfiles.Values)
                foreach (var gene in profile.MedianExpression.Keys)
                    genes.Add(gene);
            return genes;
        }

        /// <summary>
        /// How many of each cell's genes the loaded reference knows. A cell has enough when at least
        /// <see cref="MinGenesInReference"/> of its genes, and at least 30% of them, are in the reference.
        /// Classification stops when most cells (the median cell) do not have enough: the reference then names its
        /// features differently from the data (accessions against gene names, another species), and every label
        /// would rest on a handful of genes. Cells with no detected gene take no part in the count. A marker panel holds few
        /// genes by design, so there a cell has enough by its share of the panel (<see cref="MarkerPanel.IsEnough"/>).
        /// </summary>
        public sealed class GeneOverlap
        {
            public const int MinGenesInReference = 50;
            public const int MinPercentInReference = 30;

            private readonly HashSet<string> _referenceGenes;
            private readonly List<(int genes, int inReference)> _cells = new();
            private List<string> _dataExamples;

            private readonly bool _isMarkerPanel;
            private readonly string _method;

            /// <param name="referenceGenes">Every gene of the reference</param>
            /// <param name="isMarkerPanel">True when these are chosen markers, not all genes of the reference's cells</param>
            /// <param name="method">The classification method, named when it stops</param>
            public GeneOverlap(HashSet<string> referenceGenes, bool isMarkerPanel = false, string method = null)
            {
                _referenceGenes = referenceGenes;
                _isMarkerPanel = isMarkerPanel;
                _method = method;
            }

            private bool HasEnough((int genes, int inReference) cell) => _isMarkerPanel
                ? MarkerPanel.IsEnough(_referenceGenes.Count, cell.inReference)
                : IsEnough(cell.genes, cell.inReference);

            /// <summary>True when <paramref name="inReference"/> of a cell's <paramref name="genes"/> are enough.</summary>
            public static bool IsEnough(int genes, int inReference) =>
                inReference >= MinGenesInReference && inReference * 100L >= MinPercentInReference * (long)genes;

            /// <summary>Records one cell's detected genes.</summary>
            public void Add(IEnumerable<string> cellGenes)
            {
                int genes = 0, inReference = 0;
                List<string> missing = _dataExamples == null ? new List<string>() : null;
                foreach (var gene in cellGenes)
                {
                    genes++;
                    if (_referenceGenes.Contains(gene)) inReference++;
                    else missing?.Add(gene);
                }
                if (genes == 0) return;
                _cells.Add((genes, inReference));
                _dataExamples ??= missing.OrderBy(g => g, StringComparer.Ordinal).Take(3).ToList();
            }

            /// <summary>True when at least half of the cells with genes have enough of them in the reference.</summary>
            public bool IsEnoughForMostCells => _cells.Count == 0 || _cells.Count(HasEnough) * 2 >= _cells.Count;

            public void ThrowIfTooSmall()
            {
                if (IsEnoughForMostCells) return;
                if (_isMarkerPanel) ThrowForPanel();

                // One real cell is quoted, the one with the median share of its genes in the reference, so the two
                // counts and the percentage describe the same cell.
                var (genes, inReference) = _cells
                    .OrderBy(c => (double)c.inReference / c.genes)
                    .ThenBy(c => c.genes)
                    .ElementAt((_cells.Count - 1) / 2);
                int percent = (int)Math.Round(100.0 * inReference / genes);
                var referenceExamples = _referenceGenes.OrderBy(g => g, StringComparer.Ordinal).Take(3).ToList();

                var message = new System.Text.StringBuilder();
                message.AppendLine("Classification stopped: the reference shares too few genes with the data, so no cell was labelled.");
                message.AppendLine();
                message.AppendLine($"In the median cell, {inReference} of {genes} detected genes ({percent}%) are in the reference. " +
                                   $"At least {MinGenesInReference} genes and {MinPercentInReference}% of a cell's genes are needed.");
                if (_dataExamples?.Count > 0 && referenceExamples.Count > 0)
                    message.AppendLine($"Names in the data look like {string.Join(", ", _dataExamples)}; names in the reference look like {string.Join(", ", referenceExamples)}.");
                message.AppendLine();
                message.Append("The reference may name proteins by accession while the data uses gene names (or the other way round), or come from another species.");
                throw new GeneOverlapException(message.ToString());
            }

            private void ThrowForPanel()
            {
                int size = _referenceGenes.Count;
                int detected = _cells.Select(c => c.inReference).OrderBy(n => n).ElementAt((_cells.Count - 1) / 2);
                string text =
                    "Classification stopped: the cells detect too little of the marker panel, so no cell was labelled." +
                    Environment.NewLine + Environment.NewLine +
                    $"In the median cell, {detected} of the panel's {size} genes ({Math.Round(100.0 * detected / Math.Max(1, size))}%) are detected. " +
                    $"The {ClassifierMethods.DisplayName(_method ?? ClassifierMethods.Profile)} method needs at least {MarkerPanel.MinGenes} genes and {MarkerPanel.MinPercent}% of the panel." +
                    Environment.NewLine;
                var panelExamples = _referenceGenes.OrderBy(g => g, StringComparer.Ordinal).Take(3).ToList();
                if (_dataExamples?.Count > 0 && panelExamples.Count > 0)
                    text += $"Names in the data look like {string.Join(", ", _dataExamples)}; names in the panel look like {string.Join(", ", panelExamples)}." + Environment.NewLine;
                throw new GeneOverlapException(text + Environment.NewLine +
                    "The panel may come from another species or name its proteins otherwise, or these cells were measured less deeply than the panel's own.");
            }

        }

        /// <summary>
        /// Generates a color map for all cell types in the database
        /// </summary>
        public Dictionary<string, System.Windows.Media.Color> GenerateCellTypeColorMap()
        {
            if (!IsLoaded)
                return new Dictionary<string, System.Windows.Media.Color>();

            var cellTypes = _database.CellTypeProfiles.Keys.OrderBy(ct => ct).ToList();
            var colorMap = new Dictionary<string, System.Windows.Media.Color>();

            var palette = CellTypePalette(cellTypes.Count);
            for (int i = 0; i < cellTypes.Count; i++)
                colorMap[cellTypes[i]] = palette[i];

            // The two outcomes, in the greys the marker classes use: a call below the confidence threshold (Undetermined)
            // and a cell outside every class of the reference (Unassigned), lighter.
            colorMap[Services.ConfidenceThresholdView.Undetermined] = System.Windows.Media.Color.FromRgb(180, 180, 180);
            colorMap[CellTypePredictionResult.Unassigned] = System.Windows.Media.Color.FromRgb(0xc8, 0xc8, 0xc8);

            return colorMap;
        }


        /// <summary>
        /// Builds the per-cell gene → abundance dictionary fed to the predictor.
        /// Visibility widened (logic unchanged) so <see cref="Services.ClassifierEvaluationService"/> can score cells
        /// through the exact same extraction the app uses, rather than a copy that could silently drift from it.
        /// </summary>
        public static Dictionary<string, double> ExtractProteinAbundances(ProteomicsData proteomicsData, string runName)
            => ExtractGeneAbundances(proteomicsData, new[] { runName })[runName];

        /// <summary>One run's gene abundances, with the gene names of every protein group already resolved.</summary>
        public static Dictionary<string, double> ExtractProteinAbundances(ProteomicsData proteomicsData, string runName,
            IReadOnlyDictionary<string, List<string>> geneNames)
            => ExtractGeneAbundances(proteomicsData, new[] { runName }, geneNames: geneNames)[runName];

        /// <summary>The gene names of every protein group of the data, resolved once (see GeneNameUtility.ExtractGeneNames).</summary>
        public static Dictionary<string, List<string>> ResolveGeneNames(ProteomicsData proteomicsData)
        {
            var names = new Dictionary<string, List<string>>(proteomicsData.ProteinQuantMatrix.Count, proteomicsData.ProteinQuantMatrix.Comparer);
            foreach (var proteinGroup in proteomicsData.ProteinQuantMatrix.Keys)
                names[proteinGroup] = GeneNameUtility.ExtractGeneNames(proteomicsData, proteinGroup);
            return names;
        }

        /// <summary>
        /// The gene abundances of several runs, built in one pass over the protein groups. A value counts when it is
        /// above zero (zero, negative and NaN are not detections). Gene names are keyed with the shared gene-name
        /// comparer, and when several protein groups give the same gene the largest value is kept. Each run's genes
        /// come in the order of the protein groups, exactly as a separate pass per run gives them.
        /// <paramref name="transform"/> (log2, for a reference) is applied to every value kept; it must keep order.
        /// <paramref name="geneNames"/> (from <see cref="ResolveGeneNames"/>) saves resolving names again; without it each
        /// group's names are resolved once, the first time the group is met. A run with no value comes back empty.
        /// </summary>
        public static Dictionary<string, Dictionary<string, double>> ExtractGeneAbundances(ProteomicsData proteomicsData,
            IEnumerable<string> runs, Func<double, double> transform = null,
            IReadOnlyDictionary<string, List<string>> geneNames = null)
        {
            var result = new Dictionary<string, Dictionary<string, double>>(StringComparer.Ordinal);
            foreach (var run in runs)
                if (run != null && !result.ContainsKey(run))
                    result[run] = new Dictionary<string, double>(GeneNameUtility.Comparer);
            if (result.Count == 0) return result;

            foreach (var (proteinGroup, perRun) in proteomicsData.ProteinQuantMatrix)
            {
                List<string> genes = null;
                void Add(Dictionary<string, double> abundances, double value)
                {
                    if (!(value > 0)) return;
                    genes ??= geneNames != null && geneNames.TryGetValue(proteinGroup, out var known)
                        ? known
                        : GeneNameUtility.ExtractGeneNames(proteomicsData, proteinGroup);
                    double v = transform == null ? value : transform(value);
                    foreach (var gene in genes)
                        abundances[gene] = abundances.TryGetValue(gene, out double current) ? Math.Max(current, v) : v;
                }

                // Few runs: look each one up in the group. Many runs: walk the group's own values once.
                if (result.Count <= perRun.Count)
                {
                    foreach (var (run, abundances) in result)
                        if (perRun.TryGetValue(run, out double value)) Add(abundances, value);
                }
                else
                {
                    foreach (var (run, value) in perRun)
                        if (result.TryGetValue(run, out var abundances)) Add(abundances, value);
                }
            }
            return result;
        }

        /// <summary>Most hues in one tier of <see cref="CellTypePalette"/>; more types add a darker, then a lighter tier.</summary>
        private const int HuesPerTier = 10;

        /// <summary>Saturation and value of each tier: the usual shade, a darker one and a lighter one.</summary>
        private static readonly (double saturation, double value)[] PaletteTiers = { (0.70, 0.90), (0.90, 0.62), (0.42, 0.98) };

        /// <summary>
        /// Colours for <paramref name="count"/> cell types, in order. Hues are spread evenly round the colour wheel from
        /// red, leaving out yellow (40 to 80 degrees), which reads poorly on white. Up to ten types share one tier;
        /// beyond that the types are split evenly over tiers of the usual, a darker and a lighter shade, and each tier's
        /// hues are offset so that no two types share a hue. The colours are distinct from each other and from the
        /// "Undetermined" grey for every count up to 30.
        /// </summary>
        public static IReadOnlyList<System.Windows.Media.Color> CellTypePalette(int count)
        {
            var colours = new List<System.Windows.Media.Color>(Math.Max(0, count));
            if (count <= 0) return colours;

            int tiers = (count + HuesPerTier - 1) / HuesPerTier;
            int huesPerTier = (count + tiers - 1) / tiers;
            for (int i = 0; i < count; i++)
            {
                int tier = i / huesPerTier, slot = i % huesPerTier;
                var (saturation, value) = PaletteTiers[tier % PaletteTiers.Length];
                // Position on the 320 degrees of the wheel that are not yellow; the tier offset puts its hues between
                // the hues of the tiers before it.
                double position = (slot + (double)tier / tiers) / huesPerTier * 320.0;
                double hue = position < 40.0 ? position : position + 40.0;
                colours.Add(ColorFromHSV(hue, saturation, value));
            }
            return colours;
        }

        /// <summary>
        /// Converts HSV color space to RGB
        /// </summary>
        private static System.Windows.Media.Color ColorFromHSV(double hue, double saturation, double value)
        {
            int hi = Convert.ToInt32(Math.Floor(hue / 60)) % 6;
            double f = hue / 60 - Math.Floor(hue / 60);

            value = value * 255;
            byte v = Convert.ToByte(value);
            byte p = Convert.ToByte(value * (1 - saturation));
            byte q = Convert.ToByte(value * (1 - f * saturation));
            byte t = Convert.ToByte(value * (1 - (1 - f) * saturation));

            if (hi == 0)
                return System.Windows.Media.Color.FromArgb(255, v, t, p);
            else if (hi == 1)
                return System.Windows.Media.Color.FromArgb(255, q, v, p);
            else if (hi == 2)
                return System.Windows.Media.Color.FromArgb(255, p, v, t);
            else if (hi == 3)
                return System.Windows.Media.Color.FromArgb(255, p, q, v);
            else if (hi == 4)
                return System.Windows.Media.Color.FromArgb(255, t, p, v);
            else
                return System.Windows.Media.Color.FromArgb(255, v, p, q);
        }

        /// <summary>
        /// Clears cached predictions (forces recomputation on next request)
        /// </summary>
        public void ClearCache()
        {
            Interlocked.Increment(ref _passVersion);
            _cachedPredictions = null;
            _cachedData = null;
            _cachedParameters = null;

        }

        /// <summary>
        /// Exports detailed classification diagnostics to a TSV file for analysis
        /// </summary>
        /// <param name="projectDatabasePath">The project the predictions and data are of; when given, the loaded reference
        /// must be that project's.</param>
        public async Task ExportClassificationDiagnosticsAsync(
            string outputPath,
            Dictionary<string, CellTypePredictionResult> predictions,
            ProteomicsData proteomicsData,
            IProgressReporter progress = null,
            string projectDatabasePath = null)
        {
            if (predictions == null || predictions.Count == 0)
            {
                throw new InvalidOperationException("No predictions available to export");
            }

            if (!IsLoaded || _classifier == null)
            {
                throw new InvalidOperationException("Reference database not loaded");
            }
            ThrowIfAnotherProjectsReference(projectDatabasePath);
            // The same input the classification read: the project's contaminants left out.
            if (projectDatabasePath != null)
                proteomicsData = WithoutProteinGroups(proteomicsData,
                    await new CellTypeClassificationService(projectDatabasePath).GetAppliedContaminantsAsync());

            progress?.ReportMessage("Preparing classification diagnostics export...");

            // Collect all unique markers/signatures across all cell types (empty if the method exposes none).
            var allMarkers = new HashSet<string>(GeneNameUtility.Comparer);
            foreach (var markers in (_classifier.MarkerSets?.Values ?? Enumerable.Empty<HashSet<string>>()))
            {
                foreach (var marker in markers)
                {
                    allMarkers.Add(marker);
                }
            }
            var sortedMarkers = allMarkers.OrderBy(m => m).ToList();

            // Get all cell types
            var cellTypes = _database.CellTypeProfiles.Keys.OrderBy(ct => ct).ToList();

            // Build header
            var headerParts = new List<string>
            {
                "RawFile",
                "PredictedCellType",
                "Confidence",
                "Method",
                "DecisionMargin",
                "MarginPercentile",
                "UnlikeReference",
                "BestClass",
                "RunnerUp",
                "RunnerUpScore",
                "CompositeScore",
                "SpearmanCorr",
                "SpecificityScore",
                "HypergeometricPValue",
                "MarkerCoverage",
                "KeyMarkerAdjustment",
                "PriorAdjustment",
                "ProteinsDetected",
                "GenesMatched",
                "GeneOverlap"
            };

            // Add score columns for each cell type
            foreach (var ct in cellTypes)
            {
                headerParts.Add($"Score_{ct}");
            }

            // Add marker columns
            foreach (var marker in sortedMarkers)
            {
                headerParts.Add($"Marker_{marker}");
            }

            // The Profile call's evidence ledger, last in the row.
            // Before it, "yes" for a stored call its method would now compute otherwise.
            headerParts.AddRange(new[] { "EarlierCalculation", "ProfileMargin", "MarkerEvidence", "PriorEvidence", "Ledger" });

            var lines = new List<string> { string.Join("\t", headerParts) };

            int processed = 0;
            int total = predictions.Count;
            var geneNames = ResolveGeneNames(proteomicsData);
            var referenceGenes = ReferenceGenes(_database);

            foreach (var kvp in predictions.OrderBy(p => p.Key))
            {
                var runName = kvp.Key;
                var result = kvp.Value;

                processed++;
                if (processed % 50 == 0)
                {
                    progress?.ReportProgress($"Processing {processed}/{total}...");
                }

                // Extract protein abundances for this run to check marker presence
                var proteinAbundances = ExtractProteinAbundances(proteomicsData, runName, geneNames);

                // Specificity / hypergeometric p / coverage exist ONLY in the Standard scorer. Every other method
                // (Quantitative, Marker, or anything added later) leaves them at their neutral defaults, which must
                // be written blank rather than as 0.0000 / 0.000E+000 - otherwise the TSV records a never-measured
                // quantity as if it had been measured. Gate on "is Standard" rather than listing the exceptions, so
                // a new scorer cannot silently start exporting fabricated metrics.
                bool standard = string.Equals(result.ScorerMethod, "Standard", StringComparison.OrdinalIgnoreCase);
                bool quant = !standard;
                int genesMatched = proteinAbundances.Keys.Count(referenceGenes.Contains);

                // Numbers go out with an invariant decimal point: this is a machine-readable export, and on a
                // comma-decimal locale pandas/R would silently read every metric column as text or NaN.
                var rowParts = new List<string>
                {
                    runName,
                    result.TopCellType ?? "Unknown",
                    // A Profile call with no runner-up has no margin, so its confidence, which holds the margin, is blank too;
                    // so is that of a call among one class.
                    ClassifierMethods.HasNoMargin(result) || double.IsNaN(result.Confidence) ? "" : result.Confidence.ToString("F4", CultureInfo.InvariantCulture),
                    // What the confidence is depends on the method: a relative assignment share, or the Profile decision margin.
                    result.ScorerMethod ?? "",
                    // The Profile method's raw decision margin (blank for the others), and the class it separates the call
                    // from with that class's score, so both raw values stand beside the margin.
                    // A call with fewer than two scored classes has no runner-up, so no margin was measured: blank.
                    double.IsNaN(result.DecisionMargin) || ClassifierMethods.HasNoMargin(result)
                        ? "" : result.DecisionMargin.ToString("F4", CultureInfo.InvariantCulture),
                    // The margin's percentile on the reference's own scale (blank without one, and blank when the call
                    // has no margin), and the class the cell resembles most, which an outcome label does not name.
                    ClassifierMethods.HasNoMargin(result) || double.IsNaN(result.MarginPercentile)
                        ? "" : result.MarginPercentile.ToString("F4", CultureInfo.InvariantCulture),
                    // "yes" when the not-in-reference rank flags the cell, whether it is shown marked or as Unassigned.
                    ConfidenceThresholdView.IsMarked(result) ? "yes" : "",
                    ClassifierMethods.BestClass(result).Class ?? "",
                    ClassifierMethods.RunnerUp(result).Class ?? "",
                    ClassifierMethods.RunnerUp(result).Score?.CompositeScore.ToString("F4", CultureInfo.InvariantCulture) ?? "",
                    result.TopScore?.CompositeScore.ToString("F4", CultureInfo.InvariantCulture) ?? "",
                    result.TopScore?.SpearmanCorrelation.ToString("F4", CultureInfo.InvariantCulture) ?? "",
                    quant ? "" : (result.TopScore?.SpecificityScore.ToString("F4", CultureInfo.InvariantCulture) ?? ""),
                    quant ? "" : (result.TopScore?.PValueText() ?? ""),
                    quant ? "" : (result.TopScore?.MarkerCoverage.ToString("F4", CultureInfo.InvariantCulture) ?? ""),
                    result.TopScore?.KeyMarkerAdjustment.ToString("F3", CultureInfo.InvariantCulture) ?? "",
                    // Blank where the method applies no prior, rather than a zero that was never computed.
                    ClassifierMethods.AppliesPriors(result.ScorerMethod)
                        ? result.TopScore?.PriorAdjustment.ToString("F3", CultureInfo.InvariantCulture) ?? ""
                        : "",
                    proteinAbundances.Count.ToString(),
                    genesMatched.ToString(),
                    // Share of the cell's genes that are in the reference (see GeneOverlap for the rule it feeds).
                    proteinAbundances.Count > 0
                        ? ((double)genesMatched / proteinAbundances.Count).ToString("F4", CultureInfo.InvariantCulture)
                        : ""
                };

                // Add scores for each cell type
                foreach (var ct in cellTypes)
                {
                    if (result.Scores != null && result.Scores.TryGetValue(ct, out var score))
                    {
                        rowParts.Add(score.CompositeScore.ToString("F4", CultureInfo.InvariantCulture));
                    }
                    else
                    {
                        rowParts.Add("");
                    }
                }

                // Add marker detection (X if found, empty if not)
                foreach (var marker in sortedMarkers)
                {
                    rowParts.Add(proteinAbundances.ContainsKey(marker) ? "X" : "");
                }

                // The Profile call's evidence ledger (its sum only when its lines add up to the stored decision margin).
                // Blank for the other methods; the prior column stays blank because the Profile method applies no prior.
                rowParts.Add(ClassifierMethods.IsEarlierCalculation(result) ? "yes" : "");
                rowParts.AddRange(EvidenceLedger.ExportCells(result));

                lines.Add(string.Join("\t", rowParts));
            }

            progress?.ReportMessage($"Writing {lines.Count} rows to file...");

            await Task.Run(() => File.WriteAllLines(outputPath, lines));

            progress?.ReportProgress($"Exported diagnostics to {outputPath}");
        }

        /// <summary>
        /// Exports a gene-presence-by-cell-type summary for marker discovery.
        /// For each gene found in proteomics, shows:
        /// - What fraction of cells of each classified type detect it
        /// - The transcriptomic median expression per cell type (from reference DB)
        /// This cross-references proteomics detectability with transcriptomic specificity. The expression is 0 for a gene the
        /// reference holds and the class does not express, and blank where the reference says nothing: a gene it does not
        /// hold, a class it has no profile of.
        /// </summary>
        /// <param name="projectDatabasePath">The project the predictions and data are of; when given, the loaded reference
        /// must be that project's.</param>
        public async Task ExportGenePresenceByCellTypeAsync(
            string outputPath,
            Dictionary<string, CellTypePredictionResult> predictions,
            ProteomicsData proteomicsData,
            IProgressReporter progress = null,
            string projectDatabasePath = null)
        {
            if (predictions == null || predictions.Count == 0)
                throw new InvalidOperationException("No predictions available");
            if (!IsLoaded)
                throw new InvalidOperationException("Reference database not loaded");
            ThrowIfAnotherProjectsReference(projectDatabasePath);
            // The same input the classification read: the project's contaminants left out.
            if (projectDatabasePath != null)
                proteomicsData = WithoutProteinGroups(proteomicsData,
                    await new CellTypeClassificationService(projectDatabasePath).GetAppliedContaminantsAsync());

            progress?.ReportMessage("Building gene presence matrix...");

            // Group runs by predicted cell type (cells without a class are no group)
            var runsByCellType = new Dictionary<string, List<string>>();
            foreach (var kvp in predictions)
            {
                var ct = kvp.Value.TopCellType;
                if (string.IsNullOrEmpty(ct) || Services.ClassificationOutcome.IsOutcome(ct)) continue;
                if (!runsByCellType.ContainsKey(ct))
                    runsByCellType[ct] = new List<string>();
                runsByCellType[ct].Add(kvp.Key);
            }

            var cellTypes = runsByCellType.Keys.OrderBy(ct => ct).ToList();

            // Collect all genes detected across all runs
            var allGenes = new HashSet<string>(GeneNameUtility.Comparer);
            // gene -> cellType -> count of runs detecting it
            var geneDetectionCounts = new Dictionary<string, Dictionary<string, int>>(GeneNameUtility.Comparer);

            int processed = 0;
            int total = predictions.Count;
            var geneNames = ResolveGeneNames(proteomicsData);

            foreach (var kvp in predictions)
            {
                processed++;
                if (processed % 50 == 0)
                    progress?.ReportProgress($"Scanning run {processed}/{total}...");

                var ct = kvp.Value.TopCellType;
                if (string.IsNullOrEmpty(ct) || Services.ClassificationOutcome.IsOutcome(ct)) continue;

                var abundances = ExtractProteinAbundances(proteomicsData, kvp.Key, geneNames);
                foreach (var gene in abundances.Keys)
                {
                    allGenes.Add(gene);
                    if (!geneDetectionCounts.ContainsKey(gene))
                        geneDetectionCounts[gene] = new Dictionary<string, int>();
                    if (!geneDetectionCounts[gene].ContainsKey(ct))
                        geneDetectionCounts[gene][ct] = 0;
                    geneDetectionCounts[gene][ct]++;
                }
            }

            progress?.ReportMessage($"Writing {allGenes.Count} genes to file...");

            // Build header
            var headerParts = new List<string> { "Gene" };
            foreach (var ct in cellTypes)
                headerParts.Add($"Prot_{ct}");    // fraction detected in proteomics
            foreach (var ct in cellTypes)
                headerParts.Add($"Transcr_{ct}"); // median expression from reference DB

            var lines = new List<string> { string.Join("\t", headerParts) };

            // Each class's reference medians keyed with the shared gene-name comparer, built once.
            var referenceMedians = new Dictionary<string, Dictionary<string, double>>();
            foreach (var ct in cellTypes)
                if (_database.CellTypeProfiles.TryGetValue(ct, out var profile))
                    referenceMedians[ct] = GeneNameUtility.ToReferenceColumn(profile.MedianExpression);

            var referenceGenes = ReferenceGenes(_database);
            var sortedGenes = allGenes.OrderBy(g => g).ToList();
            foreach (var gene in sortedGenes)
            {
                var parts = new List<string> { gene };

                // Proteomics detection fractions
                foreach (var ct in cellTypes)
                {
                    int detected = 0;
                    if (geneDetectionCounts.ContainsKey(gene) && geneDetectionCounts[gene].ContainsKey(ct))
                        detected = geneDetectionCounts[gene][ct];
                    int totalRuns = runsByCellType[ct].Count;
                    double fraction = totalRuns > 0 ? (double)detected / totalRuns : 0;
                    parts.Add(fraction.ToString("F4", CultureInfo.InvariantCulture));
                }

                // Transcriptomic median expression
                foreach (var ct in cellTypes)
                {
                    parts.Add(referenceMedians.TryGetValue(ct, out var median) && referenceGenes.Contains(gene)
                        ? median.GetValueOrDefault(gene).ToString("F4", CultureInfo.InvariantCulture)
                        : "");
                }

                lines.Add(string.Join("\t", parts));
            }

            await Task.Run(() => File.WriteAllLines(outputPath, lines));

            progress?.ReportProgress($"Exported gene presence for {allGenes.Count} genes across {cellTypes.Count} cell types");
        }
    }

    /// <summary>
    /// Classification was stopped because the reference shares too few genes with the data; the message says how
    /// many, gives example names from both sides and names the likely causes.
    /// </summary>
    public sealed class GeneOverlapException : InvalidOperationException
    {
        public GeneOverlapException(string message) : base(message) { }
    }

    /// <summary>
    /// A classification pass was overtaken while it ran: another project, method or reference was chosen, or a newer
    /// pass started. It stored nothing, and its labels must not be shown as the current ones.
    /// </summary>
    public sealed class ClassificationSupersededException : OperationCanceledException
    {
        public ClassificationSupersededException()
            : base("This classification was replaced by a newer one (another project, method or reference was chosen " +
                   "while it ran); its labels were neither stored nor shown.") { }
    }
}
