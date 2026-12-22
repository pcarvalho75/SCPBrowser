using System;

namespace SCPBrowser.Services
{
    /// <summary>
    /// The labels a classification gives a cell that it puts in no class: Undetermined (a call below the confidence
    /// threshold), Unassigned (no class or no panel claims it) and Ambiguous (two marker panels tie). They are shown and
    /// coloured like classes, but wherever cells are compared by type these cells have none.
    /// </summary>
    public static class ClassificationOutcome
    {
        /// <summary>True for a label that says how the classification ended, not which class the cell is.</summary>
        public static bool IsOutcome(string? label) =>
            string.Equals(label, ConfidenceThresholdView.Undetermined, StringComparison.OrdinalIgnoreCase)
            || string.Equals(label, CellTypePredictionResult.Unassigned, StringComparison.OrdinalIgnoreCase)
            || string.Equals(label, MarkerClassificationService.Unassigned, StringComparison.OrdinalIgnoreCase)
            || string.Equals(label, MarkerClassificationService.Ambiguous, StringComparison.OrdinalIgnoreCase);
    }
}
