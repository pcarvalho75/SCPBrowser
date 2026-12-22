using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace SCPBrowser.Services
{
    /// <summary>
    /// What is different when the reference is a marker panel: some tens to hundreds of chosen genes, as TransmutationLearning
    /// writes them, instead of all genes of its cells. A panel can never hold a third of a cell's genes, so a cell is judged
    /// by how much of the panel it detects. Every method can classify with a panel. A call that rests on fewer than
    /// <see cref="FewGenes"/> of those genes is unsure.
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
        /// What the Explorer's header and the PLP settings file say of calls made with a marker panel: how many of its genes
        /// the median cell detects, and that calls on fewer than <see cref="FewGenes"/> genes are unsure. Empty when there
        /// is nothing to say.
        /// </summary>
        public static string Note(IEnumerable<CellTypePredictionResult> results)
        {
            var calls = (results ?? Enumerable.Empty<CellTypePredictionResult>()).Where(r => r is { PanelSize: > 0 }).ToList();
            if (calls.Count == 0) return "";
            int size = calls[0].PanelSize;
            int median = calls.Select(c => c.PanelGenes).OrderBy(n => n).ElementAt((calls.Count - 1) / 2);
            string text = string.Create(CultureInfo.InvariantCulture, $"marker panel: the median cell detects {median} of {size} genes");
            int few = calls.Count(HasFewGenes);
            if (few > 0)
                text += string.Create(CultureInfo.InvariantCulture,
                    $"; calls on fewer than {FewGenes} panel genes are unsure ({few} {(few == 1 ? "cell" : "cells")})");
            return text;
        }

        /// <summary>What the method selector and the import say beside a marker panel. It names no method.</summary>
        public static string Recommendation =>
            string.Create(CultureInfo.InvariantCulture,
                $"This reference is a marker panel. A cell needs at least {MinGenes} of its genes and {MinPercent}% of the panel. A call that rests on fewer than {FewGenes} panel genes is unsure.");
    }
}
