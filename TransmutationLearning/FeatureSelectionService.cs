using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MathNet.Numerics.Statistics;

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
        /// Cells that two proteins must share before their correlation counts. With 10 cells, chance alone gives 0.70 for one
        /// pair in 40, and a marker of a rare type is compared with many others.
        /// </summary>
        private const int SharedCellsToJudge = 20;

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
            // The type of each cell: the distilled one where a distillation was applied. A cell it left unassigned has none.
            var labels = new Dictionary<string, string>();
            foreach (var cell in filteredData.RetainedCells)
            {
                string label = distilledData?.DistillationApplied == true && distilledData.DistilledLabels.TryGetValue(cell.Run, out var distilledLabel)
                    ? distilledLabel
                    : cell.Labels;
                if (label != KnnDistillationService.Unassigned)
                    labels[cell.Run] = label;
            }

            // Get cell types present in data (using the effective labels)
            var cellTypes = labels.Values
                .Distinct()
                .OrderBy(c => c)
                .ToList();

            bool distilled = distilledData?.DistillationApplied == true;
            var result = new FeatureSelectionResult
            {
                Criteria = criteria,
                Labels = labels,
                Source = new FeatureSource
                {
                    DataFile = dataset.DataFile,
                    ClassificationFile = dataset.ClassificationFile,
                    DeltaThreshold = filteredData.DeltaThreshold,
                    CellCount = labels.Count,
                    CellsUnassigned = filteredData.TotalRetained - labels.Count,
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
            var cells = labels.Select(c => (Run: c.Key, Type: cellTypes.IndexOf(c.Value))).ToArray();
            var cellsPerType = cellTypes.Select((_, type) => cells.Count(c => c.Type == type)).ToArray();
            double detectionLimit = DetectionLimit(dataset.ProteinMatrix, labels);
            var computed = new ProteinStatistics[proteinsToProcess.Count];
            Parallel.For(0, computed.Length, i =>
                computed[i] = ComputeSingleProteinStats(proteinsToProcess[i], dataset.ProteinMatrix, cells, cellTypes, cellsPerType, detectionLimit));
            foreach (var stats in computed)
                if (dataset.ProteinGroups.TryGetValue(stats.ProteinName, out var groups))
                    stats.ProteinGroups = string.Join("|", groups);
            result.AllProteinStats.AddRange(computed);

            // Compute FDR-corrected q-values using Benjamini-Hochberg
            var pValues = result.AllProteinStats.Select(p => p.PValue).ToList();
            var qValues = StatisticsHelper.BenjaminiHochberg(pValues);
            for (int i = 0; i < result.AllProteinStats.Count; i++)
            {
                result.AllProteinStats[i].QValue = qValues[i];
            }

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
            SelectPassing(trained, dataset.ProteinMatrix);
            return new TrainedPanel(labels?.DistilledLabels ?? training.ToDictionary(c => c.Run, c => c.Labels),
                trained.SelectedMarkers.Select(m => m.ProteinName).ToList());
        }

        /// <summary>
        /// The log2 intensity below which this data set hardly measures anything: the 5th percentile of all its values.
        /// </summary>
        private static double DetectionLimit(Dictionary<string, Dictionary<string, double>> proteinMatrix, Dictionary<string, string> labels)
        {
            var values = new List<double>();
            foreach (var row in proteinMatrix.Values)
                foreach (var (run, intensity) in row)
                    if (intensity > 0 && labels.ContainsKey(run))
                        values.Add(intensity);
            return values.Count == 0 ? 0 : Math.Log2(ArrayStatistics.QuantileInplace(values.ToArray(), 0.05));
        }

        /// <summary>
        /// Compute statistics for a single protein
        /// </summary>
        private static ProteinStatistics ComputeSingleProteinStats(
            string protein,
            Dictionary<string, Dictionary<string, double>> proteinMatrix,
            (string Run, int Type)[] cells,
            List<string> cellTypes,
            int[] cellsPerType,
            double detectionLimit)
        {
            var stats = new ProteinStatistics { ProteinName = protein, BestCellType = "-", SecondBestCellType = "-" };
            if (!proteinMatrix.TryGetValue(protein, out var intensities))
                return stats;

            // The detected values of each type
            var valuesByType = cellTypes.Select(_ => new List<double>()).ToList();
            foreach (var (run, type) in cells)
                if (intensities.TryGetValue(run, out double intensity) && intensity > 0)
                    valuesByType[type].Add(Math.Log2(intensity));

            for (int type = 0; type < cellTypes.Count; type++)
            {
                var values = valuesByType[type];
                stats.CellTypeMetrics[cellTypes[type]] = new ProteinCellTypeMetrics
                {
                    CellType = cellTypes[type],
                    CellCount = cellsPerType[type],
                    DetectedCount = values.Count,
                    DetectionRate = (double)values.Count / cellsPerType[type],
                    MedianExpression = values.Count > 0 ? StatisticsHelper.Median(values) : 0
                };
            }

            int detected = valuesByType.Sum(v => v.Count);
            if (detected == 0)
                return stats;
            stats.OverallDetectionRate = (double)detected / cells.Length;

            RankTypes(stats, detectionLimit);

            // Is the protein more abundant in one type, where it is detected, or more often detected?
            (stats.KruskalWallisH, stats.KruskalWallisPValue) = StatisticsHelper.KruskalWallisTest(valuesByType);
            if (detected == cells.Length)
            {
                stats.PValue = stats.KruskalWallisPValue;
            }
            else
            {
                double smallest = Enumerable.Range(0, cellTypes.Count)
                    .Min(type => StatisticsHelper.FisherMoreOften(valuesByType[type].Count, cellsPerType[type], detected, cells.Length));
                stats.DetectionPValue = Math.Min(1.0, smallest * cellTypes.Count);
                stats.PValue = Math.Min(1.0, 2 * Math.Min(stats.KruskalWallisPValue, stats.DetectionPValue));
            }
            return stats;
        }

        /// <summary>
        /// Finds the best and the next type by their medians, and how far they are apart. A median says little about a type
        /// that seldom detects the protein, so only the types take part that detect it at least half as often as the type
        /// that detects it most.
        /// </summary>
        private static void RankTypes(ProteinStatistics stats, double detectionLimit)
        {
            double mostOften = stats.CellTypeMetrics.Values.Max(m => m.DetectionRate);
            var ranked = stats.CellTypeMetrics.Values
                .Where(m => m.DetectionRate >= mostOften / 2)
                .OrderByDescending(m => m.MedianExpression)
                .ToList();

            var best = ranked[0];
            stats.BestCellType = best.CellType;
            stats.BestCellTypeExpression = best.MedianExpression;
            stats.BestCellTypeDetection = best.DetectionRate;
            stats.BestTypeCells = best.DetectedCount;

            if (ranked.Count >= 2)
            {
                var second = ranked[1];
                stats.SecondBestCellType = second.CellType;
                stats.SecondBestCellTypeExpression = second.MedianExpression;
                stats.SecondBestCellTypeDetection = second.DetectionRate;
                stats.SpecificityDelta = best.MedianExpression - second.MedianExpression;
            }
            else
            {
                stats.SecondBestCellTypeDetection = stats.CellTypeMetrics.Values.Where(m => m != best).Select(m => m.DetectionRate).DefaultIfEmpty(0).Max();
                stats.SpecificityDelta = best.MedianExpression - detectionLimit;
            }
            stats.DetectionDelta = best.DetectionRate - stats.SecondBestCellTypeDetection;

            // Score to sort by: the gap in intensity, weighted by how often the best type detects the protein, and half of
            // the gap in detection, so that a gap in intensity seen in few cells does not come first.
            const double detectionWeight = 0.5;
            stats.WeightedSpecificityScore = stats.SpecificityDelta * stats.BestCellTypeDetection + detectionWeight * stats.DetectionDelta;
        }

        /// <summary>
        /// Check if protein passes selection criteria
        /// </summary>
        private static bool EvaluateCriteria(ProteinStatistics stats, FeatureSelectionCriteria criteria) =>
            stats.QValue <= criteria.MaxQValue
            && stats.BestCellTypeDetection >= criteria.MinDetectionRate
            && stats.SpecificityDelta >= criteria.MinSpecificityDelta
            && (!criteria.RequireEnoughCells || stats.BestTypeCells >= FeatureSelectionCriteria.EnoughCells);

        /// <summary>
        /// Selects the proteins that pass the criteria, best score first, leaving out each one that is redundant with a better one.
        /// </summary>
        public void SelectPassing(FeatureSelectionResult result, Dictionary<string, Dictionary<string, double>> proteinMatrix)
        {
            var passing = result.AllProteinStats
                .Where(p => p.PassesFilter)
                .OrderByDescending(p => p.WeightedSpecificityScore)
                .ToList();
            var chosen = ApplyRedundancyFilter(passing, proteinMatrix, result.Labels, result.Criteria.MaxCorrelation).ToHashSet();
            foreach (var protein in result.AllProteinStats)
                protein.IsSelected = chosen.Contains(protein);

            result.SelectionFromDistillation = false;
            UpdateSelectedMarkers(result);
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
        /// Goes through the proteins in their order and keeps each one that does not vary together with a protein already kept.
        /// Every value is taken relative to the median of its cell type: two markers of one type always rise together from
        /// type to type, which is what makes them markers; they are redundant when they also rise together from cell to cell.
        /// </summary>
        /// <param name="rankedProteins">Proteins, best first</param>
        /// <param name="proteinMatrix">Expression matrix</param>
        /// <param name="labels">The type of each cell that takes part</param>
        /// <param name="maxCorrelation">Two proteins are redundant when the size of their Spearman correlation reaches this</param>
        public List<ProteinStatistics> ApplyRedundancyFilter(
            List<ProteinStatistics> rankedProteins,
            Dictionary<string, Dictionary<string, double>> proteinMatrix,
            IReadOnlyDictionary<string, string> labels,
            double maxCorrelation = 0.7)
        {
            var cells = labels.ToList();
            var selected = new List<ProteinStatistics>();
            var selectedValues = new List<RankedValues>();

            foreach (var candidate in rankedProteins)
            {
                proteinMatrix.TryGetValue(candidate.ProteinName, out var intensities);
                var values = new RankedValues(cells.Select(cell =>
                    intensities != null && intensities.TryGetValue(cell.Key, out double intensity) && intensity > 0
                        ? Math.Log2(intensity) - candidate.CellTypeMetrics[cell.Value].MedianExpression
                        : double.NaN));

                bool Redundant(RankedValues other) => Math.Abs(StatisticsHelper.Spearman(values, other, minShared: SharedCellsToJudge)) >= maxCorrelation;
                bool anyRedundant = (long)selectedValues.Count * cells.Count < WorthSharing
                    ? selectedValues.Exists(Redundant)
                    : !Parallel.For(0, selectedValues.Count, (i, loop) => { if (Redundant(selectedValues[i])) loop.Stop(); }).IsCompleted;
                if (anyRedundant)
                    continue;

                selected.Add(candidate);
                selectedValues.Add(values);
            }

            return selected;
        }
    }
}
