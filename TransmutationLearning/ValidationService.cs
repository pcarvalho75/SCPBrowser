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
        /// classified (see <see cref="PanelClassifier"/>) and compared with their original labels. The folds have the same mix of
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
                var training = cells.Where(c => !heldRuns.Contains(c.Run));
                var classifier = new PanelClassifier(training, proteinMatrix, markers, panel.Labels);

                int correct = 0;
                foreach (var cell in held)
                {
                    string label = classifier.Classify(cell.Run);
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

            // Step 1: Learn the types from the cells
            var classifier = new PanelClassifier(retainedCells, proteinMatrix, markerProteins, effectiveLabels);

            if (classifier.Types.Count < 2)
            {
                result.IsValid = false;
                result.ErrorMessage = "Need at least 2 cell types to validate";
                return result;
            }

            // Step 2: Classify each cell again
            int totalCells = 0;
            int agreementCount = 0;
            var confusionMatrix = new Dictionary<string, Dictionary<string, int>>();
            var perCellResults = new List<CellValidationResult>();

            foreach (var cell in retainedCells)
            {
                if (!effectiveLabels.TryGetValue(cell.Run, out var originalLabel) || originalLabel == KnnDistillationService.Unassigned)
                    continue;

                string predictedLabel = classifier.Classify(cell.Run);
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
            result.CellTypes = classifier.Types.ToList();

            // Determine if validation passed (>= 80% agreement)
            result.PassesValidation = result.AgreementRate >= 0.80;
            result.IsValid = true;

            // Generate warning message if needed
            if (!result.PassesValidation)
            {
                result.WarningMessage = $"Self-consistency check: {result.AgreementRate:P1} agreement " +
                    $"(threshold: 80%).\n\n" +
                    $"This may indicate:\n" +
                    $"• Types that differ little in these markers\n" +
                    $"• Cells that pass gradually from one type to another (differentiation, for example)\n" +
                    $"• Too few markers for some cell types";
            }

            return result;
        }
    }

    /// <summary>
    /// Classifies a cell with a panel. For every type and marker it learns how often the marker is detected and its mean
    /// log2 value where it is; a cell goes to the type under which its detections and values are most likely (a naive
    /// Bayes rule: the markers count one by one, and a common type is not preferred). A marker that is absent therefore
    /// speaks too, which a panel with proteins of one type only needs. This is the check of this program; SCPBrowser has
    /// its own methods.
    /// </summary>
    internal sealed class PanelClassifier
    {
        private readonly Dictionary<string, double>[] _markers;
        private readonly Dictionary<string, (double Detection, double Mean)[]> _types = new();
        private readonly double[] _variance;

        /// <param name="cells">The cells to learn from; one without a type in <paramref name="labels"/>, or left unassigned, is passed over</param>
        public PanelClassifier(IEnumerable<CellClassification> cells, Dictionary<string, Dictionary<string, double>> proteinMatrix,
            List<string> markers, IReadOnlyDictionary<string, string> labels)
        {
            _markers = markers.Select(m => proteinMatrix.GetValueOrDefault(m) ?? new Dictionary<string, double>()).ToArray();
            _variance = new double[_markers.Length];
            var runs = cells
                .Where(c => labels.TryGetValue(c.Run, out string type) && type != KnnDistillationService.Unassigned)
                .GroupBy(c => labels[c.Run], c => c.Run)
                .OrderBy(g => g.Key, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.ToList());
            foreach (string type in runs.Keys)
                _types[type] = new (double, double)[_markers.Length];

            for (int m = 0; m < _markers.Length; m++)
            {
                var values = runs.ToDictionary(r => r.Key, r => r.Value.Select(run => Value(m, run)).OfType<double>().ToList());
                double overall = values.Values.Where(v => v.Count > 0).Select(v => v.Average()).DefaultIfEmpty(0).Average();
                double squares = 0;
                foreach (var (type, own) in values)
                {
                    // With few cells every estimate leans on one made-up cell more: one with the marker's overall mean,
                    // and one cell that detects it and one that does not.
                    double mean = (own.Sum() + overall) / (own.Count + 1);
                    _types[type][m] = ((own.Count + 1.0) / (runs[type].Count + 2.0), mean);
                    squares += own.Sum(v => (v - mean) * (v - mean));
                }
                // The spread within the types, shared by all of them, with one made-up deviation of 0.5 log2 units.
                int free = Math.Max(0, values.Values.Sum(v => v.Count) - values.Count);
                _variance[m] = (squares + 0.25) / (free + 1);
            }
        }

        public IReadOnlyCollection<string> Types => _types.Keys;

        /// <summary>The most likely type of a cell, or null when it detects none of the markers.</summary>
        public string Classify(string run)
        {
            var values = Enumerable.Range(0, _markers.Length).Select(m => Value(m, run)).ToArray();
            if (values.All(v => v == null) || _types.Count == 0)
                return null;

            return _types.Keys.MaxBy(type =>
            {
                double likelihood = 0;
                for (int m = 0; m < values.Length; m++)
                {
                    var (detection, mean) = _types[type][m];
                    likelihood += values[m] is double value
                        ? Math.Log(detection) - (value - mean) * (value - mean) / (2 * _variance[m])
                        : Math.Log(1 - detection);
                }
                return likelihood;
            });
        }

        private double? Value(int marker, string run) =>
            _markers[marker].TryGetValue(run, out double intensity) && intensity > 0 ? Math.Log2(intensity) : null;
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

        /// <summary>The cells that detect none of their fold's markers. They count as not correct.</summary>
        public int CellsNotScored { get; set; }

        /// <summary>The share of the most common original label: what naming it for every cell would get right.</summary>
        public double LargestTypeShare { get; set; }

        public double Accuracy => TotalCells > 0 ? (double)CorrectCells / TotalCells : 0;
    }
}
