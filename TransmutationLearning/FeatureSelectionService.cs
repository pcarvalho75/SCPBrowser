using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace TransmutationLearning
{
    /// <summary>
    /// Service for computing protein statistics and selecting marker proteins
    /// </summary>
    public class FeatureSelectionService
    {
        /// <summary>Values to compare (markers times cells) below which one thread is quicker than several.</summary>
        private const int WorthSharing = 50_000;

        /// <summary>
        /// Compute statistics for all proteins based on retained cells
        /// </summary>
        /// <param name="filteredData">Filtered dataset from confidence filtering</param>
        /// <param name="dataset">Full transmutation dataset</param>
        /// <param name="criteria">Selection criteria</param>
        /// <param name="distilledData">Optional distilled dataset - if provided and applied, uses distilled labels</param>
        /// <param name="onlyDistillationMarkers">True to analyse only the markers Smart Distillation chose with the labels</param>
        public FeatureSelectionResult ComputeProteinStatistics(
            FilteredDataset filteredData,
            TransmutationDataset dataset,
            FeatureSelectionCriteria criteria,
            DistilledDataset distilledData = null,
            bool onlyDistillationMarkers = false)
        {
            // Get retained runs for lookup
            var retainedRuns = new HashSet<string>(filteredData.RetainedCells.Select(c => c.Run));

            // Build run -> cell type mapping
            // Use distilled labels if distillation was applied, otherwise use original labels
            Dictionary<string, string> runToCellType;
            if (distilledData != null && distilledData.DistillationApplied)
            {
                runToCellType = new Dictionary<string, string>();
                foreach (var cell in filteredData.RetainedCells)
                {
                    // Use distilled label if available, fall back to original
                    if (distilledData.DistilledLabels.TryGetValue(cell.Run, out var distilledLabel))
                        runToCellType[cell.Run] = distilledLabel;
                    else
                        runToCellType[cell.Run] = cell.Labels;
                }
            }
            else
            {
                runToCellType = filteredData.RetainedCells.ToDictionary(c => c.Run, c => c.Labels);
            }

            // Get cell types present in data (using the effective labels)
            var cellTypes = runToCellType.Values
                .Distinct()
                .OrderBy(c => c)
                .ToList();

            bool distilled = distilledData?.DistillationApplied == true;
            var result = new FeatureSelectionResult
            {
                Criteria = criteria,
                Source = new FeatureSource
                {
                    DataFile = dataset.DataFile,
                    ClassificationFile = dataset.ClassificationFile,
                    DeltaThreshold = filteredData.DeltaThreshold,
                    CellCount = filteredData.TotalRetained,
                    CellTypes = cellTypes,
                    DistillationApplied = distilled,
                    DistillationSensitivity = distilled ? distilledData.Sensitivity : 0,
                    CellsReclassified = distilled ? distilledData.ReclassifiedCount : 0
                }
            };

            result.Retrain = training => TrainOn(training, filteredData, dataset, criteria, distilled ? distilledData : null,
                onlyDistillationMarkers, result.SelectionFromDistillation);

            // Determine which proteins to process
            var chosen = onlyDistillationMarkers && distilled
                ? distilledData.AutoSelectedMarkers.Select(m => m.ProteinName).ToHashSet()
                : null;
            var proteinsToProcess = chosen != null
                ? dataset.AllProteins.Where(chosen.Contains).ToList()
                : dataset.AllProteins;

            // Process each protein (compute stats only, no filtering yet)
            var computed = new ProteinStatistics[proteinsToProcess.Count];
            Parallel.For(0, computed.Length, i =>
                computed[i] = ComputeSingleProteinStats(proteinsToProcess[i], dataset, retainedRuns, runToCellType, cellTypes));
            result.AllProteinStats.AddRange(computed);

            // Compute FDR-corrected q-values using Benjamini-Hochberg
            var pValues = result.AllProteinStats.Select(p => p.KruskalWallisPValue).ToList();
            var qValues = StatisticsHelper.BenjaminiHochberg(pValues);
            for (int i = 0; i < result.AllProteinStats.Count; i++)
            {
                result.AllProteinStats[i].QValue = qValues[i];
            }

            // Now evaluate criteria (using q-values if UseFDR is enabled)
            ApplyCriteria(result.AllProteinStats, criteria);

            // Sort by weighted specificity score descending (detection-weighted)
            result.AllProteinStats = result.AllProteinStats
                .OrderByDescending(p => p.WeightedSpecificityScore)
                .ToList();

            return result;
        }

        /// <summary>Marks the proteins that pass <paramref name="criteria"/>. The statistics themselves do not depend on them.</summary>
        public void ApplyCriteria(IEnumerable<ProteinStatistics> proteins, FeatureSelectionCriteria criteria)
        {
            foreach (var stats in proteins)
                stats.PassesFilter = EvaluateCriteria(stats, criteria);
        }

        /// <summary>The labels and markers that <paramref name="training"/> alone gives, by the steps that gave a result.</summary>
        private TrainedPanel TrainOn(List<CellClassification> training, FilteredDataset filteredData, TransmutationDataset dataset,
            FeatureSelectionCriteria criteria, DistilledDataset distilledData, bool onlyDistillationMarkers, bool selectionFromDistillation)
        {
            var labels = distilledData == null ? null
                : distilledData.Retrain?.Invoke(training)
                    ?? throw new InvalidOperationException("This distillation cannot be repeated on other cells.");
            if (labels != null && selectionFromDistillation)
                return new TrainedPanel(labels.DistilledLabels, labels.AutoSelectedMarkers.Select(m => m.ProteinName).ToList());

            var cells = new FilteredDataset
            {
                DeltaThreshold = filteredData.DeltaThreshold,
                ValidLabelSet = filteredData.ValidLabelSet,
                RetainedCells = training
            };
            var trained = ComputeProteinStatistics(cells, dataset, criteria, labels, onlyDistillationMarkers);
            SelectAllPassing(trained);
            return new TrainedPanel(labels?.DistilledLabels ?? training.ToDictionary(c => c.Run, c => c.Labels),
                trained.SelectedMarkers.Select(m => m.ProteinName).ToList());
        }

        /// <summary>
        /// Compute statistics for a single protein
        /// </summary>
        private ProteinStatistics ComputeSingleProteinStats(
            string protein,
            TransmutationDataset dataset,
            HashSet<string> retainedRuns,
            Dictionary<string, string> runToCellType,
            List<string> cellTypes)
        {
            var stats = new ProteinStatistics { ProteinName = protein };

            // Get expression values for this protein across retained runs
            if (!dataset.ProteinMatrix.TryGetValue(protein, out var proteinData))
            {
                // Protein not in matrix: force non-significant and non-selectable defaults
                // Without this, KruskalWallisPValue defaults to 0 = maximally significant (BUG)
                stats.KruskalWallisH = 0;
                stats.KruskalWallisPValue = 1;
                stats.QValue = 1;
                stats.SpecificityDelta = 0;
                stats.WeightedSpecificityScore = 0;
                stats.OverallDetectionRate = 0;
                stats.BestCellType = "-";
                stats.SecondBestCellType = "-";
                return stats;
            }

            // Group expression values by cell type
            var expressionByType = new Dictionary<string, List<double>>();
            foreach (var cellType in cellTypes)
            {
                expressionByType[cellType] = new List<double>();
            }

            int totalCells = 0;
            int detectedCells = 0;

            foreach (var run in retainedRuns)
            {
                if (!runToCellType.TryGetValue(run, out var cellType))
                    continue;

                if (!expressionByType.ContainsKey(cellType))
                    continue;

                totalCells++;

                // Check if protein was detected in this run
                if (proteinData.TryGetValue(run, out var intensity) && intensity > 0)
                {
                    expressionByType[cellType].Add(Math.Log2(intensity));
                    detectedCells++;
                }
            }

            // Compute per-cell-type metrics
            foreach (var cellType in cellTypes)
            {
                var values = expressionByType[cellType];
                var cellCount = retainedRuns.Count(r => runToCellType.TryGetValue(r, out var ct) && ct == cellType);

                var metrics = new ProteinCellTypeMetrics
                {
                    CellType = cellType,
                    CellCount = cellCount,
                    DetectedCount = values.Count,
                    DetectionRate = cellCount > 0 ? (double)values.Count / cellCount : 0,
                    MedianExpression = values.Count > 0 ? StatisticsHelper.Median(values) : 0
                };

                stats.CellTypeMetrics[cellType] = metrics;
            }

            // Overall detection rate
            stats.OverallDetectionRate = totalCells > 0 ? (double)detectedCells / totalCells : 0;

            // Find best and second-best cell types by median expression
            var rankedTypes = stats.CellTypeMetrics.Values
                .Where(m => m.DetectionRate > 0)
                .OrderByDescending(m => m.MedianExpression)
                .ToList();

            if (rankedTypes.Count >= 1)
            {
                var best = rankedTypes[0];
                stats.BestCellType = best.CellType;
                stats.BestCellTypeExpression = best.MedianExpression;
                stats.BestCellTypeDetection = best.DetectionRate;

                if (rankedTypes.Count >= 2)
                {
                    var second = rankedTypes[1];
                    stats.SecondBestCellType = second.CellType;
                    stats.SecondBestCellTypeExpression = second.MedianExpression;
                    stats.SecondBestCellTypeDetection = second.DetectionRate;
                    stats.SpecificityDelta = best.MedianExpression - second.MedianExpression;
                    stats.DetectionDelta = best.DetectionRate - second.DetectionRate;
                }
                else
                {
                    stats.SecondBestCellType = "-";
                    stats.SecondBestCellTypeDetection = 0;
                    stats.SpecificityDelta = best.MedianExpression; // No second type means very specific
                    stats.DetectionDelta = best.DetectionRate;      // Full detection difference
                }

                // Composite score combining intensity separation and detection separation
                // 
                // Old formula: SpecificityDelta × BestCellTypeDetection
                //   - Only rewards intensity difference, weighted by how often detected
                //   - Problem: Proteins detected in few cells can have inflated delta
                //
                // New formula: (SpecificityDelta × BestCellTypeDetection) + w × DetectionDelta
                //   - First term: intensity separation weighted by detection (as before)
                //   - Second term: bonus for proteins detected MORE in target vs others
                //   - This deprioritizes "specific only because rarely detected" proteins
                //   - Helps filter out dropout-driven cytoskeletal markers
                //
                // w = 0.5 is a moderate weight; increase to favor detection-specific markers
                const double detectionWeight = 0.5;
                stats.WeightedSpecificityScore = 
                    (stats.SpecificityDelta * stats.BestCellTypeDetection) + 
                    (detectionWeight * stats.DetectionDelta);
            }

            // Kruskal-Wallis test for differential expression across cell types
            var groups = expressionByType.Values
                .Where(v => v.Count > 0)
                .ToList();

            if (groups.Count >= 2)
            {
                var (H, pValue) = StatisticsHelper.KruskalWallisTest(groups);
                stats.KruskalWallisH = H;
                stats.KruskalWallisPValue = pValue;
            }
            else
            {
                stats.KruskalWallisH = 0;
                stats.KruskalWallisPValue = 1;
            }

            // Robustness check - minimum cells per type
            stats.MinCellCount = stats.CellTypeMetrics.Values
                .Where(m => m.DetectionRate > 0)
                .Select(m => m.DetectedCount)
                .DefaultIfEmpty(0)
                .Min();
            stats.IsRobust = stats.MinCellCount >= 3; // At least 3 cells in smallest group

            return stats;
        }

        /// <summary>
        /// Check if protein passes selection criteria
        /// </summary>
        private bool EvaluateCriteria(ProteinStatistics stats, FeatureSelectionCriteria criteria)
        {
            // Statistical significance threshold (FDR-corrected or raw p-value)
            if (criteria.UseFDR)
            {
                if (stats.QValue > criteria.MaxQValue)
                    return false;
            }
            else
            {
                if (stats.KruskalWallisPValue > criteria.MaxPValue)
                    return false;
            }

            // Detection rate in best cell type
            if (stats.BestCellTypeDetection < criteria.MinDetectionRate)
                return false;

            // Specificity delta
            if (stats.SpecificityDelta < criteria.MinSpecificityDelta)
                return false;

            // Robustness requirement
            if (criteria.RequireRobustness && !stats.IsRobust)
                return false;

            // Overall detection (not too many missing)
            if (stats.OverallDetectionRate < (1 - criteria.MaxMissingRate))
                return false;

            // Minimum cell fraction - protein must be detected in at least this fraction of all cells
            // (This is similar to MaxMissingRate but more intuitive from UI perspective)
            if (stats.OverallDetectionRate < criteria.MinCellFraction)
                return false;

            return true;
        }

        /// <summary>
        /// Select all proteins that pass the filter, then apply redundancy filtering
        /// </summary>
        public void SelectAllPassing(FeatureSelectionResult result, 
            Dictionary<string, Dictionary<string, double>> proteinMatrix = null,
            HashSet<string> retainedRuns = null)
        {
            // First, mark all passing proteins
            foreach (var protein in result.AllProteinStats)
            {
                protein.IsSelected = protein.PassesFilter;
            }

            // Apply redundancy filtering if we have the data
            if (proteinMatrix != null && retainedRuns != null && result.Criteria != null)
            {
                var passingProteins = result.AllProteinStats
                    .Where(p => p.PassesFilter)
                    .OrderByDescending(p => p.WeightedSpecificityScore)
                    .ToList();

                var nonRedundant = SelectNonRedundantMarkers(
                    passingProteins, 
                    proteinMatrix, 
                    retainedRuns, 
                    result.Criteria.MaxCorrelation);

                // Update selection: only non-redundant proteins stay selected
                var nonRedundantNames = new HashSet<string>(nonRedundant.Select(p => p.ProteinName));
                foreach (var protein in result.AllProteinStats)
                {
                    protein.IsSelected = nonRedundantNames.Contains(protein.ProteinName);
                }
            }

            result.SelectionFromDistillation = false;
            UpdateSelectedMarkers(result);
        }

        /// <summary>
        /// Greedy forward selection to remove redundant markers.
        /// Iterates through ranked proteins, only keeps those with max correlation 
        /// below threshold to already-selected markers.
        /// </summary>
        /// <param name="rankedProteins">Proteins sorted by WeightedSpecificityScore descending</param>
        /// <param name="proteinMatrix">Protein -> Run -> Intensity</param>
        /// <param name="retainedRuns">Set of runs to use for correlation</param>
        /// <param name="maxCorrelation">Maximum allowed Spearman correlation (default 0.7)</param>
        /// <returns>Non-redundant subset of proteins</returns>
        private List<ProteinStatistics> SelectNonRedundantMarkers(
            List<ProteinStatistics> rankedProteins,
            Dictionary<string, Dictionary<string, double>> proteinMatrix,
            HashSet<string> retainedRuns,
            double maxCorrelation = 0.70)
        {
            if (rankedProteins.Count == 0)
                return new List<ProteinStatistics>();

            var runList = retainedRuns.ToList();
            var selected = new List<ProteinStatistics>();
            var selectedVectors = new List<double[]>();

            foreach (var candidate in rankedProteins)
            {
                // Build expression vector for candidate
                var candidateVector = BuildExpressionVector(candidate.ProteinName, proteinMatrix, runList);

                // Check correlation with all already-selected proteins
                bool isRedundant = false;
                foreach (var selectedVector in selectedVectors)
                {
                    double corr = Math.Abs(StatisticsHelper.SpearmanCorrelation(candidateVector, selectedVector));
                    if (corr > maxCorrelation)
                    {
                        isRedundant = true;
                        break;
                    }
                }

                if (!isRedundant)
                {
                    selected.Add(candidate);
                    selectedVectors.Add(candidateVector);
                }
            }

            return selected;
        }

        /// <summary>
        /// Build log2 expression vector for a protein across retained runs.
        /// Missing values are NaN.
        /// </summary>
        private double[] BuildExpressionVector(
            string protein,
            Dictionary<string, Dictionary<string, double>> proteinMatrix,
            List<string> runs)
        {
            var vector = new double[runs.Count];

            if (!proteinMatrix.TryGetValue(protein, out var proteinData))
            {
                // Protein not found - return all NaN
                for (int i = 0; i < runs.Count; i++)
                    vector[i] = double.NaN;
                return vector;
            }

            for (int i = 0; i < runs.Count; i++)
            {
                if (proteinData.TryGetValue(runs[i], out var intensity) && intensity > 0)
                    vector[i] = Math.Log2(intensity);
                else
                    vector[i] = double.NaN;
            }

            return vector;
        }

        /// <summary>
        /// Clear all selections
        /// </summary>
        public void ClearSelection(FeatureSelectionResult result)
        {
            foreach (var protein in result.AllProteinStats)
            {
                protein.IsSelected = false;
            }
            UpdateSelectedMarkers(result);
        }

        /// <summary>
        /// Update the selected markers list and groupings
        /// </summary>
        public void UpdateSelectedMarkers(FeatureSelectionResult result)
        {
            result.SelectedMarkers = result.AllProteinStats
                .Where(p => p.IsSelected)
                .OrderByDescending(p => p.WeightedSpecificityScore)
                .ToList();

            // Group by best cell type
            result.MarkersByCellType = result.SelectedMarkers
                .GroupBy(p => p.BestCellType)
                .ToDictionary(
                    g => g.Key,
                    g => g.OrderByDescending(p => p.WeightedSpecificityScore).ToList());
        }

        /// <summary>
        /// Apply greedy forward selection to remove redundant markers.
        /// Iterates through ranked proteins and only keeps those with correlation below threshold
        /// to all previously selected markers.
        /// 
        /// This achieves ~80% of GSFA's "joint optimization" benefit:
        /// - Sequential Kruskal-Wallis might select CD3E, CD3D, CD3G (all redundant, same signal)
        /// - Greedy forward selection keeps CD3E, skips CD3D/CD3G, adds CD14 (different signal)
        /// </summary>
        /// <param name="rankedProteins">Proteins sorted by WeightedSpecificityScore descending</param>
        /// <param name="proteinMatrix">Expression matrix</param>
        /// <param name="retainedRuns">Cells to use for correlation</param>
        /// <param name="maxCorrelation">Maximum allowed correlation with existing markers (e.g., 0.7)</param>
        /// <param name="maxMarkers">Optional cap on number of markers (0 = no cap)</param>
        /// <returns>Non-redundant marker list preserving rank order</returns>
        public List<ProteinStatistics> ApplyRedundancyFilter(
            List<ProteinStatistics> rankedProteins,
            Dictionary<string, Dictionary<string, double>> proteinMatrix,
            HashSet<string> retainedRuns,
            double maxCorrelation = 0.7,
            int maxMarkers = 0)
        {
            if (rankedProteins == null || rankedProteins.Count == 0)
                return new List<ProteinStatistics>();

            var runs = retainedRuns.ToList();
            var selected = new List<ProteinStatistics>();
            var selectedValues = new List<RankedValues>();

            foreach (var candidate in rankedProteins)
            {
                proteinMatrix.TryGetValue(candidate.ProteinName, out var intensities);
                var values = new RankedValues(runs.Select(run =>
                    intensities != null && intensities.TryGetValue(run, out double intensity) && intensity > 0 ? Math.Log2(intensity) : double.NaN));

                // Use absolute correlation (negative correlation is also redundant), over at least 5 shared cells
                bool Redundant(RankedValues other) => Math.Abs(StatisticsHelper.Spearman(values, other, minShared: 5)) >= maxCorrelation;
                bool anyRedundant = (long)selectedValues.Count * runs.Count < WorthSharing
                    ? selectedValues.Exists(Redundant)
                    : !Parallel.For(0, selectedValues.Count, (i, loop) => { if (Redundant(selectedValues[i])) loop.Stop(); }).IsCompleted;
                if (anyRedundant)
                    continue;

                selected.Add(candidate);
                selectedValues.Add(values);

                // Check cap
                if (maxMarkers > 0 && selected.Count >= maxMarkers)
                    break;
            }

            return selected;
        }

    }
}
