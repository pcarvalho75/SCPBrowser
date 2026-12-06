using BioTessera.Core.Models;
using System;
using System.Collections.Generic;
using System.Linq;
using BioTessera.Core.Analysis;

namespace SCPBrowser.Services
{
    /// <summary>
    /// Converts SCPBrowser ProteomicsData to BioTessera Protein list,
    /// aggregating abundances by biological condition using median.
    /// </summary>
    public static class ProteomicsDataConverter
    {
        public static string[]? GetSubsetEnrichmentBackground(ProteomicsData project,
            ProteomicsData mappedData, HashSet<string>? selectedRuns, Func<Protein, string?>? resolveGene = null)
        {
            var mappedRuns = mappedData.RawFileNames
                .Where(run => selectedRuns is not { Count: > 0 } || selectedRuns.Contains(run))
                .ToHashSet(StringComparer.Ordinal);
            if (project.RawFileNames.All(mappedRuns.Contains))
                return null;

            return GetProjectEnrichmentGenes(project, resolveGene);
        }

        public static string[] GetProjectEnrichmentGenes(ProteomicsData project, Func<Protein, string?>? resolveGene = null)
        {
            return project.ProteinQuantMatrix.Keys.Select(proteinId =>
                {
                    string? gene = GetGeneName(project, proteinId);
                    return resolveGene == null ? gene : resolveGene(new Protein(proteinId) { GeneName = gene });
                })
                .Where(gene => !string.IsNullOrWhiteSpace(gene))
                .Select(gene => gene!)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }

        public static IReadOnlyList<RunMetadata> GetRunMetadata(ProteomicsData data,
            IReadOnlyDictionary<string, string> populations, HashSet<string>? selectedRuns = null)
            => CreateRunMetadata(BuildConditionToRunsMap(data, selectedRuns), populations);

        public static (List<Protein> Proteins, IReadOnlyList<RunMetadata> Runs)? ConvertLassoComparison(
            ProteomicsData project, ProteomicsData eligible, IReadOnlySet<string> selection,
            IReadOnlySet<string> excludedRuns, IReadOnlyDictionary<string, string> populations)
        {
            var selected = eligible.RawFileNames.Where(selection.Contains).ToHashSet(StringComparer.Ordinal);
            var projectRuns = project.RawFileNames.Where(run => !excludedRuns.Contains(run))
                .Distinct(StringComparer.Ordinal).ToArray();
            var lasso = projectRuns.Where(selected.Contains).ToList();
            var reference = projectRuns.Where(run => !selected.Contains(run)).ToList();
            if (lasso.Count == 0 || reference.Count == 0)
                return null;

            var cohorts = new Dictionary<string, List<string>>
            {
                ["Lasso selection"] = lasso,
                ["Other project runs (reference)"] = reference
            };
            var proteins = ConvertConditions(project, cohorts);
            if (cohorts.Keys.Any(cohort => !proteins.Any(protein => protein.Abundances.ContainsKey(cohort))))
                return null;

            return (proteins, CreateRunMetadata(cohorts, populations));
        }

        private static IReadOnlyList<RunMetadata> CreateRunMetadata(Dictionary<string, List<string>> conditions,
            IReadOnlyDictionary<string, string> populations)
        {
            return conditions
                .SelectMany(condition => condition.Value.Distinct(StringComparer.Ordinal).Select(run =>
                    new RunMetadata(run, condition.Key, populations.GetValueOrDefault(run))))
                .ToArray();
        }

        /// <summary>
        /// Converts ProteomicsData to BioTessera Protein list.
        /// Aggregates run-level abundances to condition-level using median.
        /// If selectedRuns is provided, only those runs are included.
        /// </summary>
        public static List<Protein> Convert(ProteomicsData data, HashSet<string> selectedRuns = null)
        {
            if (data == null || data.ProteinQuantMatrix == null || data.ProteinQuantMatrix.Count == 0)
                return new List<Protein>();

            return ConvertConditions(data, BuildConditionToRunsMap(data, selectedRuns));
        }

