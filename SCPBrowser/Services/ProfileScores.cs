using System;
using System.Collections.Generic;
using System.Linq;

namespace SCPBrowser.Services
{
    /// <summary>
    /// Candidate profile scores judged in the evaluation harness (not used by live classification). Each returns one
    /// value per class, higher meaning a better match.
    /// </summary>
    public static class ProfileScores
    {
        /// <summary>
        /// Per-protein log-scale score: the Pearson correlation between the cell's log2(abundance + 1) and a class's
        /// log2 median, both minus the across-class mean of the log2 medians (the shared abundance backbone), over the
        /// genes the cell detects that every class profile holds. A class whose profile shares fewer than 3 detected
        /// genes with the cell scores 0, as does a correlation with no spread.
        /// </summary>
        public static Dictionary<string, double> PerProteinLog(TranscriptomicDatabase reference, Dictionary<string, double> abundances)
        {
            var classes = reference.CellTypeProfiles.Keys.OrderBy(c => c, StringComparer.Ordinal).ToList();
            var scores = classes.ToDictionary(c => c, _ => 0.0);
            if (abundances == null || abundances.Count == 0 || classes.Count == 0) return scores;

            abundances = GeneNameUtility.ToCellAbundances(abundances);
            bool linear = reference.ResolvedExpressionScale == ExpressionScale.Linear;
            var medians = classes.ToDictionary(c => c, c => GeneNameUtility.ToReferenceColumn(
                reference.CellTypeProfiles[c].MedianExpression, v => linear ? Math.Log2(Math.Max(0, v) + 1) : v));

            // Genes the cell detects that every class holds, in the cell's own order.
            var shared = abundances.Keys.Where(g => classes.All(c => medians[c].TryGetValue(g, out double m) && m > 0)).ToList();
            var backbone = shared.ToDictionary(g => g, g => classes.Average(c => medians[c][g]), GeneNameUtility.Comparer);
            var cell = shared.Select(g => Math.Log2(abundances[g] + 1) - backbone[g]).ToArray();

            foreach (var c in classes)
            {
                int common = abundances.Keys.Count(g => medians[c].TryGetValue(g, out double m) && m > 0);
                if (common < 3) continue;
                var profile = shared.Select(g => medians[c][g] - backbone[g]).ToArray();
                scores[c] = Pearson(cell, profile);
            }
            return scores;
        }

        private static double Pearson(double[] a, double[] b)
        {
            if (a.Length < 2) return 0.0;
            double ma = a.Average(), mb = b.Average();
            double sab = 0, saa = 0, sbb = 0;
            for (int i = 0; i < a.Length; i++)
            {
                double da = a[i] - ma, db = b[i] - mb;
                sab += da * db; saa += da * da; sbb += db * db;
            }
            double d = Math.Sqrt(saa * sbb);
            return d > 0 ? sab / d : 0.0;
        }
    }
}
