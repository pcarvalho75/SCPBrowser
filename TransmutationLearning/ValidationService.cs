using System;
using System.Collections.Generic;
using System.Linq;

namespace TransmutationLearning
{
    /// <summary>
    /// Service for validating the quality of transmutation learning results.
    /// Implements self-consistency check and cross-validation.
    /// </summary>
    public class ValidationService
    {
        /// <summary>
        /// k-fold cross-validation of the whole procedure. Each fold calls <paramref name="train"/> with its training cells
        /// only, so the labels it votes for and the markers it chooses know nothing of the held-out cells; these are then
        /// classified by the nearest class average and compared with their original labels. The folds have the same mix of
        /// types and are the same at every call.
        /// </summary>
        /// <param name="cells">The retained cells, with their original labels</param>
        /// <param name="proteinMatrix">Protein expression matrix</param>
        /// <param name="train">The labels and markers that a set of training cells gives</param>
        /// <param name="k">Number of folds</param>
        /// <param name="foldStarted">Told the number of each fold as it starts</param>
        public CrossValidationResult RunCrossValidation(
            List<CellClassification> cells,
            Dictionary<string, Dictionary<string, double>> proteinMatrix,
            Func<List<CellClassification>, TrainedPanel> train,
            int k = 5,
            Action<int> foldStarted = null)
        {
            var result = new CrossValidationResult { NumFolds = k, TotalCells = cells.Count };

            if (cells.Count < k * 2)
            {
                result.ErrorMessage = $"Too few cells ({cells.Count}) for {k}-fold cross-validation.";
                return result;
            }

            result.LargestTypeShare = cells.GroupBy(c => c.Labels).Max(g => g.Count()) / (double)cells.Count;

            var folds = BalancedFolds(cells, k);
            for (int fold = 0; fold < k; fold++)
            {
                foldStarted?.Invoke(fold + 1);
                var held = folds[fold];
                var heldRuns = held.Select(c => c.Run).ToHashSet();
                var panel = train(cells.Where(c => !heldRuns.Contains(c.Run)).ToList());

                var markers = panel.Markers.ToList();
                if (markers.Count > 0)
                    result.FoldsWithMarkers++;
                var training = cells.Where(c => !heldRuns.Contains(c.Run) && panel.Labels[c.Run] != KnnDistillationService.Unassigned).ToList();
                var centroids = BuildCentroids(training, proteinMatrix, markers, panel.Labels);

                int correct = 0;
                foreach (var cell in held)
                {
                    var vector = GetCellVector(cell.Run, proteinMatrix, markers);
                    string label = vector == null ? null : ClassifyByNearestCentroid(vector, centroids).label;
                    if (label == null)
                        result.CellsNotScored++;
                    else if (label == cell.Labels)
                        correct++;
                }
                result.CorrectCells += correct;
                result.FoldAccuracies.Add(held.Count > 0 ? (double)correct / held.Count : 0);
            }

            if (result.FoldsWithMarkers == 0)
            {
                result.ErrorMessage = $"In none of the {k} folds did the training cells give a marker, so nothing could be classified. " +
                    "Markers found with all cells but not with four fifths of them are weak.";
                return result;
            }

            result.IsValid = true;
            result.PassesValidation = result.Accuracy >= PassingAccuracy && result.Accuracy > result.LargestTypeShare;
            if (!result.PassesValidation)
            {
                result.WarningMessage = result.Accuracy <= result.LargestTypeShare
                    ? "The held-out cells did not get their original label back more often than by naming the largest type for every cell."
                    : $"Fewer than {PassingAccuracy:P0} of the held-out cells got their original label back.";
            }

            return result;
        }

        /// <summary>The share of held-out cells above which the screen shows a pass. It is a rule of thumb of this program.</summary>
        internal const double PassingAccuracy = 0.75;

