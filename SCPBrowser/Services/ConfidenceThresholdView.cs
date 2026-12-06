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
        /// The labels shown for <paramref name="stored"/> under <paramref name="thresholds"/>: a new dictionary over the
        /// same runs, holding the stored result itself where it keeps its class and a copy labelled
        /// <see cref="Undetermined"/> where it falls below the threshold that acts on it
        /// (<see cref="ConfidenceThresholds.For"/>). Null for null.
        /// </summary>
        public static Dictionary<string, CellTypePredictionResult>? Apply(
            Dictionary<string, CellTypePredictionResult>? stored, ConfidenceThresholds thresholds)
        {
            if (stored == null)
                return null;

            var shown = new Dictionary<string, CellTypePredictionResult>(stored.Count, stored.Comparer);
            foreach (var (run, result) in stored)
                shown[run] = result != null && IsBelow(result, thresholds.For(result)) ? Relabelled(result, Undetermined) : result!;
            return shown;
        }

        /// <summary>
        /// The labels shown at the share threshold <paramref name="threshold"/>, with the margin-percentile threshold of
        /// Profile results at its default (off): see <see cref="Apply(Dictionary{string, CellTypePredictionResult}?, ConfidenceThresholds)"/>.
        /// </summary>
        public static Dictionary<string, CellTypePredictionResult>? Apply(
            Dictionary<string, CellTypePredictionResult>? stored, double threshold) =>
            Apply(stored, ConfidenceThresholds.WithShare(threshold));

        /// <summary>True when a result has a call to threshold and its confidence is below the applicable threshold.</summary>
        public static bool IsBelow(CellTypePredictionResult result, double threshold) =>
            !string.IsNullOrEmpty(result?.TopCellType)
            && !string.Equals(result.TopCellType, CellTypePredictionResult.Unassigned, System.StringComparison.OrdinalIgnoreCase)
            && ClassifierMethods.ConfidenceThresholdAppliesTo(result)
            && result.Confidence < threshold;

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
