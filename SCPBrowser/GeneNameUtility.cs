using System;
using System.Collections.Generic;
using BioTessera.Utilities;
using SCPBrowser.Services;

namespace SCPBrowser
{
    /// <summary>
    /// SCPBrowser-specific gene name helpers that build on BioTessera's GeneNameExtractor.
    /// For single protein identifiers, use GeneNameExtractor.Extract directly.
    /// </summary>
    public static class GeneNameUtility
    {
        /// <summary>
        /// The one comparer for gene names in classification: both classifiers, every reference profile, the
        /// reference browser and the diagnostics exports. Gene symbols are compared without regard to case, so a
        /// reference written "Vim" (mouse style) meets data written "VIM" (human style, or upper-cased by a search
        /// engine).
        /// </summary>
        public static readonly StringComparer Comparer = StringComparer.OrdinalIgnoreCase;

        /// <summary>
        /// One cell's gene abundances keyed with <see cref="Comparer"/>. When two names differ only in case, the
        /// larger abundance is kept, the rule already used when two protein groups give the same gene. Returns the
        /// argument itself when it already uses <see cref="Comparer"/>.
        /// </summary>
        public static Dictionary<string, double> ToCellAbundances(Dictionary<string, double> abundances)
        {
            if (abundances == null || Comparer.Equals(abundances.Comparer)) return abundances;

            var merged = new Dictionary<string, double>(abundances.Count, Comparer);
            foreach (var (gene, value) in abundances)
                merged[gene] = merged.TryGetValue(gene, out double existing) ? Math.Max(existing, value) : value;
            return merged;
        }

        /// <summary>
        /// A copy of one reference column (gene to value) keyed with <see cref="Comparer"/>. When two names differ
        /// only in case, the entry read last is kept, as for an exact duplicate in every reference reader.
        /// </summary>
        public static Dictionary<string, double> ToReferenceColumn(IEnumerable<KeyValuePair<string, double>> values,
            Func<double, double> transform = null)
        {
            var column = new Dictionary<string, double>(Comparer);
            if (values == null) return column;
            foreach (var (gene, value) in values)
                column[gene] = transform == null ? value : transform(value);
            return column;
        }

        /// <summary>
        /// Extracts gene names from a semicolon/comma-delimited protein group string
        /// (e.g., "RPL4_HUMAN;ACTB_HUMAN" → ["RPL4", "ACTB"]).
        /// </summary>
        public static List<string> ExtractGeneNamesFromGroup(string proteinGroup)
        {
            var result = new List<string>();

            var parts = proteinGroup.Split(';', ',');
            foreach (var part in parts)
            {
                var geneName = GeneNameExtractor.Extract(part.Trim());
                if (!string.IsNullOrEmpty(geneName))
                    result.Add(geneName);
            }

            return result;
        }

        /// <summary>
        /// Extracts gene names from a protein group using the ProteinToGeneMap when available,
        /// falling back to parsing the protein group ID directly when it holds no name for it (a blank entry included).
        /// </summary>
        public static List<string> ExtractGeneNames(ProteomicsData proteomicsData, string proteinGroup)
        {
            if (proteomicsData.ProteinToGeneMap != null
                && proteomicsData.ProteinToGeneMap.TryGetValue(proteinGroup, out string genesString)
                && !string.IsNullOrWhiteSpace(genesString)
                && ExtractGeneNamesFromGroup(genesString) is { Count: > 0 } mapped)
                return mapped;

            return ExtractGeneNamesFromGroup(proteinGroup);
        }
    }
}