        private static List<Protein> ConvertConditions(ProteomicsData data, Dictionary<string, List<string>> conditionToRuns)
        {
            if (conditionToRuns.Count == 0)
                return new List<Protein>();

            var proteins = new List<Protein>();

            foreach (var proteinEntry in data.ProteinQuantMatrix)
            {
                string proteinId = proteinEntry.Key;
                var runAbundances = proteinEntry.Value;

                // Aggregate abundances by condition (median)
                var conditionAbundances = new Dictionary<string, double>();
                var conditionRunAbundances = new Dictionary<string, IReadOnlyDictionary<string, double>>();

                foreach (var condition in conditionToRuns)
                {
                    var values = new List<double>();
                    var perRun = new Dictionary<string, double>(condition.Value.Count);
                    foreach (string run in condition.Value)
                    {
                        double abundance = runAbundances.TryGetValue(run, out double measured) ? measured : double.NaN;
                        perRun[run] = abundance;
                        if (abundance > 0)
                            values.Add(abundance);
                    }

                    conditionRunAbundances[condition.Key] = perRun;
                    if (values.Count > 0)
                        conditionAbundances[condition.Key] = Median(values);
                }

                // Skip proteins with no valid abundances
                if (conditionAbundances.Count == 0)
                    continue;

                proteins.Add(new Protein
                {
                    UniProtId = proteinId,
                    GeneName = GetGeneName(data, proteinId),
                    Abundances = conditionAbundances,
                    RunAbundances = conditionRunAbundances,
                    GoTerms = new List<string>(),
                });
            }

            return proteins;
        }

        private static string? GetGeneName(ProteomicsData data, string proteinId)
        {
            if (data.ProteinToGeneMap != null
                && data.ProteinToGeneMap.TryGetValue(proteinId, out var mappedGene)
                && !string.IsNullOrWhiteSpace(mappedGene))
            {
                string? gene = GeneNameUtility.ExtractGeneNamesFromGroup(mappedGene).FirstOrDefault();
                if (!string.IsNullOrEmpty(gene))
                    return gene;
            }

            return GeneNameUtility.ExtractGeneNamesFromGroup(proteinId).FirstOrDefault();
        }

        /// <summary>
        /// Builds a mapping from biological condition to list of run names.
        /// If selectedRuns is provided, only those runs are included.
        /// </summary>
        private static Dictionary<string, List<string>> BuildConditionToRunsMap(ProteomicsData data, HashSet<string> selectedRuns = null)
        {
            var conditionToRuns = new Dictionary<string, List<string>>();

            // Determine which runs to include: null means no selection was made (all runs), an empty set that nothing
            // is selected (no run).
            var runsToInclude = selectedRuns != null
                ? data.RawFileNames.Where(run => selectedRuns.Contains(run)).ToList()
                : data.RawFileNames;

            if (data.BiologicalConditionPerFile == null || data.BiologicalConditionPerFile.Count == 0)
            {
                // No conditions - create single "All" condition
                if (runsToInclude.Count > 0)
                    conditionToRuns["All"] = runsToInclude.ToList();
            }
            else
            {
                foreach (var run in runsToInclude)
                {
                    string condition = "Unassigned";
                    if (data.BiologicalConditionPerFile.TryGetValue(run, out var cond) && !string.IsNullOrEmpty(cond))
                    {
                        condition = cond;
                    }

                    if (!conditionToRuns.ContainsKey(condition))
                        conditionToRuns[condition] = new List<string>();

                    conditionToRuns[condition].Add(run);
                }
            }

            return conditionToRuns;
        }     /// <summary>
              /// Calculates the median of a list of values.
              /// </summary>
        private static double Median(List<double> values)
        {
            if (values.Count == 0)
                return 0;

            var sorted = values.OrderBy(v => v).ToList();
            int count = sorted.Count;

            if (count % 2 == 0)
                return (sorted[count / 2 - 1] + sorted[count / 2]) / 2.0;

            return sorted[count / 2];
        }
    }
}
