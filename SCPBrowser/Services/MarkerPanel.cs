using System;
using System.Collections.Generic;
using System.Linq;

namespace SCPBrowser.Services
{
    /// <summary>
    /// What is different when the reference is a marker panel: some tens to hundreds of chosen genes, as TransmutationLearning
    /// writes them, instead of all genes of its cells. A panel can never hold a third of a cell's genes, so a cell is judged
    /// by how much of the panel it detects. Every method can classify with a panel; the Profile method is recommended, because
    /// the enrichment and the marker coverage of Standard say little when nearly every gene of the reference is a marker.
    /// </summary>
    public static class MarkerPanel
    {
        /// <summary>The fewest panel genes a cell must detect to have enough of the panel.</summary>
        public const int MinGenes = 10;

        /// <summary>The smallest share of the panel, in percent, that a cell must detect to have enough of it.</summary>
        public const int MinPercent = 30;

        /// <summary>Below this number of detected panel genes a call is shown as resting on few genes.</summary>
        public const int FewGenes = 20;

        /// <summary>True when <paramref name="detected"/> of a panel's <paramref name="panelGenes"/> genes are enough for a cell.</summary>
        public static bool IsEnough(int panelGenes, int detected) =>
            detected >= MinGenes && detected * 100L >= MinPercent * (long)panelGenes;

        /// <summary>
        /// Sets on each result how many genes of a marker panel its cell detects. Never stored: it is counted again when
        /// stored calls are read. Does nothing for a full reference.
        /// </summary>
        public static void Count(IDictionary<string, CellTypePredictionResult> results, ProteomicsData data, TranscriptomicDatabase reference)
        {
            if (reference?.IsMarkerPanel != true || results == null || data == null) return;
            var panel = CellTypeClassificationManager.ReferenceGenes(reference);
            foreach (var (run, genes) in CellTypeClassificationManager.ExtractGeneAbundances(data, results.Keys))
                if (results[run] is { } result)
                {
                    result.PanelSize = panel.Count;
                    result.PanelGenes = genes.Keys.Count(panel.Contains);
                }
        }

        /// <summary>True for a call that rests on fewer than <see cref="FewGenes"/> genes of a marker panel.</summary>
        public static bool HasFewGenes(CellTypePredictionResult result) =>
            result is { PanelSize: > 0 } && result.PanelGenes < FewGenes && !string.IsNullOrEmpty(result.TopCellType);

        /// <summary>The hover's line: "Marker panel: 14 of 60 genes detected (few panel genes)"; empty for a full reference.</summary>
        public static string Describe(CellTypePredictionResult result) =>
            result is not { PanelSize: > 0 } ? ""
                : $"\nMarker panel: {result.PanelGenes} of {result.PanelSize} genes detected{(HasFewGenes(result) ? " (few panel genes)" : "")}";

        /// <summary>
        /// What the Explorer's header and the PLP settings file say of calls made with a marker panel: how many rest on few
        /// of its genes, and, for another method than Profile, that Profile is recommended. Empty when there is nothing to say.
        /// </summary>
        public static string Note(IEnumerable<CellTypePredictionResult> results)
        {
            var calls = (results ?? Enumerable.Empty<CellTypePredictionResult>()).Where(r => r is { PanelSize: > 0 }).ToList();
            var parts = new List<string>();
            int few = calls.Count(HasFewGenes);
            if (few > 0)
                parts.Add($"few panel genes (under {FewGenes}) in {few.ToString(System.Globalization.CultureInfo.InvariantCulture)} {(few == 1 ? "cell" : "cells")}");
            if (calls.Any(r => !string.Equals(r.ScorerMethod, ClassifierMethods.Profile, StringComparison.OrdinalIgnoreCase)))
                parts.Add("the reference is a marker panel: the Profile method is recommended");
            return string.Join("; ", parts);
        }

        /// <summary>What the method selector and the import say beside a marker panel.</summary>
        public const string Recommendation =
            "This reference is a marker panel. The Profile method is recommended for it: the enrichment and the marker coverage of " +
            "Standard say little when nearly every gene of the reference is a marker.";
    }
}
