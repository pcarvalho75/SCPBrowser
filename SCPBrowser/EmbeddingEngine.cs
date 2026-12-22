using PCANipals;
using SCPBrowser.Models;
using SCPBrowser.Services;
using System;
using System.Collections.Generic;
using System.Linq;
using UMAP;

namespace SCPBrowser
{
    /// <summary>
    /// The PCA and UMAP behind the Explorer, computed from a snapshot of their inputs. The options are copied when the
    /// engine is made (legend sets, maps, settings, the HVP ids), so nothing the user changes while it runs can reach
    /// the computation, and the results stay in the engine's own fields: one engine is one computation, never shared
    /// while it runs. ScatterPlotControl adopts a finished engine on the UI thread and draws from it; HeadlessEmbed runs
    /// the same engine to reproduce a figure.
    /// </summary>
    public sealed class EmbeddingEngine
    {
        private readonly ScatterPlotOptions _currentOptions;
        private readonly HashSet<string> _hvpProteinIds;
        private readonly bool _hideUnselected;
        private readonly Action _onPcaStarted;
        private readonly Action _onUmapStarted;

        private PcaResult _pcaResult;
        private List<string> _pcaProteinNames;
        private float[][] _umapResult;
        private double? _labelPurity;
        private List<string> _dimRedRawFiles;
        private double _missingRate;
        private int _excludedByPopulationFilter;
        private bool _cohortTooSmall;
        private string _pcaFailure;
        private string _umapFailure;
        private string _pcaConvergenceWarning;

        /// <summary>Iteration limit of the NIPALS PCA behind the PCA and UMAP views.</summary>
        private const int PcaMaxIterations = 500;

        /// <param name="options">Copied: the computation reads the copy only.</param>
        /// <param name="hvpProteinIds">Proteins to embed (copied); null means all.</param>
        /// <param name="hideUnselected">True when unticked populations are hidden and so left out of the embedding.</param>
        /// <param name="onPcaStarted">Called when a PCA starts (a counter of the work done).</param>
        /// <param name="onUmapStarted">Called when a UMAP layout starts.</param>
        public EmbeddingEngine(ScatterPlotOptions options, IEnumerable<string> hvpProteinIds, bool hideUnselected,
            Action onPcaStarted = null, Action onUmapStarted = null)
        {
            _currentOptions = SnapshotOf(options);
            _hvpProteinIds = hvpProteinIds == null ? null : new HashSet<string>(hvpProteinIds);
            _hideUnselected = hideUnselected;
            _onPcaStarted = onPcaStarted;
            _onUmapStarted = onUmapStarted;
        }

        /// <summary>
        /// A new engine for a UMAP over <paramref name="pca"/>'s PCA and preprocessing, with the options given (copied):
        /// the PCA results are taken over, nothing of <paramref name="pca"/> is changed.
        /// </summary>
        public static EmbeddingEngine ContinueFrom(EmbeddingEngine pca, ScatterPlotOptions options, Action onUmapStarted = null)
        {
            if (pca == null) throw new ArgumentNullException(nameof(pca));
            var next = new EmbeddingEngine(options, pca._hvpProteinIds, pca._hideUnselected, pca._onPcaStarted, onUmapStarted);
            next._pcaResult = pca._pcaResult;
            next._pcaProteinNames = pca._pcaProteinNames;
            next._dimRedRawFiles = pca._dimRedRawFiles;
            next._missingRate = pca._missingRate;
            next._excludedByPopulationFilter = pca._excludedByPopulationFilter;
            next._cohortTooSmall = pca._cohortTooSmall;
            next._pcaFailure = pca._pcaFailure;
            next._pcaConvergenceWarning = pca._pcaConvergenceWarning;
            next._depthPcCorrelation = pca._depthPcCorrelation;
            next._batchCorrectionWarning = pca._batchCorrectionWarning;
            next._batchesCorrected = pca._batchesCorrected;
            next._coverageFloorDropped = pca._coverageFloorDropped;
            next._coverageFloorWarning = pca._coverageFloorWarning;
            next._markersRescued = pca._markersRescued;
            next._embeddingCohortSize = pca._embeddingCohortSize;
            next._embeddingProteinCount = pca._embeddingProteinCount;
            next._depthRegressed = pca._depthRegressed;
            next._smoothingApplied = pca._smoothingApplied;
            next._hvpRankedOnCells = pca._hvpRankedOnCells;
            next._normalizedOver = pca._normalizedOver;
            return next;
        }

        /// <summary>
        /// The inputs the computation reads, copied: later changes to the shared legend sets, maps, predictions or
        /// settings cannot reach a computation that is already running.
        /// </summary>
        private static ScatterPlotOptions SnapshotOf(ScatterPlotOptions o)
        {
            if (o == null)
                return new ScatterPlotOptions();
            static HashSet<string> CopySet(HashSet<string> set) => set == null ? null : new HashSet<string>(set, set.Comparer);
            static Dictionary<string, T> CopyMap<T>(Dictionary<string, T> map) =>
                map == null ? null : new Dictionary<string, T>(map, map.Comparer);
            return new ScatterPlotOptions
            {
                UsePcaView = o.UsePcaView,
                UseUmapView = o.UseUmapView,
                UseLogLog = o.UseLogLog,
                ApplyBatchCorrection = o.ApplyBatchCorrection,
                BatchLabelPerFile = CopyMap(o.BatchLabelPerFile),
                BioConditionPerFile = CopyMap(o.BioConditionPerFile),
                PlatePerFile = CopyMap(o.PlatePerFile),
                // Only the label is read; the prediction objects themselves are edited in place by the threshold slider.
                CellTypePredictions = o.CellTypePredictions?.ToDictionary(
                    kv => kv.Key, kv => new CellTypePredictionResult { TopCellType = kv.Value?.TopCellType }),
                CheckedCellTypes = CopySet(o.CheckedCellTypes),
                CheckedBioConditions = CopySet(o.CheckedBioConditions),
                CheckedPlates = CopySet(o.CheckedPlates),
                ContaminantRatioExcludedRuns = CopySet(o.ContaminantRatioExcludedRuns),
                ExcludedByHandRuns = CopySet(o.ExcludedByHandRuns),
                ContaminantRatioCutoff = o.ContaminantRatioCutoff,
                AlwaysKeepProteins = CopySet(o.AlwaysKeepProteins),
                DimRedSettings = o.DimRedSettings?.Clone(),
            };
        }

