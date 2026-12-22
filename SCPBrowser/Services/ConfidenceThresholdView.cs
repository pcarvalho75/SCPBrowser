using System.Collections.Generic;
using System.Linq;

namespace SCPBrowser.Services
{
    /// <summary>
    /// The cell-type labels as shown under the confidence threshold: a view derived from the stored results, which are
    /// never changed. A result whose method takes the threshold (<see cref="ClassifierMethods.ConfidenceThresholdApplies"/>)
    /// and whose confidence is below it is shown as <see cref="Undetermined"/>; every other result is shown with its
    /// stored top class. Because the stored results are left as they are, raising the threshold and lowering it again
    /// gives every label back exactly, whatever order a result's scores happen to be kept in.
    /// <para>A Profile cell stored as Unassigned (unlike its reference's cells) is shown with the class it resembles most
    /// and marked (<see cref="Marked"/>, <see cref="IsMarked"/>), unless the project shows such cells as Unassigned
    /// (<see cref="ConfidenceThresholds.ShowUnassigned"/>). The threshold then acts on it as on any call.</para>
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
            foreach (var (run, saved) in stored)
            {
                // A cell unlike the reference first keeps its best class, marked, unless the project shows it Unassigned;
                // the threshold then acts on it as on any call.
                var result = saved == null || thresholds.ShowUnassigned ? saved : Marked(saved);
                shown[run] = result != null && IsBelow(result, thresholds.For(result)) ? Relabelled(result, Undetermined) : result!;
            }
            return shown;
        }

        /// <summary>
        /// A Profile result stored as Unassigned (unlike its reference's cells) shown with the class it resembles most,
        /// listed first in its scores: a copy with that class and <see cref="CellTypePredictionResult.NotInReference"/> set.
        /// Every other result is returned as it is: a Profile Unassigned with no class kept, and the marker panels'
        /// Unassigned, which means that no panel matched.
        /// </summary>
        public static CellTypePredictionResult Marked(CellTypePredictionResult result)
        {
            if (!IsNotInReferenceOutcome(result))
                return result!;
            var best = result.Scores?.FirstOrDefault(kv => kv.Key != null && kv.Value != null && !IsOutcomeLabel(kv.Key));
            if (best?.Key == null)
                return result;
            var copy = Relabelled(result, best.Value.Key);
            copy.TopScore = best.Value.Value;
            copy.NotInReference = true;
            return copy;
        }

        /// <summary>
        /// True when the not-in-reference rank flags the result, whichever way it is shown: marked with its best class, or
        /// labelled Unassigned.
        /// </summary>
        public static bool IsMarked(CellTypePredictionResult? result) =>
            result != null && (result.NotInReference || IsNotInReferenceOutcome(result));

        /// <summary>One of the two outcome labels, which name no class.</summary>
        private static bool IsOutcomeLabel(string label) =>
            string.Equals(label, CellTypePredictionResult.Unassigned, System.StringComparison.OrdinalIgnoreCase)
            || string.Equals(label, Undetermined, System.StringComparison.OrdinalIgnoreCase);

        /// <summary>A Profile result labelled Unassigned: the outcome of the not-in-reference rank.</summary>
        private static bool IsNotInReferenceOutcome(CellTypePredictionResult? result) =>
            result != null
            && string.Equals(result.TopCellType, CellTypePredictionResult.Unassigned, System.StringComparison.OrdinalIgnoreCase)
            && ClassifierMethods.Normalize(result.ScorerMethod, null) == ClassifierMethods.Profile;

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
            NotInReference = result.NotInReference,
            InputFingerprint = result.InputFingerprint,
            CalculationVersion = result.CalculationVersion,
            Parameters = result.Parameters,
            ClassifiedAt = result.ClassifiedAt,
            MadeOtherwise = result.MadeOtherwise,
            UnlikeReferenceRank = result.UnlikeReferenceRank,
            UnlikeReferenceOf = result.UnlikeReferenceOf,
        };
    }
}