        /// <summary>
        /// The cells dealt into k folds: the cells of each type in a random order that is always the same, one type after the
        /// other, so every fold gets its share of each type and the folds differ by one cell at most.
        /// </summary>
        internal static List<List<CellClassification>> BalancedFolds(List<CellClassification> cells, int k)
        {
            var random = new Random(42);
            var folds = Enumerable.Range(0, k).Select(_ => new List<CellClassification>()).ToList();
            int next = 0;
            foreach (var type in cells.GroupBy(c => c.Labels).OrderBy(g => g.Key, StringComparer.Ordinal))
                foreach (var cell in type.OrderBy(c => c.Run, StringComparer.Ordinal).Select(c => (c, order: random.Next())).OrderBy(x => x.order).Select(x => x.c))
                    folds[next++ % k].Add(cell);
            return folds;
        }

        /// <summary>
        /// Run self-consistency validation on the selected markers.
        /// Builds a centroid classifier from training data and re-classifies
        /// the same cells to check if labels are self-consistent.
        /// </summary>
        /// <param name="retainedCells">Cells used for training</param>
        /// <param name="proteinMatrix">Protein expression matrix</param>
        /// <param name="selectedMarkers">Markers selected for the classifier</param>
        /// <param name="effectiveLabels">Labels to validate against (distilled or original)</param>
        /// <returns>Validation result with agreement metrics</returns>
        public ValidationResult RunSelfConsistencyCheck(
            List<CellClassification> retainedCells,
            Dictionary<string, Dictionary<string, double>> proteinMatrix,
            List<ProteinStatistics> selectedMarkers,
            Dictionary<string, string> effectiveLabels)
        {
            var result = new ValidationResult();

            if (selectedMarkers == null || selectedMarkers.Count == 0)
            {
                result.IsValid = false;
                result.ErrorMessage = "No markers selected";
                return result;
            }

            // Get marker protein names
            var markerProteins = selectedMarkers.Select(m => m.ProteinName).ToList();

            // Step 1: Build centroids for each cell type using training data
            var centroids = BuildCentroids(retainedCells, proteinMatrix, markerProteins, effectiveLabels);

            if (centroids.Count < 2)
            {
                result.IsValid = false;
                result.ErrorMessage = "Need at least 2 cell types to validate";
                return result;
            }

            // Step 2: Re-classify each cell using centroid similarity
            int totalCells = 0;
            int agreementCount = 0;
            var confusionMatrix = new Dictionary<string, Dictionary<string, int>>();
            var perCellResults = new List<CellValidationResult>();

            foreach (var cell in retainedCells)
            {
                if (!effectiveLabels.TryGetValue(cell.Run, out var originalLabel))
                    continue;

                // Get cell's expression vector for marker proteins
                var cellVector = GetCellVector(cell.Run, proteinMatrix, markerProteins);
                if (cellVector == null)
                    continue;

                // Find most similar centroid
                var (predictedLabel, confidence) = ClassifyByNearestCentroid(cellVector, centroids);
                if (predictedLabel == null)
                    continue;

                totalCells++;
                bool isMatch = predictedLabel == originalLabel;
                if (isMatch)
                    agreementCount++;

                // Record per-cell result
                perCellResults.Add(new CellValidationResult
                {
                    Run = cell.Run,
                    OriginalLabel = originalLabel,
                    PredictedLabel = predictedLabel,
                    Confidence = confidence,
                    IsMatch = isMatch
                });

                // Update confusion matrix
                if (!confusionMatrix.ContainsKey(originalLabel))
                    confusionMatrix[originalLabel] = new Dictionary<string, int>();
                if (!confusionMatrix[originalLabel].ContainsKey(predictedLabel))
                    confusionMatrix[originalLabel][predictedLabel] = 0;
                confusionMatrix[originalLabel][predictedLabel]++;
            }

            // Compute metrics
            result.TotalCells = totalCells;
            result.AgreementCount = agreementCount;
            result.AgreementRate = totalCells > 0 ? (double)agreementCount / totalCells : 0;
            result.ConfusionMatrix = confusionMatrix;
            result.PerCellResults = perCellResults;
            result.CellTypes = centroids.Keys.ToList();

            // Determine if validation passed (>= 80% agreement)
            result.PassesValidation = result.AgreementRate >= 0.80;
            result.IsValid = true;

            // Generate warning message if needed
            if (!result.PassesValidation)
            {
                result.WarningMessage = $"Self-consistency check: {result.AgreementRate:P1} agreement " +
                    $"(threshold: 80%).\n\n" +
                    $"This may indicate:\n" +
                    $"• Noisy or poorly separated clusters\n" +
                    $"• Complex non-spherical cluster shapes (e.g., developmental trajectories)\n" +
                    $"• Insufficient marker coverage for some cell types\n\n" +
                    $"Note: Centroid-based validation assumes spherical clusters. " +
                    $"Trajectory-like data (e.g., differentiating cells) may fail validation " +
                    $"even when the classifier is valid.";
            }

            return result;
        }