        /// <summary>
        /// A key for the content an embedding is computed from: the data (its quantities with the protein columns in
        /// their order, runs, depths and conditions), the proteins used, the settings, the batch correction and its
        /// labels, the runs excluded by the contaminant cutoff, the protected markers, the cohort when unticked
        /// populations are hidden, and the cell-type labels when the embedding is guided by them. Equal keys give the
        /// same layout, so a stored one can be reused; any difference in what the computation reads gives a different
        /// key. The label purity shown with an unguided layout is not in the key: see <see cref="LabelPurityFor"/>.
        /// A data object is read once and taken as fixed from then on (the app builds a new one for every change); a
        /// caller that changes one in place calls <see cref="ForgetContentKeys"/> before asking for its key again.
        /// </summary>
        public static string ContentKey(ProteomicsData data, ScatterPlotOptions options, HashSet<string> hvpProteinIds,
            bool hideUnselected)
        {
            var settings = options?.DimRedSettings ?? DimensionReductionSettings.CreateDefaults();
            var text = new System.Text.StringBuilder()
                .Append("data:").Append(DataFingerprint(data)).Append(Line)
                .Append("proteins:").Append(JoinValues(hvpProteinIds)).Append(Line)
                .Append("settings:").Append(System.Text.Json.JsonSerializer.Serialize(settings)).Append(Line)
                .Append("excluded:").Append(JoinValues(options?.ContaminantRatioExcludedRuns)).Append(Line)
                .Append("excludedByHand:").Append(JoinValues(options?.ExcludedByHandRuns)).Append(Line)
                .Append("markers:").Append(JoinValues(options?.AlwaysKeepProteins)).Append(Line)
                .Append("cohort:").Append(CohortKey(options, hideUnselected)).Append(Line);
            if (options?.ApplyBatchCorrection == true)
            {
                text.Append("batch:").Append(JoinPairs(options.BatchLabelPerFile)).Append(Separator)
                    .Append(JoinPairs(options.BioConditionPerFile)).Append(Line);
            }
            if (settings.UseGuidedEmbedding)
                text.Append("guided:").Append(LabelsKey(options?.CellTypePredictions)).Append(Line);

            byte[] hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text.ToString()));
            return Convert.ToHexString(hash);
        }

        /// <summary>
        /// Which cells may enter the embedding. While grey dots are shown, unticked populations are still on screen and
        /// still define the axes, so the cohort is everything. Once they are hidden, the ticked sets and what each run
        /// is (plate, predicted cell type) are part of the cohort's identity. Values are joined with a separator, so
        /// {"AB","C"} and {"A","BC"} differ, and a category that is not filtered (null) differs from one with nothing
        /// ticked (empty).
        /// </summary>
        public static string CohortKey(ScatterPlotOptions options, bool hideUnselected)
        {
            if (!hideUnselected) return "ALL";
            static string Ticked(HashSet<string> set) => set == null ? "*" : "[" + JoinValues(set) + "]";
            return "HIDE|" + Ticked(options?.CheckedCellTypes)
                 + "|" + Ticked(options?.CheckedBioConditions)
                 + "|" + Ticked(options?.CheckedPlates)
                 + "|" + JoinPairs(options?.PlatePerFile)
                 + "|" + LabelsKey(options?.CellTypePredictions);
        }

        /// <summary>The cell-type label of every run, joined by run name ("*" when there are no predictions).</summary>
        private static string LabelsKey(Dictionary<string, CellTypePredictionResult> predictions) =>
            JoinPairs(predictions?.ToDictionary(kv => kv.Key, kv => kv.Value?.TopCellType));

        private const char Separator = (char)0x1F;
        private const char Line = (char)0x0A;

        private static string JoinValues(IEnumerable<string> values) =>
            values == null ? "*" : string.Join(Separator, values.OrderBy(v => v, StringComparer.Ordinal));

        private static string JoinPairs<T>(IDictionary<string, T> map) =>
            map == null
                ? "*"
                : string.Join(Separator, map.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv =>
                    kv.Key + "=" + Convert.ToString(kv.Value, System.Globalization.CultureInfo.InvariantCulture)));

        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<ProteomicsData, string> Fingerprints = new();

        /// <summary>
        /// Computes and keeps the data fingerprint of <paramref name="data"/> (a pass over every quantity, about half a
        /// second for 3,000 runs by 5,000 proteins), so a caller can do it on a worker thread before asking for keys.
        /// </summary>
        public static void PrepareContentKey(ProteomicsData data) => DataFingerprint(data);

        /// <summary>
        /// Forgets every data fingerprint read so far, so the next key of a data object reads its values again: the way
        /// to say that data objects were changed in place (ScatterPlotControl.InvalidateCaches calls it).
        /// </summary>
        public static void ForgetContentKeys() => Fingerprints.Clear();

        /// <summary>
        /// A fingerprint of everything the computation reads from a data object: every quantity (a sum of per-entry
        /// hashes, so the order of the runs inside a protein's row, which the computation never depends on, does not
        /// count), the protein columns in their order (the PCA takes them in that order, and the order can change its
        /// result: two tied columns in the other order give a mirrored component), the run list in order, the per-run protein counts (cell depth) and the
        /// conditions. Computed once per data object, until <see cref="ForgetContentKeys"/>.
        /// </summary>
        private static string DataFingerprint(ProteomicsData data)
        {
            if (data == null) return "none";
            return Fingerprints.GetValue(data, d =>
            {
                static ulong Mix(ulong x)
                {
                    x ^= x >> 33;
                    x *= 0xff51afd7ed558ccdUL;
                    x ^= x >> 33;
                    x *= 0xc4ceb9fe1a85ec53UL;
                    x ^= x >> 33;
                    return x;
                }
                static ulong Text(string t)
                {
                    ulong h = 1469598103934665603UL;
                    foreach (char c in t ?? "")
                    {
                        h ^= c;
                        h *= 1099511628211UL;
                    }
                    return h;
                }

                ulong entries = 0, depths = 0, conditions = 0, runs = 0, columns = 0;
                long count = 0;
                var runHashes = new Dictionary<string, ulong>(StringComparer.Ordinal);
                foreach (var (protein, row) in d.ProteinQuantMatrix)
                {
                    ulong p = Text(protein);
                    columns = Mix(columns ^ p);
                    foreach (var (run, value) in row)
                    {
                        if (!runHashes.TryGetValue(run, out ulong r))
                            runHashes[run] = r = Mix(Text(run));
                        entries += Mix(p ^ r ^ Mix((ulong)BitConverter.DoubleToInt64Bits(value)));
                        count++;
                    }
                }
                foreach (var (run, n) in d.ProteinCountPerFile)
                    depths += Mix(Text(run) ^ Mix((ulong)n));
                foreach (var (run, condition) in d.BiologicalConditionPerFile)
                    conditions += Mix(Text(run) ^ Mix(Text(condition)));
                foreach (var run in d.RawFileNames)
                    runs = Mix(runs ^ Text(run));
                return string.Join("-", entries, count, columns, runs, depths, conditions);
            });
        }

        private readonly object _otherLabelsPurityLock = new();
        private (string Labels, double? Purity)? _otherLabelsPurity;
        private string _ownLabels;

        /// <summary>
        /// The kNN label purity of this embedding's PCA space for the cell-type labels in <paramref name="predictions"/>:
        /// the purity computed with the layout when they are the labels it was computed with, otherwise computed here for
        /// them (the last such result is kept). A layout reused under new labels so shows the purity of the labels on
        /// screen. Null without a UMAP layout or labels. Safe on a worker thread.
        /// </summary>
        public double? LabelPurityFor(Dictionary<string, CellTypePredictionResult> predictions)
        {
            if (_umapResult == null)
                return null;
            string labels = LabelsKey(predictions);
            _ownLabels ??= LabelsKey(_currentOptions?.CellTypePredictions);
            if (string.Equals(labels, _ownLabels, StringComparison.Ordinal))
                return _labelPurity;
            lock (_otherLabelsPurityLock)
            {
                if (_otherLabelsPurity is { } kept && string.Equals(kept.Labels, labels, StringComparison.Ordinal))
                    return kept.Purity;
            }

            // As at the UMAP step: the PCs the layout used and its neighbour count.
            double? purity = null;
            if (predictions != null && predictions.Count > 0 && _pcaResult != null && _dimRedRawFiles != null)
            {
                var settings = _currentOptions?.DimRedSettings ?? DimensionReductionSettings.CreateDefaults();
                int nSamples = _pcaResult.Scores.GetLength(0);
                int nPcsToUse = Math.Min(settings.NumPcsForUmap, _pcaResult.Scores.GetLength(1));
                int neighbors = Math.Min(settings.UmapNeighbors, nSamples - 1);
                purity = ComputeLabelPurity(_dimRedRawFiles, nPcsToUse, neighbors, predictions);
            }
            lock (_otherLabelsPurityLock)
                _otherLabelsPurity = (labels, purity);
            return purity;
        }

        /// <summary>
        /// A cell-type label that names a class: not empty and no outcome (Undetermined, Unassigned or Ambiguous, see
        /// <see cref="ClassificationOutcome"/>). The guided embedding and the label purity read labels through this when
        /// <see cref="DimensionReductionSettings.ClassifiedLabelsOnly"/> is on.
        /// </summary>
        public static bool IsClassifiedLabel(string label) => !string.IsNullOrEmpty(label) && !ClassificationOutcome.IsOutcome(label);

        // The label a reader of cell types takes for a cell: every non-empty label, or with ClassifiedLabelsOnly only a
        // classified one; null leaves the cell unlabelled.
        private static string LabelForEmbedding(CellTypePredictionResult prediction, DimensionReductionSettings settings)
        {
            string label = prediction?.TopCellType;
            if (string.IsNullOrEmpty(label))
                return null;
            return settings?.ClassifiedLabelsOnly == true && !IsClassifiedLabel(label) ? null : label;
        }

        /// <summary>The classes of the guided embedding's one-hot columns in the last UMAP, in column order; empty when unguided.</summary>
        public IReadOnlyList<string> GuidedClasses => _guidedClasses ?? Array.Empty<string>();
        private string[] _guidedClasses;

        public PcaResult PcaResult => _pcaResult;
        public List<string> PcaProteinNames => _pcaProteinNames;
        public float[][] UmapResult => _umapResult;
        public double? LabelPurity => _labelPurity;
        /// <summary>The runs, in row order, that the PCA and UMAP were computed on.</summary>
        public List<string> DimRedRawFiles => _dimRedRawFiles;

        /// <summary>
        /// The genes declared as key markers in the project, every cell type's, for <see cref="ScatterPlotOptions.AlwaysKeepProteins"/>:
        /// they pass the detection floor of the embedding. Null when no project is open or none is declared. A read that
        /// fails throws: it is not the same as no markers, because the embedding would silently lose them.
        /// </summary>
        public static async System.Threading.Tasks.Task<HashSet<string>> KeyMarkerGenesAsync(ProjectDatabaseService db)
        {
            if (db == null)
                return null;
            var markers = await db.LoadAllKeyMarkersAsync();
            var genes = new HashSet<string>(markers.Values.SelectMany(g => g).Where(g => !string.IsNullOrWhiteSpace(g))
                .Select(g => g.Trim()), StringComparer.OrdinalIgnoreCase);
            return genes.Count == 0 ? null : genes;
        }

        /// <summary>A copy of the inputs this engine computes from (the options as the Explorer handed them over).</summary>
        public ScatterPlotOptions Options => SnapshotOf(_currentOptions);

        /// <summary>The highly variable proteins handed in (null: every protein), and whether hidden populations leave the cohort.</summary>
        public IReadOnlyCollection<string> HvpProteinIds => _hvpProteinIds;
        public bool HideUnselected => _hideUnselected;
        /// <summary>
        /// Fraction of the embedding's matrix that was NOT measured and had to be filled in. Surfaced so the user can
        /// see how much of the picture is imputed rather than observed - at 60% missingness the embedding is
        /// substantially a statement about detection, not abundance.
        /// </summary>
        public double LastMissingRate => _missingRate;
        /// <summary>Cells left out because their population was unchecked AND grey dots are hidden.</summary>
        public int LastExcludedByPopulationFilter => _excludedByPopulationFilter;
        /// <summary>True when the attempt had too few cells to embed (fewer than 3).</summary>
        public bool LastCohortTooSmall => _cohortTooSmall;
        public string PcaFailure => _pcaFailure;
        public string UmapFailure => _umapFailure;
        /// <summary>Names the PCA components that did not converge; null when all converged.</summary>
        public string PcaConvergenceWarning => _pcaConvergenceWarning;

        /// <summary>
        /// Why the PCA (or, with <paramref name="umapView"/>, the UMAP) could not be computed or drawn, or null when it
        /// was or was not attempted. A UMAP whose PCA failed fails for the PCA's reason. The PCA view draws the first two
        /// components, so a PCA with fewer (two proteins give one) cannot be drawn and says so.
        /// </summary>
        public string EmbeddingFailure(bool umapView) => umapView ? (_pcaFailure ?? _umapFailure) : (_pcaFailure ?? PcaViewFailure());

        /// <summary>
        /// The components of <paramref name="pca"/> that can be read: the ones it extracted, each with its scores and its
        /// share of the variance. 0 for no result.
        /// </summary>
        public static int ComponentCount(PcaResult pca) =>
            pca?.Scores == null || pca.VarianceExplained == null ? 0
                : Math.Min(pca.ExtractedComponents, Math.Min(pca.Scores.GetLength(1), pca.VarianceExplained.Length));

        // Why the PCA view, which draws PC1 against PC2, cannot draw the stored PCA; null when it can (or there is none).
        private string PcaViewFailure()
        {
            if (_pcaResult == null)
                return null;
            int components = ComponentCount(_pcaResult);
            if (components >= 2)
                return null;
            int proteins = _pcaProteinNames?.Count ?? 0;
            return $"The PCA view needs 2 components; {proteins} {(proteins == 1 ? "protein gives" : "proteins give")} {components}";
        }

        /// <summary>
        /// Header note for components that did not converge, e.g. "PCA: PC2 and PC4 did not converge within 500
        /// iterations"; null when every component converged.
        /// </summary>
        public static string PcaConvergenceNote(bool[] componentConverged, int maxIterations)
        {
            if (componentConverged == null) return null;
            var failed = new List<string>();
            for (int h = 0; h < componentConverged.Length; h++)
                if (!componentConverged[h]) failed.Add($"PC{h + 1}");
            if (failed.Count == 0) return null;
            string names = failed.Count == 1
                ? failed[0]
                : string.Join(", ", failed.Take(failed.Count - 1)) + " and " + failed[^1];
            return $"PCA: {names} did not converge within {maxIterations} iterations";
        }

        /// <summary>
        /// Whether a run survives the legend's checked-population filters, using EXACTLY the rule
        /// UpdateSelectionWithFilters applies when it decides what to grey: a run with no value for a category
        /// always passes that category; a run WITH a value passes only if that value is checked. Sharing the rule
        /// is the point - if the embedding dropped a different set than the display greys, the two would disagree.
        /// </summary>
        private bool PassesCheckedPopulationFilters(string rawFile, ProteomicsData data)
        {
            var o = _currentOptions;
            if (o == null) return true;

            // Cell type
            string cellType = null;
            if (o.CellTypePredictions != null && o.CellTypePredictions.TryGetValue(rawFile, out var pred))
                cellType = pred?.TopCellType;
            if (!string.IsNullOrEmpty(cellType))
            {
                if (o.CheckedCellTypes != null && !o.CheckedCellTypes.Contains(cellType))
                    return false;
            }

            // Biological condition
            string condition = null;
            if (data?.BiologicalConditionPerFile != null)
                data.BiologicalConditionPerFile.TryGetValue(rawFile, out condition);
            if (!string.IsNullOrEmpty(condition))
            {
                if (o.CheckedBioConditions != null && !o.CheckedBioConditions.Contains(condition))
                    return false;
            }

            // Plate
            string plate = null;
            if (o.PlatePerFile != null)
                o.PlatePerFile.TryGetValue(rawFile, out plate);
            if (!string.IsNullOrEmpty(plate))
            {
                if (o.CheckedPlates != null && !o.CheckedPlates.Contains(plate))
                    return false;
            }

            return true;
        }
            private string _batchCorrectionWarning;
            private int _batchesCorrected;
            private string _guidanceWarning;
            private int _coverageFloorDropped;
            private int _markersRescued;
            private int _embeddingCohortSize;
            private int _embeddingProteinCount;
            private int _hvpRankedOnCells;
            private int _normalizedOver;
            private string _umapEngineUsed;
            private string _umapEngineWarning;
            private string _coverageFloorWarning;
            private bool _depthRegressed;
            private int _smoothingApplied;
            private double _depthPcCorrelation = double.NaN;

            /// <summary>Proteins removed by the detection-completeness floor in the last embedding.</summary>
            public int CoverageFloorDropped => _coverageFloorDropped;
            /// <summary>Set when the floor was ignored because it left too few proteins.</summary>
            public string CoverageFloorWarning => _coverageFloorWarning;
            /// <summary>
            /// Protein groups of declared key markers kept below the detection floor in the last embedding; 0 when the floor
            /// fell back to the unfiltered list and so kept nothing out.
            /// </summary>
            public int MarkersRescued => _markersRescued;
            /// <summary>
            /// Number of cells the last embedding was actually computed on. This is not always the number of
            /// points highlighted in the grid: population filters and Hide Grey Dots change the cohort the
            /// axes are built from, and two embeddings on different cohorts are not comparable.
            /// </summary>
            public int EmbeddingCohortSize => _embeddingCohortSize;

            /// <summary>Proteins that actually entered the last embedding, after HVP selection and the detection floor.</summary>
            public int EmbeddingProteinCount => _embeddingProteinCount;

            /// <summary>
            /// Cells the highly-variable-protein ranking of the last embedding was computed on: the embedding cohort when
            /// Hide Grey Dots removed populations from it, otherwise every cell the filters kept. 0 without the HVP filter.
            /// </summary>
            public int HvpRankedOnCells => _hvpRankedOnCells;

            /// <summary>How many proteins the last embedding took each cell's median or total over; 0 without per-cell normalisation.</summary>
            public int NormalizedOver => _normalizedOver;

            /// <summary>Human-readable UMAP engine actually used for the last layout (after any fallback).</summary>
            public string UmapEngineUsed => _umapEngineUsed;

            /// <summary>Set when uwot was requested but could not run, and the legacy engine was used instead.</summary>
            public string UmapEngineWarning => _umapEngineWarning;
            /// <summary>True when sequencing depth was regressed out of the last embedding.</summary>
            public bool DepthRegressed => _depthRegressed;
            /// <summary>k actually used for kNN smoothing in the last embedding (0 = not smoothed).</summary>
            public int SmoothingApplied => _smoothingApplied;
            /// <summary>
            /// Largest |Spearman| between any of the leading principal components and the per-cell count of
            /// quantified proteins. This is the number that says whether the picture is a proteome or a map of
            /// how deeply each cell was measured; above roughly 0.5 the embedding should not be trusted as
            /// biology. NaN until an embedding has been computed.
            /// </summary>
            public double DepthPcCorrelation => _depthPcCorrelation;
            /// <summary>Non-null after the last preprocessing when batch correction was skipped, fell back to
            /// plate-only, or failed; surfaced to the user by the host control. Null = clean correction (or none).</summary>
            public string BatchCorrectionWarning => _batchCorrectionWarning;

            /// <summary>The plates whose offsets batch correction removed from the last embedding; 0 when nothing was corrected.</summary>
            public int BatchesCorrected => _batchesCorrected;

            /// <summary>Set when a guided layout was asked for and the last UMAP had nothing to guide it by.</summary>
            public string GuidanceWarning => _guidanceWarning;

            /// <summary>
            /// Maps each run's biological condition to an integer covariate for ComBat to preserve. Null, with the warning to
            /// show once the plates are corrected without it in <paramref name="notProtected"/>, when no run has a condition,
            /// when some lack one (a partial covariate is not risked) and when all have the same (nothing to protect).
            /// </summary>
            private List<int> BuildConditionCovariate(List<string> rawFiles, out string notProtected)
            {
                var perFile = _currentOptions?.BioConditionPerFile;
                var conds = rawFiles.Select(rf => perFile != null && perFile.TryGetValue(rf, out var c) ? c : null).ToList();
                int without = conds.Count(string.IsNullOrEmpty);
                var distinct = conds.Distinct().ToList();
                notProtected = without == conds.Count
                    ? "Batch correction: no biological condition set, corrected for plate only (biology not protected)."
                    : without > 0
                    ? $"Batch correction: {without} of {conds.Count} cells {(without == 1 ? "has" : "have")} no biological condition, so none is protected: corrected for plate only. Give every cell a condition to protect them."
                    : distinct.Count < 2
                    ? "Batch correction: every cell has the same biological condition, so there was none to protect: corrected for plate only."
                    : null;
                if (notProtected != null)
                    return null;

                var idx = new Dictionary<string, int>();
                for (int i = 0; i < distinct.Count; i++) idx[distinct[i]] = i;
                return conds.Select(c => idx[c]).ToList();
            }

            /// <summary>
            /// Builds the preprocessed matrix for dimensionality reduction.
            /// Pipeline: select proteins (HVP or all) → per-cell normalisation and log2 → depth regression → ComBat → kNN
            /// smoothing → z-score scaling → clip (<see cref="ZScoreColumns"/>). With
            /// <see cref="DimensionReductionSettings.AllStepsOnMeasuredValues"/> every step reads measured values and the
            /// missing ones are filled after depth regression; without it they are filled first.
            /// </summary>
            private double[,] BuildPreprocessedMatrix(
                ProteomicsData data,
                DimensionReductionSettings settings,
                out List<string> proteins,
                out List<string> rawFiles)
            {
                    _batchCorrectionWarning = null; // cleared each run; set below if correction is skipped/falls back/fails
                    _batchesCorrected = 0;
                    rawFiles = data.RawFileNames.ToList();

                    // Exclude contaminant-ratio-cutoff runs from dimensionality reduction
                    var excluded = _currentOptions?.ContaminantRatioExcludedRuns;
                    if (excluded != null && excluded.Count > 0)
                    {
                        rawFiles = rawFiles.Where(rf => !excluded.Contains(rf)).ToList();

                    }
                    var excludedByHand = _currentOptions?.ExcludedByHandRuns;
                    if (excludedByHand != null && excludedByHand.Count > 0)
                        rawFiles = rawFiles.Where(rf => !excludedByHand.Contains(rf)).ToList();

                    // "Hide Grey Dots" means the unchecked populations are GONE, not merely dimmed - so they must
                    // not shape the embedding either. While they are only greyed they remain part of the dataset
                    // being displayed, and leaving them in the matrix is the honest choice: the axes are defined
                    // by everything on screen. Once the user hides them, continuing to let them define the
                    // variance structure, the HVP ranking, the per-protein z-scores and the UMAP neighbour graph
                    // would place the surviving cells in a space partly built from data the user has removed.
                    _excludedByPopulationFilter = 0;
                    int cellsBeforeHiding = rawFiles.Count;
                    if (_hideUnselected)
                    {
                        int beforeChecked = rawFiles.Count;
                        rawFiles = rawFiles.Where(rf => PassesCheckedPopulationFilters(rf, data)).ToList();
                        _excludedByPopulationFilter = beforeChecked - rawFiles.Count;
                    }

                    // Determine which proteins to use - HVPs if available, otherwise all
                _hvpRankedOnCells = 0;
                if (_hvpProteinIds != null && _hvpProteinIds.Count > 0)
                {
                    // The ranking handed in was computed over every cell the filters kept. With populations hidden the
                    // embedding is about the cells left, so the ranking is computed again over them; a population the
                    // user removed must not decide which proteins are variable.
                    var hvpIds = _hvpProteinIds;
                    _hvpRankedOnCells = cellsBeforeHiding;
                    if (_excludedByPopulationFilter > 0 && settings?.UseHvpFilter == true)
                    {
                        var cohortRanking = HighlyVariableProteinsService.TopProteinsOver(data, rawFiles, settings.HvpCount);
                        if (cohortRanking != null)
                        {
                            hvpIds = cohortRanking;
                            _hvpRankedOnCells = rawFiles.Count;
                        }
                    }
                    proteins = data.ProteinQuantMatrix.Keys
                        .Where(p => hvpIds.Contains(p))
                        .ToList();

                }
                else
                {
                    // A protein group identified without a value in any of these runs has nothing to embed.
                    proteins = data.ProteinQuantMatrix.Where(row => row.Value.Count > 0).Select(row => row.Key).ToList();

                }

                // Detection-completeness floor. Applied HERE, on the protein list this embedding uses, rather
                // than in DataFilterService.ComputeHvpResults - those HVP results are shared with the protein
                // matrix tab, and classification must stay untouched. A protein quantified in only a handful of
                // cells contributes mostly imputed values, so its column encodes which cells detected it (their
                // depth) instead of how much protein they held.
                _coverageFloorDropped = 0;
                _coverageFloorWarning = null;
                Func<IEnumerable<string>, (List<string> Kept, int Rescued)> aboveFloor = null;
                if (settings != null && settings.MinDetectionRate > 0 && rawFiles.Count > 0)
                {
                    var fileSet = new HashSet<string>(rawFiles);
                    int need = (int)Math.Ceiling(settings.MinDetectionRate * rawFiles.Count);
                    // Key markers pass the floor: a protein is kept when its id or one of its genes is declared.
                    var keepAlways = _currentOptions?.AlwaysKeepProteins is { Count: > 0 } declared
                        ? new HashSet<string>(declared, StringComparer.OrdinalIgnoreCase)
                        : null;
                    bool IsKeyMarker(string protein) =>
                        keepAlways.Contains(protein)
                        || (data.ProteinToGeneMap.TryGetValue(protein, out var genes) && !string.IsNullOrEmpty(genes)
                            && genes.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Any(keepAlways.Contains));
                    aboveFloor = candidates =>
                    {
                        int rescued = 0;
                        var kept = candidates.Where(pr =>
                        {
                            if (!data.ProteinQuantMatrix.TryGetValue(pr, out var perFile)) return false;
                            int seen = 0;
                            foreach (var kv in perFile)
                                if (kv.Value > 0 && fileSet.Contains(kv.Key)) seen++;
                            if (seen >= need) return true;
                            // Below the floor, but a declared marker: keep it and count its protein group, so the header can say so.
                            if (seen > 0 && keepAlways != null && IsKeyMarker(pr)) { rescued++; return true; }
                            return false;
                        }).ToList();
                        return (kept, rescued);
                    };
                    (var surviving, _markersRescued) = aboveFloor(proteins);

                    // Never hand PCA a near-empty matrix because the floor was set too high; fall back to the
                    // unfiltered list and say so rather than silently producing a meaningless embedding.
                    if (surviving.Count >= 20)
                    {
                        _coverageFloorDropped = proteins.Count - surviving.Count;
                        proteins = surviving;
                    }
                    else
                    {
                        // The floor did not take effect, so it rescued nothing.
                        _markersRescued = 0;
                        aboveFloor = null;
                        _coverageFloorWarning = "Detection floor " + settings.MinDetectionRate.ToString("P0") +
                            " left only " + surviving.Count + " proteins - floor ignored for this view.";
                    }
                }

                int nSamples = rawFiles.Count;
                int nProteins = proteins.Count;
                _embeddingCohortSize = nSamples;
                _embeddingProteinCount = nProteins;

                // Build matrix: rows = samples, columns = proteins (log2 transformed).
                // `observed` tracks which entries are real measurements, because in log2 space a written 0 is
                // indistinguishable from a genuine abundance and must not be treated as one.
                double[,] matrix = new double[nSamples, nProteins];
                bool[,] observed = new bool[nSamples, nProteins];

                // Each kept protein's quantities are read from its own row of the data, one lookup in the cohort's run
                // index per stored value, instead of two dictionary lookups for every cell and protein; a value of a run
                // outside the cohort is skipped, and a run listed twice fills both of its matrix rows. Nothing larger
                // than the matrix is allocated, and each cell's values are taken in protein order as before, so the
                // input is the same to the bit.
                var rowOfRun = new Dictionary<string, int>(nSamples, StringComparer.Ordinal);
                var nextRowOfRun = new int[nSamples];
                for (int i = nSamples - 1; i >= 0; i--)
                {
                    nextRowOfRun[i] = rowOfRun.TryGetValue(rawFiles[i], out int later) ? later : -1;
                    rowOfRun[rawFiles[i]] = i;
                }
                var proteinRows = proteins.Select(pr => data.ProteinQuantMatrix[pr]).ToArray();

                // The proteins a cell's total or median is taken over: those above the detection floor, before the variable
                // ones are picked. The variable ones are what differs between populations, and with the proteins below the
                // floor, which mostly deep cells have, the median would fall with depth. By the earlier rule: those embedded.
                bool allOnMeasured = settings?.AllStepsOnMeasuredValues == true;
                var scaleRows = proteinRows;
                if (allOnMeasured && _hvpProteinIds is { Count: > 0 })
                {
                    var measured = data.ProteinQuantMatrix.Where(row => row.Value.Count > 0).Select(row => row.Key);
                    scaleRows = (aboveFloor == null ? measured : aboveFloor(measured).Kept).Select(pr => data.ProteinQuantMatrix[pr]).ToArray();
                }
                _normalizedOver = settings == null || settings.Normalization == Models.CellNormalization.None ? 0 : scaleRows.Length;

                // Optional per-cell scaling BEFORE the log: equalises how much material each cell contributed, so
                // that input amount / cell size / depth does not masquerade as biology in the embedding.
                var cellScale = new double[nSamples];
                for (int i = 0; i < nSamples; i++) cellScale[i] = 1.0;
                if (settings?.Normalization == Models.CellNormalization.TotalIntensity)
                {
                    var totals = new double[nSamples];
                    foreach (var row in scaleRows)
                        foreach (var (run, v) in row)
                            if (v > 0 && rowOfRun.TryGetValue(run, out int first))
                                for (int i = first; i >= 0; i = nextRowOfRun[i])
                                    totals[i] += v;
                    var positive = totals.Where(t => t > 0).ToList();
                    double reference = positive.Count > 0 ? positive.Average() : 0;
                    for (int i = 0; i < nSamples; i++)
                        cellScale[i] = (totals[i] > 0 && reference > 0) ? reference / totals[i] : 1.0;
                }

                // Entries left unset stay 0 and unobserved: provisional, replaced below unless MissingValues == Zero.
                for (int j = 0; j < nProteins; j++)
                    foreach (var (run, value) in proteinRows[j])
                        if (value > 0 && rowOfRun.TryGetValue(run, out int first))
                            for (int i = first; i >= 0; i = nextRowOfRun[i])
                            {
                                matrix[i, j] = Math.Log2(value * cellScale[i] + 1);
                                observed[i, j] = true;
                            }

                // Median-centre each cell over its OBSERVED proteins. Robust to missingness, and the standard
                // single-cell choice: it removes the per-cell offset without letting undetected proteins vote.
                if (settings?.Normalization == Models.CellNormalization.MedianCentre)
                {
                    List<double>[] whole = allOnMeasured ? MeasuredLog2(scaleRows, rowOfRun, nextRowOfRun) : null;
                    for (int i = 0; i < nSamples; i++)
                    {
                        var vals = whole?[i] ?? new List<double>(nProteins);
                        if (whole == null)
                            for (int j = 0; j < nProteins; j++) if (observed[i, j]) vals.Add(matrix[i, j]);
                        if (vals.Count == 0) continue;
                        double median = RobustStats.Median(vals);
                        for (int j = 0; j < nProteins; j++) if (observed[i, j]) matrix[i, j] -= median;
                        if (whole != null) whole[i] = null;     // read once; let it go
                    }
                }

                // Fill unobserved entries. Writing 0 makes "not measured" look like a measured low abundance, which
                // with 40-70% missingness drags each protein's centre down and inflates its variance - so the
                // default substitutes the protein's mean over the cells where it WAS seen, leaving that centre
                // unchanged. Zero remains available to reproduce analyses made before this option existed.
                _missingRate = 0;
                int missingCount = 0;
                for (int i = 0; i < nSamples; i++)
                    for (int j = 0; j < nProteins; j++)
                        if (!observed[i, j]) missingCount++;
                if (nSamples > 0 && nProteins > 0)
                    _missingRate = (double)missingCount / (nSamples * nProteins);

                // With every step on measured values this waits until depth is regressed out.
                if (settings?.MissingValues == Models.MissingValueMode.ProteinMean && !allOnMeasured)
                    FillWithProteinMeans(matrix, observed);

                // Regress out sequencing depth (proteins quantified per cell). Depth is the dominant nuisance
                // axis in single-cell proteomics: it routinely lands in the leading principal components, and
                // when it also differs between experimental groups it produces a "difference" that is really a
                // difference in how deeply each group was measured. Removing it linearly is the conservative
                // standard fix, and costs almost nothing when depth carries no biology.
                _depthRegressed = false;
                if (settings != null && settings.RegressDepth && nSamples > 2 && nProteins > 0)
                {
                    // Depth is the cell's WHOLE-proteome protein count. Counting only within this embedding's
                    // own protein list is nearly constant once a detection floor is on (every surviving protein is
                    // seen in most cells), so it would regress out almost nothing while claiming to remove depth.
                    var depth = new double[nSamples];
                    for (int i = 0; i < nSamples; i++)
                        depth[i] = CellDepth(data, rawFiles[i]);

                    // When batch correction will run, regress only the WITHIN-plate part of depth. Plates usually
                    // differ in depth, so one global slope also absorbs part of the plate effect; ComBat then removes
                    // the plate means again and the two corrections fight, re-creating a depth axis. Centring depth
                    // inside each plate leaves between-plate differences to ComBat, which is built for them.
                    int[] groups = null;
                    var plateOf = _currentOptions?.BatchLabelPerFile;
                    if (_currentOptions?.ApplyBatchCorrection == true && plateOf != null)
                    {
                        var labels = rawFiles.Select(rf => plateOf.TryGetValue(rf, out int pid) ? pid : 0).ToArray();
                        if (labels.Distinct().Count() >= 2)
                        {
                            groups = labels;
                            foreach (var grp in Enumerable.Range(0, nSamples).GroupBy(i => labels[i]))
                            {
                                double m = grp.Average(i => depth[i]);
                                foreach (int i in grp) depth[i] -= m;
                            }
                        }
                    }
                    double dMean = depth.Average();
                    double dSs = 0;
                    for (int i = 0; i < nSamples; i++) dSs += (depth[i] - dMean) * (depth[i] - dMean);
                    if (dSs > 1e-12)
                    {
                        var x = new double[nSamples];
                        for (int i = 0; i < nSamples; i++) x[i] = depth[i] - dMean;
                        if (allOnMeasured)
                            RegressMeasured(matrix, observed, x, groups);
                        for (int j = 0; j < nProteins && !allOnMeasured; j++)
                        {
                            double dot = 0;
                            for (int i = 0; i < nSamples; i++) dot += x[i] * matrix[i, j];
                            double beta = dot / dSs;
                            for (int i = 0; i < nSamples; i++) matrix[i, j] -= beta * x[i];
                        }
                        _depthRegressed = true;
                    }
                }
                if (settings?.MissingValues == Models.MissingValueMode.ProteinMean && allOnMeasured)
                    FillWithProteinMeans(matrix, observed);

                // Apply batch correction if enabled. ComBat removes plate (batch) effects; we pass the biological
                // condition as a covariate so real condition differences are preserved, and fall back to plate-only
                // (with a warning) when condition can't be separated from plate.
                if (_currentOptions?.ApplyBatchCorrection == true)
                {
                    var batchLabels = rawFiles
                        .Select(rf => _currentOptions.BatchLabelPerFile != null && _currentOptions.BatchLabelPerFile.TryGetValue(rf, out int plateId) ? plateId : 0)
                        .ToList();
                    if (batchLabels.Distinct().Count() < 2)
                        _batchCorrectionWarning = "Batch correction: all cells of the embedding are on one plate, so there was nothing to correct.";

                    if (batchLabels.Distinct().Count() >= 2 && settings?.CombatOnObservedValues == true)
                    {
                        // Estimated and applied on the measured values; the missing ones are filled afterwards.
                        CorrectMeasuredBatches(matrix, observed, batchLabels, BuildConditionCovariate(rawFiles, out string notProtected), notProtected, settings.MissingValues, allOnMeasured);
                    }
                    else if (batchLabels.Distinct().Count() >= 2)
                    {
                        var combat = new ComBatService();
                        var covariate = BuildConditionCovariate(rawFiles, out string notProtected); // biological condition, or null if unusable

                        var result = covariate != null
                            ? combat.Apply(matrix, batchLabels, covariate)
                            : combat.Apply(matrix, batchLabels);

                        if (result.Success)
                        {
                            matrix = result.CorrectedData;
                            _batchesCorrected = batchLabels.Distinct().Count();
                            if (covariate == null)
                                _batchCorrectionWarning = notProtected;
                        }
                        else if (covariate != null)
                        {
                            // Condition is confounded with plate (singular design) → still remove plate effects, but warn.
                            var batchOnly = combat.Apply(matrix, batchLabels);
                            if (batchOnly.Success)
                            {
                                matrix = batchOnly.CorrectedData;
                                _batchesCorrected = batchLabels.Distinct().Count();
                                _batchCorrectionWarning = $"Batch correction: {WhyPlateOnly(result)}, corrected for plate only; condition differences that align with plates may be removed.";
                            }
                            else
                            {
                                _batchCorrectionWarning = "Batch correction failed (" + batchOnly.ErrorMessage + "), showing uncorrected data.";
                            }
                        }
                        else
                        {
                            _batchCorrectionWarning = "Batch correction failed (" + result.ErrorMessage + "), showing uncorrected data.";
                        }
                    }
                }

                // Optional kNN-graph smoothing (MAGIC-style diffusion), placed after batch correction so that
                // neighbours are found in corrected space. Each cell becomes a distance-weighted average of
                // itself and its k nearest neighbours, which suppresses per-cell sampling noise. It also makes
                // clusters look more discrete than the underlying data supports, which is why it defaults to off
                // and is surfaced in the plot header: a figure that used it has to say so.
                _smoothingApplied = 0;
                if (settings != null && settings.SmoothingNeighbors > 0 && nSamples > 3 && nProteins > 0)
                {
                    int k = Math.Min(settings.SmoothingNeighbors, nSamples - 1);
                    int steps = Math.Max(1, settings.SmoothingSteps);

                    // Neighbours are taken in the current feature space. With a few hundred cells the direct
                    // O(n^2) distance computation is cheaper than building an index.
                    var dist = new double[nSamples, nSamples];
                    for (int i = 0; i < nSamples; i++)
                        for (int j = i + 1; j < nSamples; j++)
                        {
                            double s2 = 0;
                            for (int c = 0; c < nProteins; c++)
                            {
                                double d = matrix[i, c] - matrix[j, c];
                                s2 += d * d;
                            }
                            double dd = Math.Sqrt(s2);
                            dist[i, j] = dd; dist[j, i] = dd;
                        }

                    var w = new double[nSamples, nSamples];
                    for (int i = 0; i < nSamples; i++)
                    {
                        var order = Enumerable.Range(0, nSamples).Where(j => j != i)
                            .OrderBy(j => dist[i, j]).Take(k).ToList();
                        double sigma = Math.Max(dist[i, order[order.Count - 1]], 1e-9);
                        double sum = 1.0;               // the cell keeps weight 1 on itself
                        w[i, i] = 1.0;
                        foreach (int j in order)
                        {
                            double ww = Math.Exp(-Math.Pow(dist[i, j] / sigma, 2));
                            w[i, j] = ww; sum += ww;
                        }
                        for (int j = 0; j < nSamples; j++) w[i, j] /= sum;
                    }

                    for (int s = 0; s < steps; s++)
                    {
                        var next = new double[nSamples, nProteins];
                        for (int i = 0; i < nSamples; i++)
                            for (int j = 0; j < nSamples; j++)
                            {
                                double wij = w[i, j];
                                if (wij == 0) continue;
                                for (int c = 0; c < nProteins; c++) next[i, c] += wij * matrix[j, c];
                            }
                        matrix = next;
                        // A value averaged over a cell that measured the protein is one the z-scores have to keep.
                        if (allOnMeasured)
                            observed = SpreadMeasured(observed, w);
                    }
                    _smoothingApplied = k;
                }

                // Z-score scaling per protein column (if enabled)
                if (settings != null && settings.ZScoreScale)
                    ZScoreColumns(matrix, observed, settings.ClipMaxValue, settings.ScaleOnObservedValues);

                return matrix;
            }

            /// <summary>
            /// Batch correction on the measured values (<see cref="ComBatService.ApplyOnObserved"/>), with the biological
            /// condition protected when it can be, then the missing values filled from the corrected ones: each protein's
            /// mean over the cells where it was measured, or 0 with <see cref="Models.MissingValueMode.Zero"/>. Corrects
            /// <paramref name="matrix"/> in place (a failed attempt writes nothing, so the fallback starts from the same
            /// values) and writes any fallback or skipped protein into the warning, and <paramref name="notProtected"/> when there
            /// is no condition to protect.
            /// </summary>
            private void CorrectMeasuredBatches(double[,] matrix, bool[,] observed, List<int> batchLabels, List<int> covariate,
                string notProtected, Models.MissingValueMode missingValues, bool referencePerProtein)
            {
                var combat = new ComBatService();
                var result = covariate != null
                    ? combat.CorrectObservedInPlace(matrix, observed, batchLabels, covariate, referencePerProtein)
                    : combat.CorrectObservedInPlace(matrix, observed, batchLabels);
                if (result.Success)
                {
                    if (covariate == null)
                        _batchCorrectionWarning = notProtected;
                }
                else if (covariate != null)
                {
                    var refused = result;
                    result = combat.CorrectObservedInPlace(matrix, observed, batchLabels);
                    _batchCorrectionWarning = result.Success
                        ? $"Batch correction: {WhyPlateOnly(refused)}, corrected for plate only; condition differences that align with plates may be removed."
                        : "Batch correction failed (" + result.ErrorMessage + "), showing uncorrected data.";
                }
                else
                {
                    _batchCorrectionWarning = "Batch correction failed (" + result.ErrorMessage + "), showing uncorrected data.";
                }
                if (!result.Success)
                    return;
                _batchesCorrected = batchLabels.Distinct().Count();
                if (result.FeaturesNotCorrected > 0)
                    _batchCorrectionWarning = (_batchCorrectionWarning == null ? "" : _batchCorrectionWarning + " ") +
                        $"Batch correction: {result.FeaturesNotCorrected} protein(s) measured in only one plate, {(covariate == null || referencePerProtein ? "" : "absent from the first cell's condition, ")}or whose cells cannot separate condition from plate, were left uncorrected.";

                int nSamples = matrix.GetLength(0), nProteins = matrix.GetLength(1);
                for (int j = 0; j < nProteins; j++)
                {
                    double sum = 0;
                    int n = 0;
                    for (int i = 0; i < nSamples; i++)
                        if (observed[i, j]) { sum += matrix[i, j]; n++; }
                    double fill = missingValues == Models.MissingValueMode.ProteinMean && n > 0 ? sum / n : 0;
                    for (int i = 0; i < nSamples; i++)
                        if (!observed[i, j]) matrix[i, j] = fill;
                }
            }

            private static string WhyPlateOnly(ComBatService.ComBatResult refused) => refused.ErrorMessage == ComBatService.TooFewCells
                ? "too few cells to protect the biological condition" : "biological condition is confounded with plate";

            // The log2 quantities of every run of the cohort over the rows given, a run listed twice in both of its places.
            private static List<double>[] MeasuredLog2(IEnumerable<Dictionary<string, double>> rows, Dictionary<string, int> rowOfRun, int[] nextRowOfRun)
            {
                var values = new List<double>[nextRowOfRun.Length];
                for (int i = 0; i < values.Length; i++) values[i] = new List<double>();
                foreach (var row in rows)
                    foreach (var (run, v) in row)
                        if (v > 0 && rowOfRun.TryGetValue(run, out int first))
                        {
                            double log2 = Math.Log2(v + 1);
                            for (int i = first; i >= 0; i = nextRowOfRun[i]) values[i].Add(log2);
                        }
                return values;
            }

            // Every missing entry becomes the mean of the protein's measured ones; a protein never measured stays at 0.
            private static void FillWithProteinMeans(double[,] matrix, bool[,] observed)
            {
                int nSamples = matrix.GetLength(0), nProteins = matrix.GetLength(1);
                for (int j = 0; j < nProteins; j++)
                {
                    double sum = 0; int n = 0;
                    for (int i = 0; i < nSamples; i++) if (observed[i, j]) { sum += matrix[i, j]; n++; }
                    if (n == 0) continue;
                    double mean = sum / n;
                    for (int i = 0; i < nSamples; i++) if (!observed[i, j]) matrix[i, j] = mean;
                }
            }

            /// <summary>
            /// Removes from each protein its own linear trend with <paramref name="x"/> (depth, centred), fitted on the cells
            /// where the protein was measured and taken out of those alone, so the fit is not flattened by filled values.
            /// With <paramref name="groups"/> (the plate of each cell, when batch correction follows) the slope is the one
            /// within the plates, and the offsets between plates stay for the batch correction. A protein measured at one
            /// depth only has no trend to remove.
            /// </summary>
            private static void RegressMeasured(double[,] matrix, bool[,] observed, double[] x, int[] groups)
            {
                int nSamples = matrix.GetLength(0), nProteins = matrix.GetLength(1);
                var group = new int[nSamples];
                int nGroups = 1;
                if (groups != null)
                {
                    var distinct = groups.Distinct().ToList();
                    nGroups = distinct.Count;
                    for (int i = 0; i < nSamples; i++) group[i] = distinct.IndexOf(groups[i]);
                }
                var n = new int[nGroups];
                var sumX = new double[nGroups];
                var sumY = new double[nGroups];
                for (int j = 0; j < nProteins; j++)
                {
                    Array.Clear(n); Array.Clear(sumX); Array.Clear(sumY);
                    for (int i = 0; i < nSamples; i++)
                        if (observed[i, j]) { n[group[i]]++; sumX[group[i]] += x[i]; sumY[group[i]] += matrix[i, j]; }
                    double sxx = 0, sxy = 0;
                    for (int i = 0; i < nSamples; i++)
                        if (observed[i, j])
                        {
                            int g = group[i];
                            double dx = x[i] - sumX[g] / n[g];
                            sxx += dx * dx;
                            sxy += dx * (matrix[i, j] - sumY[g] / n[g]);
                        }
                    if (sxx <= 1e-12) continue;
                    double slope = sxy / sxx;
                    for (int i = 0; i < nSamples; i++)
                        if (observed[i, j]) matrix[i, j] -= slope * x[i];
                }
            }

            // True where a cell or one of the cells it was averaged with (a weight above 0) measured the protein.
            private static bool[,] SpreadMeasured(bool[,] observed, double[,] weights)
            {
                int nSamples = observed.GetLength(0), nProteins = observed.GetLength(1);
                var spread = new bool[nSamples, nProteins];
                for (int i = 0; i < nSamples; i++)
                    for (int s = 0; s < nSamples; s++)
                        if (weights[i, s] != 0)
                            for (int j = 0; j < nProteins; j++) spread[i, j] |= observed[s, j];
                return spread;
            }

            /// <summary>
            /// Z-scores every protein column of <paramref name="matrix"/> (rows are cells) in place and clips the result
            /// to plus or minus <paramref name="clipMax"/>; a column with no spread becomes 0.
            /// <para>
            /// With <paramref name="observedOnly"/> the mean and standard deviation come from the cells where the protein
            /// was measured (<paramref name="observed"/>), and the other cells are set to 0, the protein's centre. Without
            /// it (the rule of projects made before this option) both come from every cell after missing values were
            /// filled: a protein measured in a fraction f of the cells and filled with its mean then has a standard
            /// deviation about sqrt(f) times its real one, so at 5% its measured cells get z-scores about 4.5 times too
            /// large and the sparsest proteins dominate the embedding.
            /// </para>
            /// </summary>
            public static void ZScoreColumns(double[,] matrix, bool[,] observed, double clipMax, bool observedOnly)
            {
                int nSamples = matrix.GetLength(0);
                int nProteins = matrix.GetLength(1);
                for (int j = 0; j < nProteins; j++)
                {
                    double sum = 0;
                    int n = 0;
                    for (int i = 0; i < nSamples; i++)
                    {
                        if (observedOnly && !observed[i, j])
                            continue;
                        sum += matrix[i, j];
                        n++;
                    }
                    if (n == 0)
                    {
                        for (int i = 0; i < nSamples; i++)
                            matrix[i, j] = 0;
                        continue;
                    }
                    double mean = sum / n;

                    double sumSq = 0;
                    for (int i = 0; i < nSamples; i++)
                    {
                        if (observedOnly && !observed[i, j])
                            continue;
                        double diff = matrix[i, j] - mean;
                        sumSq += diff * diff;
                    }
                    double std = Math.Sqrt(sumSq / n);

                    if (std > 1e-12)
                    {
                        for (int i = 0; i < nSamples; i++)
                        {
                            if (observedOnly && !observed[i, j])
                            {
                                matrix[i, j] = 0;
                                continue;
                            }
                            double scaled = (matrix[i, j] - mean) / std;
                            matrix[i, j] = Math.Clamp(scaled, -clipMax, clipMax);
                        }
                    }
                    else
                    {
                        // Zero variance: set to 0
                        for (int i = 0; i < nSamples; i++)
                            matrix[i, j] = 0;
                    }
                }
            }

            /// <summary>
            /// The neighbour count a layout used and its seed, for the name of the engine: with seed 0 every run draws
            /// another layout, and the plot has to say so.
            /// </summary>
            private static string NeighborsAndSeed(int neighbors, int seed) =>
                string.Format(System.Globalization.CultureInfo.InvariantCulture, "k {0}, ", neighbors)
                + (seed > 0 ? "seed " + seed.ToString(System.Globalization.CultureInfo.InvariantCulture) : "random seed");

            /// <summary>
            /// Lays out the UMAP input with uwot, using its default (HNSW) neighbour search, which is deterministic for
            /// a fixed seed. Do NOT set forceExactKnn: in UMAPuwotSharp 3.42.3 the exact path collapses the layout (220
            /// cells landed on 15 distinct points), and it bought no reproducibility the default path lacks.
            /// </summary>
            private static float[][] RunUwot(float[][] x, int nNeighbors, DimensionReductionSettings s, out string label)
            {
                int n = x.Length, d = x[0].Length;
                var input = new float[n, d];
                for (int i = 0; i < n; i++)
                    for (int j = 0; j < d; j++) input[i, j] = x[i][j];

                float spread = (float)Math.Clamp(s.UmapSpread, 0.1, 10.0);
                // min_dist above spread leaves the layout curve undefined; keep it just below.
                float minDist = (float)Math.Clamp(s.UmapMinDist, 0.0, spread * 0.99);

                using var model = new UMAPuwotSharp.UMapModel();
                var e = model.Fit(input, embeddingDimension: 2, nNeighbors: nNeighbors,
                                  minDist: minDist, spread: spread, nEpochs: 500,
                                  metric: UMAPuwotSharp.DistanceMetric.Euclidean,
                                  randomSeed: s.UmapSeed > 0 ? s.UmapSeed : -1);

                var outp = new float[n][];
                for (int i = 0; i < n; i++) outp[i] = new[] { e[i, 0], e[i, 1] };
                label = string.Format(System.Globalization.CultureInfo.InvariantCulture,
                    "uwot, min_dist {0:0.###}, spread {1:0.###}, ", minDist, spread) + NeighborsAndSeed(nNeighbors, s.UmapSeed);
                return outp;
            }

            public void ComputeUmap(ProteomicsData data)
            {
                _onUmapStarted?.Invoke();
                _umapFailure = null;
                if (data == null || data.ProteinQuantMatrix.Count == 0)
                {
                    _umapFailure = "UMAP has no protein quantities to work on";
                    _umapResult = null;
                    return;
                }

                try
                {
                    var settings = _currentOptions?.DimRedSettings ?? DimensionReductionSettings.CreateDefaults();

                    // Ensure PCA is computed first: UMAP runs on PCA coordinates
                    if (_pcaResult == null)
                    {

                        ComputePca(data);
                    }

                    if (_pcaResult == null)
                    {

                        _umapResult = null;
                        return;
                    }

                    using var perf = PerfLog.Stage("umap", $"runs={_pcaResult.Scores.GetLength(0)}");
                    _umapEngineUsed = null;
                    _umapEngineWarning = null;

                    int nSamples = _pcaResult.Scores.GetLength(0);
                    int availablePCs = _pcaResult.Scores.GetLength(1);
                    int nPcsToUse = Math.Min(settings.NumPcsForUmap, availablePCs);

                    if (nSamples < 15)
                    {
                        _umapFailure = $"UMAP needs 15 cells ({nSamples} in the embedding)";
                        _umapResult = null;
                        return;
                    }



                    // Build UMAP input from PCA scores
                    int nDimensions = nPcsToUse;

                    // Guided embedding: append weighted one-hot cell type columns
                    List<string> cellTypeLabels = null;
                    string[] uniqueTypes = null;
                    _guidedClasses = null;
                    _guidanceWarning = settings.UseGuidedEmbedding
                        ? "Guided layout: the cells carry fewer than two cell types, so the layout was not guided." : null;
                    if (settings.UseGuidedEmbedding &&
                        _currentOptions?.CellTypePredictions != null &&
                        _currentOptions.CellTypePredictions.Count > 0)
                    {
                        var rawFiles = _dimRedRawFiles ?? data.RawFileNames.ToList();
                        cellTypeLabels = new List<string>(nSamples);
                        for (int i = 0; i < nSamples; i++)
                        {
                            string label = null;
                            if (_currentOptions.CellTypePredictions.TryGetValue(rawFiles[i], out var pred))
                                label = LabelForEmbedding(pred, settings);
                            cellTypeLabels.Add(label);
                        }

                        uniqueTypes = cellTypeLabels
                            .Where(l => !string.IsNullOrEmpty(l))
                            .Distinct()
                            .OrderBy(t => t)
                            .ToArray();

                        if (uniqueTypes.Length >= 2)
                        {
                            nDimensions += uniqueTypes.Length;
                            _guidedClasses = uniqueTypes;
                            _guidanceWarning = null;

                        }
                        else
                        {
                            cellTypeLabels = null;

                        }
                    }

                    // Build float[][] matrix: PCA scores + optional one-hot
                    float[][] umapMatrix = new float[nSamples][];
                    for (int i = 0; i < nSamples; i++)
                    {
                        umapMatrix[i] = new float[nDimensions];

                        // PCA scores
                        for (int j = 0; j < nPcsToUse; j++)
                            umapMatrix[i][j] = (float)_pcaResult.Scores[i, j];

                        // Weighted one-hot cell type columns
                        if (cellTypeLabels != null && uniqueTypes != null)
                        {
                            string label = cellTypeLabels[i];
                            if (!string.IsNullOrEmpty(label))
                            {
                                int typeIdx = Array.IndexOf(uniqueTypes, label);
                                if (typeIdx >= 0)
                                    umapMatrix[i][nPcsToUse + typeIdx] = (float)settings.GuidedWeight;
                            }
                            // Unlabeled samples get zeros (neutral)
                        }
                    }

                    // Run UMAP
                    int neighbors = Math.Min(settings.UmapNeighbors, nSamples - 1);
                    float[][] layout = null;

                    if (settings.UmapEngine == UmapEngineKind.Uwot)
                    {
                        try
                        {
                            layout = RunUwot(umapMatrix, neighbors, settings, out string usedLabel);
                            _umapEngineUsed = usedLabel;
                        }
                        catch (Exception ex)
                        {
                            // uwot is a native library. On a machine where it cannot load (a non-x64 runtime, a
                            // missing C++ runtime) fall back rather than leave the user with no plot - and say so,
                            // because the two engines do not produce the same picture.
                            _umapEngineWarning = "uwot UMAP could not run here (" + ex.GetBaseException().Message +
                                                 "); the legacy UMAP engine was used instead.";
                            layout = null;
                        }
                    }

                    if (layout == null)
                    {
                        var umap = new Umap(
                            distance: Umap.DistanceFunctions.Euclidean,
                            dimensions: 2,
                            numberOfNeighbors: neighbors,
                            random: settings.UmapSeed > 0 ? new SeededRandom(settings.UmapSeed) : new SeededRandom()
                        );

                        int epochs = umap.InitializeFit(umapMatrix);
                        for (int i = 0; i < epochs; i++)
                            umap.Step();

                        layout = umap.GetEmbedding();
                        _umapEngineUsed = "legacy engine, " + NeighborsAndSeed(neighbors, settings.UmapSeed);
                    }

                        _umapResult = layout;

                            // Compute label purity in unsupervised PCA space
                            _labelPurity = null;
                            if (_currentOptions?.CellTypePredictions != null && _currentOptions.CellTypePredictions.Count > 0)
                            {
                                var rawFiles = _dimRedRawFiles ?? data.RawFileNames.ToList();
                                _labelPurity = ComputeLabelPurity(rawFiles, nPcsToUse, neighbors, _currentOptions.CellTypePredictions);
                            }
                        }
                        catch (Exception ex)
                        {
                            _umapFailure = "UMAP failed: " + ex.GetBaseException().Message;
                            _umapResult = null;
                            _labelPurity = null;
                        }
                        }

                    /// <summary>
                    /// Computes kNN label purity in unsupervised PCA space.
                    /// For each labeled sample, checks how many of its k nearest neighbors (in PCA space)
                    /// share the same cell type label. Returns average purity [0..1].
                    /// This measures whether labels are consistent with data structure, independent of UMAP.
                    /// </summary>
                    private double? ComputeLabelPurity(List<string> rawFiles, int nPcs, int k,
                        Dictionary<string, CellTypePredictionResult> predictions)
                    {
                        try
                        {
                            if (_pcaResult == null || predictions == null)
                                return null;

                            int nSamples = _pcaResult.Scores.GetLength(0);
                            int availablePCs = _pcaResult.Scores.GetLength(1);
                            int nPcsToUse = Math.Min(nPcs, availablePCs);

                            // Build label array (the same reading of a label as the guided columns)
                            var settings = _currentOptions?.DimRedSettings;
                            string[] labels = new string[nSamples];
                            int labeledCount = 0;
                            for (int i = 0; i < nSamples; i++)
                            {
                                if (predictions.TryGetValue(rawFiles[i], out var pred)
                                    && LabelForEmbedding(pred, settings) is { } label)
                                {
                                    labels[i] = label;
                                    labeledCount++;
                                }
                            }

                            if (labeledCount < k + 1)
                            {

                                return null;
                            }

                            // Compute pairwise squared Euclidean distances in PCA space
                            int kActual = Math.Min(k, labeledCount - 1);
                            var nearest = new (int idx, double dist)[kActual];
                            double totalPurity = 0;
                            int evaluated = 0;

                            for (int i = 0; i < nSamples; i++)
                            {
                                if (labels[i] == null) continue;

                                // The k nearest labeled samples, nearest first; of two at the same distance the first stays.
                                int held = 0;
                                for (int j = 0; j < nSamples; j++)
                                {
                                    if (i == j || labels[j] == null) continue;
                                    double dist = 0;
                                    for (int p = 0; p < nPcsToUse; p++)
                                    {
                                        double d = _pcaResult.Scores[i, p] - _pcaResult.Scores[j, p];
                                        dist += d * d;
                                    }
                                    if (held == kActual && !(dist < nearest[held - 1].dist)) continue;
                                    int at = held < kActual ? held++ : held - 1;
                                    for (; at > 0 && dist < nearest[at - 1].dist; at--) nearest[at] = nearest[at - 1];
                                    nearest[at] = (j, dist);
                                }

                                int sameLabel = nearest.Count(n => labels[n.idx] == labels[i]);
                                totalPurity += (double)sameLabel / kActual;
                                evaluated++;
                            }

                            double purity = evaluated > 0 ? totalPurity / evaluated : 0;

                            return purity;
                        }
                        catch (Exception)
                        {

                            return null;
                        }
                    }

        /// <summary>
        /// A cell's sequencing depth: the number of proteins quantified in it across the whole dataset. Uses the
        /// count the Explorer filters and displays when available, so the header and the protein-count cutoff agree.
        /// </summary>
        private static double CellDepth(ProteomicsData data, string rawFile)
        {
            if (data?.ProteinCountPerFile != null && data.ProteinCountPerFile.TryGetValue(rawFile, out int c) && c > 0)
                return c;
            int seen = 0;
            if (data?.ProteinQuantMatrix != null)
                foreach (var kv in data.ProteinQuantMatrix)
                    if (kv.Value.TryGetValue(rawFile, out double v) && v > 0) seen++;
            return seen;
        }

        /// <summary>
        /// Spearman rank correlation. Rank-based rather than Pearson because the relationship between a
        /// principal component and sequencing depth is reliably monotonic but rarely linear.
        /// </summary>
        private static double SpearmanAbs(double[] a, double[] b)
        {
            int n = a.Length;
            if (n < 3 || b.Length != n) return 0;
            double[] ra = RankOf(a), rb = RankOf(b);
            double ma = ra.Average(), mb = rb.Average();
            double num = 0, da = 0, db = 0;
            for (int i = 0; i < n; i++)
            {
                double x = ra[i] - ma, y = rb[i] - mb;
                num += x * y; da += x * x; db += y * y;
            }
            return (da <= 1e-12 || db <= 1e-12) ? 0 : num / Math.Sqrt(da * db);
        }

        /// <summary>Fractional ranks with ties averaged, as Spearman requires.</summary>
        private static double[] RankOf(double[] v)
        {
            int n = v.Length;
            var idx = Enumerable.Range(0, n).OrderBy(i => v[i]).ToArray();
            var r = new double[n];
            int i0 = 0;
            while (i0 < n)
            {
                int i1 = i0;
                while (i1 + 1 < n && v[idx[i1 + 1]] == v[idx[i0]]) i1++;
                double avg = (i0 + i1) / 2.0 + 1;
                for (int k = i0; k <= i1; k++) r[idx[k]] = avg;
                i0 = i1 + 1;
            }
            return r;
        }

        /// <summary>
        /// The matrix PCA is computed on (cells by proteins, after selection, log transform, normalisation, filling,
        /// depth regression, batch correction, smoothing and scaling), with the proteins and cells of its columns and
        /// rows, exactly as <see cref="ComputePca"/> builds it from these options. For checks and comparisons.
        /// </summary>
        public double[,] PreparePcaInput(ProteomicsData data, out List<string> proteins, out List<string> rawFiles)
        {
            var settings = _currentOptions?.DimRedSettings ?? DimensionReductionSettings.CreateDefaults();
            return BuildPreprocessedMatrix(data, settings, out proteins, out rawFiles);
        }

        public void ComputePca(ProteomicsData data)
        {
            _onPcaStarted?.Invoke();
            _pcaFailure = null;
            _pcaConvergenceWarning = null;
            if (data == null || data.ProteinQuantMatrix.Count == 0)
            {
                _pcaFailure = "PCA has no protein quantities to work on";
                _pcaResult = null;
                _pcaProteinNames = null;
                return;
            }
            using var perf = PerfLog.Stage("pca", $"runs={data.RawFileNames.Count} proteins={data.ProteinQuantMatrix.Count}");

            try
            {
                var settings = _currentOptions?.DimRedSettings ?? DimensionReductionSettings.CreateDefaults();
                var matrix = BuildPreprocessedMatrix(data, settings, out var proteins, out var rawFiles);

                _dimRedRawFiles = rawFiles;
                int nSamples = rawFiles.Count;
                int nProteins = proteins.Count;

                if (nSamples < 3 || nProteins < 2)
                {
                    // Too little left to embed. Record why so the header can say so - returning silently here
                    // leaves the previous picture on screen and the user cannot tell the difference between
                    // "nothing changed" and "this could not be computed".
                    _cohortTooSmall = nSamples < 3;
                    _pcaFailure = nSamples < 3
                        ? $"PCA needs at least 3 cells ({nSamples} in the embedding)"
                        : $"PCA needs at least 2 proteins ({nProteins} left after filtering)";
                    _pcaResult = null;
                    _pcaProteinNames = null;
                    return;
                }
                _cohortTooSmall = false;

                // Run NIPALS PCA - compute N components (capped by matrix dimensions)
                int maxComponents = Math.Min(settings.NumPcaComponents, Math.Min(nSamples - 1, nProteins - 1));


                // The matrix is complete here (missing values were filled), so one eigen-decomposition of its Gram matrix
                // gives the components NIPALS iterates towards. Only with FastPca (new projects): a stored project keeps
                // NIPALS, so its UMAP, which starts from these scores, stays exactly as it was. NIPALS also for a matrix
                // with gaps.
                _pcaResult = settings.FastPca && GramPca.IsComplete(matrix)
                    ? GramPca.Compute(matrix, maxComponents)
                    : NipalsAlgorithm.Compute(
                        matrix,
                        nComponents: maxComponents,
                        maxIterations: PcaMaxIterations,
                        tolerance: 1e-9,
                        center: true,
                        scale: false);

                _pcaProteinNames = proteins;
                _pcaConvergenceWarning = PcaConvergenceNote(_pcaResult?.ComponentConverged, PcaMaxIterations);

                // Depth diagnostic. The single most useful check on a single-cell embedding is whether its
                // leading axes track how many proteins each cell yielded. When they do, the picture is a map of
                // measurement depth wearing the clothes of biology, and no amount of colouring will fix it.
                // Computed here because the scores are already in hand; surfaced in the plot header.
                _depthPcCorrelation = double.NaN;
                if (_pcaResult?.Scores != null)
                {
                    // Same definition of depth as the regression: the whole-proteome count, so the number in the
                    // header measures what a reader means by sequencing depth even when a detection floor is on.
                    var depth = new double[nSamples];
                    for (int i = 0; i < nSamples; i++)
                        depth[i] = CellDepth(data, rawFiles[i]);
                    int pcs = Math.Min(5, _pcaResult.Scores.GetLength(1));
                    double worst = 0;
                    for (int c = 0; c < pcs; c++)
                    {
                        var score = new double[nSamples];
                        for (int i = 0; i < nSamples; i++) score[i] = _pcaResult.Scores[i, c];
                        double rho = Math.Abs(SpearmanAbs(depth, score));
                        if (rho > worst) worst = rho;
                    }
                    _depthPcCorrelation = worst;
                }
            }
            catch (Exception ex)
            {
                _pcaFailure = "PCA failed: " + ex.GetBaseException().Message;
                _pcaResult = null;
                _pcaProteinNames = null;
            }
        }

    }
}
