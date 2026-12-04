using BioTessera.GO;
using BioTessera.Utilities;
using SCPBrowser.Services;
using System;
using System.Collections.Generic;
using System.Linq;

namespace SCPBrowser.GOTools
{
    public class RunGoEnrichmentResult
    {
        public string TopGoTermId { get; set; }
        public string TopGoTermName { get; set; }
        public string Namespace { get; set; }
        public double PValue { get; set; }
        public double FoldEnrichment { get; set; }
        public int OverlapCount { get; set; }
        public List<GoEnrichmentResult> AllSignificantTerms { get; set; } = new List<GoEnrichmentResult>();

        // Diagnostic info
        public int TotalGenesInRun { get; set; }
        public int AnnotatedGenesInRun { get; set; }

        public bool HasAnnotatedGenes => AnnotatedGenesInRun > 0;
        public bool HasSignificantTerms => AllSignificantTerms != null && AllSignificantTerms.Count > 0;
    }

    public class GoEnrichmentManager
    {
        private GoEnrichmentService _enrichmentService;
        private int _taxonId = 9606; // Default to human

        public bool IsLoaded => _enrichmentService != null && _enrichmentService.IsReady;
        public int GeneCount => _enrichmentService?.GeneCount ?? 0;
        public int TermCount => _enrichmentService?.TermCount ?? 0;
        public string? ParentRelationsWarning =>
            _enrichmentService is { IsReady: true, ParentRelationsCurrent: false }
                ? "GO term counts may be incorrect. Re-import Gene Ontology to update the database."
                : null;

        public GoEnrichmentManager(int taxonId = 9606)
        {
            _taxonId = taxonId;
        }

        public void LoadDatabase()
        {
            _enrichmentService = new GoEnrichmentService(_taxonId);
            _enrichmentService.LoadBackground();
        }

        public void SetTaxonId(int taxonId)
        {
            if (_taxonId != taxonId)
            {
                _taxonId = taxonId;
                _enrichmentService?.ClearCache();
                _enrichmentService = null;
            }
        }

        public Dictionary<string, RunGoEnrichmentResult> EnrichAllRuns(
            ProteomicsData proteomicsData,
            double pValueThreshold = 0.05,
            int minOverlap = 2)
        {
            var results = new Dictionary<string, RunGoEnrichmentResult>();

            if (proteomicsData == null || proteomicsData.RawFileNames == null)
                return results;

            if (!IsLoaded)
                LoadDatabase();

            if (!IsLoaded)
                return results;

            var projectGenes = proteomicsData.ProteinQuantMatrix.Keys
                .SelectMany(proteinId => GeneNameUtility.ExtractGeneNames(proteomicsData, proteinId))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();

            // Runs are independent, so they are enriched in parallel; the results are then stored in the original run
            // order, which the GO colour map's term order (and so every colour) follows.
            var runs = proteomicsData.RawFileNames;
            var perRun = new RunGoEnrichmentResult[runs.Count];
            System.Threading.Tasks.Parallel.For(0, runs.Count, i =>
                perRun[i] = EnrichRun(proteomicsData, runs[i], pValueThreshold, minOverlap, projectGenes));

            for (int i = 0; i < runs.Count; i++)
                results[runs[i]] = perRun[i];

            return results;
        }

        private RunGoEnrichmentResult EnrichRun(
     ProteomicsData proteomicsData,
     string runName,
     double pValueThreshold,
     int minOverlap,
     IReadOnlyList<string> projectGenes)
        {
            var geneNames = ExtractGeneNamesForRun(proteomicsData, runName);

            if (geneNames.Count == 0)
                return new RunGoEnrichmentResult
                {
                    TotalGenesInRun = 0,
                    AnnotatedGenesInRun = 0
                };

            var enrichmentResults = _enrichmentService.Analyze(
                geneNames,
                pValueThreshold,
                minOverlap,
                applyFdrCorrection: true,
                backgroundGenes: projectGenes);

            // Get annotated count from the first result, or calculate if no results
            int annotatedCount = enrichmentResults.Count > 0
                ? enrichmentResults.First().SampleTotal
                : _enrichmentService.CountAnnotatedGenes(geneNames);

            if (enrichmentResults.Count == 0)
                return new RunGoEnrichmentResult
                {
                    TotalGenesInRun = geneNames.Count,
                    AnnotatedGenesInRun = annotatedCount
                };

            var topTerm = enrichmentResults.First();

            return new RunGoEnrichmentResult
            {
                TopGoTermId = topTerm.TermIdFormatted,
                TopGoTermName = topTerm.TermName,
                Namespace = NamespaceToString(topTerm.Namespace),
                PValue = topTerm.FdrCorrectedPValue,
                FoldEnrichment = topTerm.FoldEnrichment,
                OverlapCount = topTerm.SampleInTerm,
                AllSignificantTerms = enrichmentResults,
                TotalGenesInRun = geneNames.Count,
                AnnotatedGenesInRun = annotatedCount
            };
        }

        private List<string> ExtractGeneNamesForRun(ProteomicsData proteomicsData, string runName)
        {
            var geneNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var proteinEntry in proteomicsData.ProteinQuantMatrix)
            {
                string proteinId = proteinEntry.Key;
                var runAbundances = proteinEntry.Value;

                // Check if protein is detected in this run
                if (!runAbundances.TryGetValue(runName, out var abundance) || abundance <= 0)
                    continue;

                // Gene symbols for the group: the search engine's gene column when the import has one (the GO
                // database is keyed by symbol), else whatever the identifier itself yields. Parsing the identifier
                // alone returned bare UniProt accessions for DIA-NN groups, which match no GO annotation, so every
                // run of such a project came back with no enrichment at all.
                foreach (var geneName in GeneNameUtility.ExtractGeneNames(proteomicsData, proteinId))
                    geneNames.Add(geneName);
            }

            return geneNames.ToList();
        }

        private string NamespaceToString(GoNamespace ns)
        {
            return ns switch
            {
                GoNamespace.BiologicalProcess => "biological_process",
                GoNamespace.MolecularFunction => "molecular_function",
                GoNamespace.CellularComponent => "cellular_component",
                _ => "unknown"
            };
        }

        public Dictionary<string, System.Windows.Media.Color> GenerateGoTermColorMap(
            Dictionary<string, RunGoEnrichmentResult> enrichmentResults)
        {
            var uniqueGoTerms = enrichmentResults.Values
                .Where(r => !string.IsNullOrEmpty(r.TopGoTermId))
                .Select(r => r.TopGoTermId)
                .Distinct()
                .ToList();

            var colorMap = new Dictionary<string, System.Windows.Media.Color>();
            for (int i = 0; i < uniqueGoTerms.Count; i++)
            {
                double hue = (double)i / uniqueGoTerms.Count * 360.0;
                colorMap[uniqueGoTerms[i]] = ColorMapper.HsvToRgb(hue, 0.7, 0.9);
            }

            return colorMap;
        }
    }
}