        /// <summary>
        /// Build centroid (mean expression) for each cell type
        /// </summary>
        private Dictionary<string, double[]> BuildCentroids(
            List<CellClassification> cells,
            Dictionary<string, Dictionary<string, double>> proteinMatrix,
            List<string> markerProteins,
            IReadOnlyDictionary<string, string> effectiveLabels)
        {
            var centroids = new Dictionary<string, double[]>();
            var cellTypeVectors = new Dictionary<string, List<double[]>>();

            // Group cells by type
            foreach (var cell in cells)
            {
                if (!effectiveLabels.TryGetValue(cell.Run, out var cellType))
                    continue;

                var vector = GetCellVector(cell.Run, proteinMatrix, markerProteins);
                if (vector == null)
                    continue;

                if (!cellTypeVectors.ContainsKey(cellType))
                    cellTypeVectors[cellType] = new List<double[]>();
                cellTypeVectors[cellType].Add(vector);
            }

            // Compute mean for each type
            foreach (var kvp in cellTypeVectors)
            {
                if (kvp.Value.Count == 0)
                    continue;

                int nProteins = markerProteins.Count;
                var centroid = new double[nProteins];

                for (int p = 0; p < nProteins; p++)
                {
                    var values = kvp.Value
                        .Select(v => v[p])
                        .Where(x => !double.IsNaN(x))
                        .ToList();

                    centroid[p] = values.Count > 0 ? values.Average() : double.NaN;
                }

                centroids[kvp.Key] = centroid;
            }

            return centroids;
        }

        /// <summary>
        /// Get expression vector for a cell (log2 intensities)
        /// </summary>
        private double[] GetCellVector(
            string run,
            Dictionary<string, Dictionary<string, double>> proteinMatrix,
            List<string> markerProteins)
        {
            var vector = new double[markerProteins.Count];
            int detected = 0;

            for (int i = 0; i < markerProteins.Count; i++)
            {
                string protein = markerProteins[i];
                if (proteinMatrix.TryGetValue(protein, out var proteinData) &&
                    proteinData.TryGetValue(run, out var intensity) &&
                    intensity > 0)
                {
                    vector[i] = Math.Log2(intensity);
                    detected++;
                }
                else
                {
                    vector[i] = double.NaN;
                }
            }

            // Require at least 20% of markers detected
            if (detected < markerProteins.Count * 0.2)
                return null;

            return vector;
        }

        /// <summary>
        /// Classify a cell by finding nearest centroid (cosine similarity). The label is null when the cell shares too few
        /// markers with every centroid.
        /// </summary>
        private (string label, double confidence) ClassifyByNearestCentroid(
            double[] cellVector,
            Dictionary<string, double[]> centroids)
        {
            string bestLabel = null;
            double bestSimilarity = double.MinValue;
            double secondBest = double.MinValue;

            foreach (var kvp in centroids)
            {
                if (CosineSimilarity(cellVector, kvp.Value) is not double similarity)
                    continue;
                if (similarity > bestSimilarity)
                {
                    secondBest = bestSimilarity;
                    bestSimilarity = similarity;
                    bestLabel = kvp.Key;
                }
                else if (similarity > secondBest)
                {
                    secondBest = similarity;
                }
            }

            // Confidence is the gap between best and second-best
            double confidence = bestSimilarity - secondBest;
            return (bestLabel, confidence);
        }

