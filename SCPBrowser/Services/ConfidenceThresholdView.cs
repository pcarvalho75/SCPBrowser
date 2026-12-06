using System.Collections.Generic;

namespace SCPBrowser.Services
{
    /// <summary>
    /// The cell-type labels as shown under the confidence threshold: a view derived from the stored results, which are
    /// never changed. A result whose method takes the threshold (<see cref="ClassifierMethods.ConfidenceThresholdApplies"/>)
    /// and whose confidence is below it is shown as <see cref="Undetermined"/>; every other result is shown with its
    /// stored top class. Because the stored results are left as they are, raising the threshold and lowering it again
    /// gives every label back exactly, whatever order a result's scores happen to be kept in.
    /// </summary>
    public static class ConfidenceThresholdView
    {
        /// <summary>The label of a cell whose confidence is below the threshold.</summary>
        public const string Undetermined = "Undetermined";

        /// <summary>
        /// The labels shown for <paramref name="stored"/> at <paramref name="threshold"/>: a new dictionary over the same
        /// runs, holding the stored result itself where it keeps its class and a copy labelled
        /// <see cref="Undetermined"/> where it falls below the threshold. Null for null.
        /// </summary>
        public static Dictionary<string, CellTypePredictionResult>? Apply(
            Dictionary<string, CellTypePredictionResult>? stored, double threshold)
        {
            if (stored == null)
                return null;

            var shown = new Dictionary<string, CellTypePredictionResult>(stored.Count, stored.Comparer);
            foreach (var (run, result) in stored)
                shown[run] = result != null && IsBelow(result, threshold) ? Relabelled(result, Undetermined) : result!;
            return shown;
        }

        /// <summary>True when the threshold applies to the result, its confidence is below it and the cell is not Unassigned.</summary>
        public static bool IsBelow(CellTypePredictionResult result, double threshold) =>
            ClassifierMethods.ConfidenceThresholdAppliesTo(result) && result.Confidence < threshold && !string.Equals(result.TopCellType, CellTypePredictionResult.Unassigned, System.StringComparison.OrdinalIgnoreCase);

        /// <summary>A copy of <paramref name="result"/> with another top class and every other property kept.</summary>
        public static CellTypePredictionResult Relabelled(CellTypePredictionResult result, string topCellType) => new()
        {
            Scores = result.Scores,
            TopCellType = topCellType,
            TopScore = result.TopScore,
            ScorerMethod = result.ScorerMethod,
            Confidence = result.Confidence,
            MarkerTerms = result.MarkerTerms,
            DecisionMargin = result.DecisionMargin,
            MarginPercentile = result.MarginPercentile,
        };
    }
}