        /// <summary>
        /// Compute cosine similarity between two vectors (pairwise complete), or null with fewer than 3 shared values
        /// </summary>
        private double? CosineSimilarity(double[] a, double[] b)
        {
            double dotProduct = 0;
            double normA = 0;
            double normB = 0;
            int shared = 0;

            for (int i = 0; i < a.Length; i++)
            {
                if (!double.IsNaN(a[i]) && !double.IsNaN(b[i]))
                {
                    dotProduct += a[i] * b[i];
                    normA += a[i] * a[i];
                    normB += b[i] * b[i];
                    shared++;
                }
            }

            if (shared < 3 || normA == 0 || normB == 0)
                return null;

            return dotProduct / (Math.Sqrt(normA) * Math.Sqrt(normB));
        }
    }

    /// <summary>
    /// Result of self-consistency validation
    /// </summary>
    public class ValidationResult
    {
        public bool IsValid { get; set; }
        public string ErrorMessage { get; set; }
        public string WarningMessage { get; set; }

        public int TotalCells { get; set; }
        public int AgreementCount { get; set; }
        public double AgreementRate { get; set; }
        public bool PassesValidation { get; set; }

        public List<string> CellTypes { get; set; } = new List<string>();
        public Dictionary<string, Dictionary<string, int>> ConfusionMatrix { get; set; }
            = new Dictionary<string, Dictionary<string, int>>();
        public List<CellValidationResult> PerCellResults { get; set; }
            = new List<CellValidationResult>();

        /// <summary>
        /// Get per-cell-type accuracy
        /// </summary>
        public Dictionary<string, double> GetPerTypeAccuracy()
        {
            var result = new Dictionary<string, double>();
            foreach (var cellType in CellTypes)
            {
                var cellsOfType = PerCellResults.Where(r => r.OriginalLabel == cellType).ToList();
                if (cellsOfType.Count > 0)
                {
                    result[cellType] = (double)cellsOfType.Count(r => r.IsMatch) / cellsOfType.Count;
                }
            }
            return result;
        }
    }

    /// <summary>
    /// Validation result for a single cell
    /// </summary>
    public class CellValidationResult
    {
        public string Run { get; set; }
        public string OriginalLabel { get; set; }
        public string PredictedLabel { get; set; }
        public double Confidence { get; set; }
        public bool IsMatch { get; set; }
    }

    /// <summary>
    /// Result of k-fold cross-validation
    /// </summary>
    public class CrossValidationResult
    {
        public bool IsValid { get; set; }
        public string ErrorMessage { get; set; }
        public string WarningMessage { get; set; }
        public bool PassesValidation { get; set; }

        public int NumFolds { get; set; }

        /// <summary>The folds whose training cells gave at least one marker.</summary>
        public int FoldsWithMarkers { get; set; }

        /// <summary>Correct cells over all cells of each fold.</summary>
        public List<double> FoldAccuracies { get; set; } = new List<double>();

        public int TotalCells { get; set; }

        /// <summary>The held-out cells that got their original label back.</summary>
        public int CorrectCells { get; set; }

        /// <summary>The cells with too few of their fold's markers to be classified. They count as not correct.</summary>
        public int CellsNotScored { get; set; }

        /// <summary>The share of the most common original label: what naming it for every cell would get right.</summary>
        public double LargestTypeShare { get; set; }

        public double Accuracy => TotalCells > 0 ? (double)CorrectCells / TotalCells : 0;
    }
}
