using MathNet.Numerics.Statistics;
using System;
using System.Collections.Generic;
using System.Linq;

namespace SCPBrowser
{
    /// <summary>
    /// Predicts cell types by comparing proteomics data against aggregated transcriptomic cell type profiles
    /// Uses a sophisticated scoring system combining correlation, specificity, and enrichment statistics
    /// </summary>
    public class CellTypePredictor
    {
        private readonly TranscriptomicDatabase _database;
        // Each class's median and percent-expressing columns, keyed with GeneNameUtility.Comparer whatever comparer
        // the profile's own dictionaries were built with, so gene matching never depends on the reference's producer.
        private readonly Dictionary<string, Dictionary<string, double>> _medianByClass = new();
        private readonly Dictionary<string, Dictionary<string, double>> _percentByClass = new();
        private readonly Dictionary<string, double> _geneSpecificity;
        private readonly Dictionary<string, HashSet<string>> _cellTypeMarkers;
        private readonly double _minPercentExpressing;

        public Dictionary<string, HashSet<string>> CellTypeMarkers => _cellTypeMarkers;

        // Softmax temperatures for the four scoring channels. They alone determine how peaked the reported
        // relative score is, yet they appear nowhere in the UI - so they are named here and printed into the
        // diagnostics export rather than living as bare literals mid-method. Smaller T = more decisive.
        /// <summary>Spearman channel temperature. Range is -1..1, so 0.1 means a 0.1 difference gives ~2.7x odds.</summary>
        public const double TSpearman = 0.1;
        /// <summary>Enrichment channel temperature over -log10(p): 2.0 means a 100x p-value difference gives ~2.7x odds.</summary>
        public const double TEnrichment = 2.0;
        /// <summary>Marker-coverage channel temperature. Range is 0..1, so 0.15 means a 15% difference gives ~2.7x odds.</summary>
        public const double TCoverage = 0.15;
        /// <summary>Specificity has no fixed range, so its temperature auto-scales to this fraction of the median score.</summary>
        public const double TSpecificityMedianFactor = 0.2;
        /// <summary>Floor for the auto-scaled specificity temperature, so a tiny median cannot make the softmax explode.</summary>
        public const double TSpecificityFloor = 1.0;

        /// <summary>
        /// Creates a new CellTypePredictor using aggregated cell type profiles
        /// </summary>
        /// <param name="database">Database containing cell type profiles (not individual cells)</param>
        /// <param name="markerSpecificityThreshold">Minimum specificity score for a gene to be considered a marker.
        /// If negative, auto-calculated as log(N/2) where N = number of cell types (recommended). Default: -1 (auto)</param>
        /// <param name="minPercentExpressing">Minimum fraction of a class's cells that must express a gene for it to
        /// qualify as a marker. NOTE the units are whatever the profile producer stored: the TSV parser writes a 0-1
        /// fraction, while the proteomic builders write a 0-100 percentage — so the historical default of 0.2 is a
        /// no-op against percentage-scale profiles (it means "0.2%"). Kept at 0.2 so existing behaviour is unchanged;
        /// pass 20.0 to actually require 20% expression on percentage-scale profiles.</param>
        public CellTypePredictor(TranscriptomicDatabase database, double markerSpecificityThreshold = -1,
            double minPercentExpressing = 0.2)
        {
            _minPercentExpressing = minPercentExpressing;
            _database = database ?? throw new ArgumentNullException(nameof(database));

            if (_database.CellTypeProfiles == null || _database.CellTypeProfiles.Count == 0)
                throw new ArgumentException("No cell type profiles found in the reference database. Import omic reference data first.", nameof(database));

            foreach (var (cellType, profile) in _database.CellTypeProfiles)
            {
                _medianByClass[cellType] = GeneNameUtility.ToReferenceColumn(profile.MedianExpression);
                _percentByClass[cellType] = GeneNameUtility.ToReferenceColumn(profile.PercentExpressing);
            }

            // Pre-calculate gene specificity and marker sets for efficient prediction
            _geneSpecificity = CalculateGeneSpecificity();

            // Auto-calculate threshold: log(N/2) ensures only genes in ≤ 2 cell types qualify
                if (markerSpecificityThreshold < 0)
                    markerSpecificityThreshold = Math.Log((double)_database.CellTypeProfiles.Count / 2.0);

                _cellTypeMarkers = DefineCellTypeMarkers(markerSpecificityThreshold);
            }

        /// <summary>
        /// Calculates how specific each gene is to certain cell types
        /// Higher specificity = gene is expressed in fewer cell types (more discriminative)
        /// Uses inverse document frequency (IDF) logic: log(total_cell_types / cell_types_expressing_gene)
        /// </summary>
        private Dictionary<string, double> CalculateGeneSpecificity()
        {
            var specificity = new Dictionary<string, double>(GeneNameUtility.Comparer);
            int totalCellTypes = _database.CellTypeProfiles.Count;

            if (totalCellTypes == 0)
                return specificity;

            // Collect all unique genes across all cell type profiles
            var allGenes = new HashSet<string>(GeneNameUtility.Comparer);
            foreach (var median in _medianByClass.Values)
            {
                foreach (var gene in median.Keys)
                {
                    allGenes.Add(gene);
                }
            }

            // Calculate specificity for each gene
            foreach (var gene in allGenes)
            {
                int cellTypesExpressingGene = 0;

                // Count how many cell types express this gene (median > 0)
                foreach (var median in _medianByClass.Values)
                {
                    if (median.TryGetValue(gene, out double value) && value > 0)
                    {
                        cellTypesExpressingGene++;
                    }
                }

                // IDF-style specificity: genes expressed in fewer cell types are more specific
                if (cellTypesExpressingGene > 0)
                {
                    specificity[gene] = Math.Log((double)totalCellTypes / cellTypesExpressingGene);
                }
                else
                {
                    specificity[gene] = 0;
                }
            }

            return specificity;
        }

        private Dictionary<string, HashSet<string>> DefineCellTypeMarkers(double specificityThreshold)
        {
            var markers = new Dictionary<string, HashSet<string>>();

            foreach (var (cellType, median) in _medianByClass)
            {
                var percent = _percentByClass[cellType];
                markers[cellType] = new HashSet<string>(GeneNameUtility.Comparer);
                int candidateGenes = 0;
                int passedSpecificity = 0;
                int passedPercent = 0;

                // Consider genes that are both specific and well-expressed in this cell type
                foreach (var (gene, medianExpression) in median)
                {
                    if (medianExpression <= 0)
                        continue;

                    candidateGenes++;

                    // Check if gene is specific enough
                    if (_geneSpecificity.TryGetValue(gene, out double specificity) &&
                        specificity >= specificityThreshold)
                    {
                        passedSpecificity++;

                        // Optional: Also check that gene is expressed in a good fraction of cells
                        // This makes markers more robust
                        if (percent.TryGetValue(gene, out double percentExpressing) &&
                            percentExpressing >= _minPercentExpressing)
                        {
                            passedPercent++;
                            markers[cellType].Add(gene);
                        }
                        else if (!percent.ContainsKey(gene))
                        {
                            // If PercentExpressing not available, just use specificity
                            markers[cellType].Add(gene);
                        }
                    }
                }
            }

            return markers;
        }

        /// <summary>
        /// Predicts cell type without user-defined key markers
        /// </summary>
        public CellTypePredictionResult PredictCellType(Dictionary<string, double> proteinAbundances)
        {
            return PredictCellType(proteinAbundances, null, null);
        }

        /// <summary>
        /// Predicts cell type with optional user-defined key markers that influence scoring
        /// </summary>
        /// <param name="proteinAbundances">Protein abundances from proteomics data</param>
        /// <param name="userKeyMarkers">User-defined key markers per cell type (can be null)</param>
        /// <param name="excludedCellTypes">Cell types to exclude from classification (can be null)</param>
        /// <param name="priorWeights">User-defined prior weights per cell type (can be null). Auto-normalized to sum=1.</param>
        public CellTypePredictionResult PredictCellType(
            Dictionary<string, double> proteinAbundances, 
            Dictionary<string, HashSet<string>> userKeyMarkers,
            HashSet<string> excludedCellTypes = null,
            Dictionary<string, double> priorWeights = null)
        {
            if (proteinAbundances == null || proteinAbundances.Count == 0)
                return new CellTypePredictionResult();

            // Gene names are matched without regard to case, as in the reference columns above.
            proteinAbundances = GeneNameUtility.ToCellAbundances(proteinAbundances);

            // Calculate median abundance for determining "high" vs "low" abundance
            double medianAbundance = proteinAbundances.Values.OrderBy(x => x).ElementAt(proteinAbundances.Count / 2);

            // Get cell types to consider (exclude those in exclusion list)
            var cellTypesToConsider = _database.CellTypeProfiles.Keys
                .Where(ct => excludedCellTypes == null || !excludedCellTypes.Contains(ct))
                .ToList();

            if (cellTypesToConsider.Count == 0)
                return new CellTypePredictionResult();

            // 1. First Pass: Calculate Raw Metrics for considered cell types. A class whose correlation does not exist
            // (its medians over the cell's genes, or the cell's values, are all equal) is not scored: it is left out of the
            // result, as in the Profile method, and never wins. A cell no class can be scored for gets no call.
            var results = new Dictionary<string, CellTypeScore>();
            var detectedProteinList = proteinAbundances.Keys.ToList();
            foreach (var cellType in cellTypesToConsider)
            {
                var score = CalculateRawMetrics(proteinAbundances, cellType);
                if (!double.IsFinite(score.SpearmanCorrelation))
                    continue;
                score.MarkerCoverage = CalculateMarkerCoverage(detectedProteinList, cellType);
                results[cellType] = score;
            }
            if (results.Count == 0)
                return new CellTypePredictionResult();

            // 2. Calculate Key Marker Adjustments (populates MarkersFound/Missing on each score)
            foreach (var kvp in results)
            {
                double keyMarkerAdjustment = CalculateKeyMarkerAdjustment(
                    kvp.Key, proteinAbundances, userKeyMarkers, medianAbundance, kvp.Value);
                kvp.Value.KeyMarkerAdjustment = keyMarkerAdjustment;
            }

            // 3. Per-metric softmax probabilities
            // Temperature controls sensitivity: smaller T = more decisive, larger T = more uniform
            // Spearman (-1 to 1): T=0.1 means 0.1 difference → ~2.7x likelihood ratio
            // Specificity (unbounded): auto-scale T = median of values (floor 1.0)
            // Enrichment -log10(p) (0+): T=2.0 means 100x p-value diff → ~2.7x ratio  
            // Coverage (0 to 1): T=0.15 means 15% coverage diff → ~2.7x ratio
            var cellTypes = results.Keys.ToList();

            double tSpearman = TSpearman;
            double tEnrichment = TEnrichment;
            double tCoverage = TCoverage;

            var channels = ChannelProbabilities(
                cellTypes.Select(ct => results[ct].SpearmanCorrelation).ToList(),
                cellTypes.Select(ct => results[ct].SpecificityScore).ToList(),
                cellTypes.Select(ct => results[ct].MinusLog10PValue).ToList(),
                cellTypes.Select(ct => results[ct].MarkerCoverage).ToList());
            var pSpearman = new Dictionary<string, double>();
            var pSpecificity = new Dictionary<string, double>();
            var pEnrichment = new Dictionary<string, double>();
            var pCoverage = new Dictionary<string, double>();
            for (int i = 0; i < cellTypes.Count; i++)
            {
                pSpearman[cellTypes[i]] = channels[0][i];
                pSpecificity[cellTypes[i]] = channels[1][i];
                pEnrichment[cellTypes[i]] = channels[2][i];
                pCoverage[cellTypes[i]] = channels[3][i];
            }

            // 4. Average per-metric probabilities → base CompositeScore.
            //
            // IMPORTANT, and easy to misread: this is a RELATIVE SHARE across the cell types present in the loaded
            // reference, not a probability that the cell IS that type. The values are forced to sum to 1, so the
            // model can never answer "none of these" - a cell whose true type is absent from the reference still
            // receives a high score for whichever listed class it least disagrees with. How peaked the number is
            // depends entirely on the four temperatures above, which are fixed constants. Report it as a relative
            // score, and read the runner-up margin alongside it: a top share of 0.35 with a 0.02 margin is a very
            // different statement from 0.35 with a 0.20 margin.
            foreach (var ct in cellTypes)
            {
                results[ct].CompositeScore = (pSpearman[ct] + pSpecificity[ct] + pEnrichment[ct] + pCoverage[ct]) / 4.0;
            }

            // 5. Apply Key Marker and Prior adjustments as multiplicative boosts, then re-normalize
            // exp(adjustment) scales the probability: +0.3 → 1.35x boost, -0.3 → 0.74x penalty
            if (priorWeights != null && priorWeights.Count > 0)
            {
                double totalWeight = 0;
                var clampedWeights = new Dictionary<string, double>();
                foreach (var ct in cellTypes)
                {
                    double w = priorWeights.TryGetValue(ct, out double val) ? val : 1.0;
                    clampedWeights[ct] = Math.Max(w, 0.01);
                    totalWeight += clampedWeights[ct];
                }
                double uniform = 1.0 / cellTypes.Count;
                foreach (var ct in cellTypes)
                {
                    double normalized = clampedWeights[ct] / totalWeight;
                    results[ct].PriorAdjustment = Math.Log(normalized / uniform);
                }
            }

            double sumAdjusted = 0;
            foreach (var ct in cellTypes)
            {
                double adjustment = results[ct].KeyMarkerAdjustment + results[ct].PriorAdjustment;
                results[ct].CompositeScore *= Math.Exp(adjustment);
                sumAdjusted += results[ct].CompositeScore;
            }

            // Re-normalize so CompositeScores sum to 1 as relative assignment shares, not calibrated probabilities.
            if (sumAdjusted > 1e-15)
            {
                foreach (var ct in cellTypes)
                    results[ct].CompositeScore /= sumAdjusted;
            }

            // 6. Order by assignment share (highest first)
            var orderedResults = results
                .OrderByDescending(kvp => kvp.Value.CompositeScore)
                .ToDictionary(kvp => kvp.Key, kvp => kvp.Value);

            var topEntry = orderedResults.First();
            return new CellTypePredictionResult
            {
                Scores = orderedResults,
                TopCellType = topEntry.Key,
                TopScore = topEntry.Value,
                // The share of one class alone is always 1 and says nothing: such a call has no confidence.
                Confidence = results.Count < 2 ? double.NaN : topEntry.Value.CompositeScore
            };
        }

        /// <summary>
        /// The four per-metric probabilities over the classes, in the order Spearman, specificity, enrichment
        /// (<see cref="CellTypeScore.MinusLog10PValue"/>) and coverage: a softmax of each metric at its temperature, the
        /// specificity temperature taken from the median of the classes' values. The composite score is their mean.
        /// The lists hold one value per class, in the same class order.
        /// </summary>
        public static double[][] ChannelProbabilities(IReadOnlyList<double> spearman, IReadOnlyList<double> specificity,
            IReadOnlyList<double> minusLog10P, IReadOnlyList<double> coverage)
        {
            // Auto-scale specificity temperature to median of values (prevents extreme softmax with large scores)
            var specValues = specificity.OrderBy(v => v).ToList();
            double medianSpec = specValues[specValues.Count / 2];
            double tSpecificity = Math.Max(medianSpec * TSpecificityMedianFactor, TSpecificityFloor);

            return new[]
            {
                Softmax(spearman, TSpearman),
                Softmax(specificity, tSpecificity),
                Softmax(minusLog10P, TEnrichment),
                Softmax(coverage, TCoverage),
            };
        }

        /// <summary>P(ct) = exp(value_ct / T) / Σ exp(value_i / T); the largest value is subtracted first, for stability.</summary>
        private static double[] Softmax(IReadOnlyList<double> metric, double temperature)
        {
            var values = metric.Select(v => v / temperature).ToArray();

            // Subtract max for numerical stability
            double maxVal = values.Max();
            double sumExp = 0;
            for (int i = 0; i < values.Length; i++)
                sumExp += Math.Exp(values[i] - maxVal);

            var result = new double[values.Length];
            for (int i = 0; i < values.Length; i++)
                result[i] = Math.Exp(values[i] - maxVal) / sumExp;

            return result;
        }

        /// <summary>
        /// Calculates the score adjustment based on user-defined key markers
        /// </summary>
        /// <param name="cellType">The cell type being scored</param>
        /// <param name="proteinAbundances">Detected proteins and their abundances</param>
        /// <param name="userKeyMarkers">User-defined key markers per cell type</param>
        /// <param name="medianAbundance">Median abundance in the sample (threshold for high/low)</param>
        /// <param name="score">The CellTypeScore to populate with marker info</param>
        /// <returns>Score adjustment to add to composite score</returns>
        private double CalculateKeyMarkerAdjustment(
            string cellType,
            Dictionary<string, double> proteinAbundances,
            Dictionary<string, HashSet<string>> userKeyMarkers,
            double medianAbundance,
            CellTypeScore score = null)
        {
            // Initialize marker collections in the score
            if (score != null)
            {
                score.MarkersFound = new Dictionary<string, double>();
                score.MarkersMissing = new List<string>();
            }

            // No user-defined markers? No adjustment
            if (userKeyMarkers == null || !userKeyMarkers.ContainsKey(cellType))
                return 0.0;

            var markers = userKeyMarkers[cellType];
            if (markers.Count == 0)
                return 0.0;

            double totalAdjustment = 0.0;

            foreach (var marker in markers)
            {
                if (proteinAbundances.TryGetValue(marker, out double abundance))
                {
                    // Marker is PRESENT
                    score?.MarkersFound.Add(marker, abundance);
                    
                    if (abundance > medianAbundance)
                    {
                        // High abundance: +0.3
                        totalAdjustment += 0.3;
                    }
                    else
                    {
                        // Low abundance: +0.1
                        totalAdjustment += 0.1;
                    }
                }
                else
                {
                    // Marker is ABSENT: -0.1 penalty
                    score?.MarkersMissing.Add(marker);
                    totalAdjustment -= 0.1;
                }
            }

            return totalAdjustment;
        }

        /// <summary>
        /// Calculates the fraction of strict markers for a cell type that are detected in the sample.
        /// Returns 0 if no markers defined.
        /// </summary>
        private double CalculateMarkerCoverage(List<string> detectedProteins, string cellType)
        {
            if (!_cellTypeMarkers.ContainsKey(cellType) || _cellTypeMarkers[cellType].Count == 0)
                return 0;

            int totalMarkers = _cellTypeMarkers[cellType].Count;
            int detected = detectedProteins.Count(p => _cellTypeMarkers[cellType].Contains(p));

            return (double)detected / totalMarkers;
        }

        /// <summary>
        /// Calculates the raw statistical metrics without applying weighting or normalization.
        /// Normalization is handled in the batch context of PredictCellType.
        /// </summary>
        private CellTypeScore CalculateRawMetrics(Dictionary<string, double> proteinAbundances, string cellType)
        {
            if (!_medianByClass.TryGetValue(cellType, out var median))
            {
                return new CellTypeScore
                {
                    SpearmanCorrelation = 0,
                    SpecificityScore = 0,
                    HypergeometricPValue = 1.0,
                    CompositeScore = 0
                };
            }

            // 1. Spearman correlation
            double spearmanCorr = CalculateSpearmanCorrelation(proteinAbundances, median);

            // 2. Specificity-weighted score (Unbounded range)
            double specificityScore = CalculateSpecificityWeightedScore(proteinAbundances, median);

            // 3. Hypergeometric p-value, as -log10(p)
            double minusLog10P = CalculateEnrichment(proteinAbundances.Keys.ToList(), cellType);

            // Return raw values only. CompositeScore is left as 0 
            // because it requires the softmax context (all cell types) to be calculated correctly.
            return new CellTypeScore
            {
                SpearmanCorrelation = spearmanCorr,
                SpecificityScore = specificityScore,
                HypergeometricPValue = Math.Pow(10, -minusLog10P),
                MinusLog10PValue = minusLog10P,
                CompositeScore = 0
            };
        }

        /// <summary>
        /// Calculates Spearman rank correlation between proteomics and transcriptomics
        /// Uses cell type profile median expression values (NOT individual cells).
        /// 0 with fewer than 3 genes in common; NaN when either side has no spread, so that there is no correlation.
        /// </summary>
        private double CalculateSpearmanCorrelation(Dictionary<string, double> proteinAbundances, Dictionary<string, double> median)
        {
            // Find common genes between proteomics data and this cell type profile
            var commonProteins = proteinAbundances.Keys
                .Where(p => median.TryGetValue(p, out double m) && m > 0)
                .ToList();

            if (commonProteins.Count < 3)
                return 0;

            // Get the raw values (not ranks). The library will handle ranking.
            var proteomicsValues = commonProteins.Select(p => proteinAbundances[p]);
            var transcriptomicsValues = commonProteins.Select(p => median[p]);

            // Let the library do all the work: ranking and correlation. Values that are all equal give NaN, not an error.
            return Correlation.Spearman(proteomicsValues, transcriptomicsValues);
        }

        /// <summary>
        /// Calculates a specificity-weighted score that prioritizes cell-type-specific genes
        /// Genes that are more specific to this cell type contribute more to the score
        /// </summary>
        private double CalculateSpecificityWeightedScore(Dictionary<string, double> proteinAbundances, Dictionary<string, double> median)
        {
            double totalScore = 0;
            int matchCount = 0;

            foreach (var (protein, abundance) in proteinAbundances)
            {
                if (!median.TryGetValue(protein, out double medianExpression))
                    continue;

                if (medianExpression <= 0)
                    continue;

                if (!_geneSpecificity.ContainsKey(protein))
                    continue;

                double specificity = _geneSpecificity[protein];
                if (specificity <= 0)
                    continue;

                totalScore += specificity * Math.Log(medianExpression + 1) * Math.Log(abundance + 1);
                matchCount++;
            }

            if (matchCount == 0)
                return 0;

            return totalScore / Math.Sqrt(matchCount);
        }

        /// <summary>
        /// The marker enrichment of a cell for a class, as -log10 of the hypergeometric p-value (0: no enrichment).
        /// Tests: "Is the overlap between detected proteins and cell type markers statistically significant?"
        /// </summary>
        private double CalculateEnrichment(List<string> detectedProteins, string cellType)
        {
            if (!_cellTypeMarkers.ContainsKey(cellType))
                return 0.0;

            // N = total genes in universe (all genes across all cell types)
            int N = _geneSpecificity.Count;

            // K = number of markers for this cell type
            int K = _cellTypeMarkers[cellType].Count;

            // n = detected proteins THAT LIE IN THE UNIVERSE. The sample must be drawn from the population the
            // test is defined over: counting detected proteins absent from the reference inflates n, which
            // inflates E[X] = nK/N above what k can attain and pushes the right-tailed p toward 1 - silently
            // flattening this channel's softmax so it contributes a constant to the composite. Intersecting here
            // also makes n <= N true by construction.
            int n = detectedProteins.Count(p => _geneSpecificity.ContainsKey(p));

            // k = overlap (how many detected proteins are markers for this cell type); already a subset of the
            // universe, since markers are drawn from the reference profiles.
            int k = detectedProteins.Count(p => _cellTypeMarkers[cellType].Contains(p));

            return EnrichmentMinusLog10P(N, K, n, k);
        }

        /// <summary>
        /// -log10 of P(X >= k) for X ~ Hypergeometric(population N, successes K, draws n): the right-tailed p-value, summed
        /// over the tail itself. One minus the lower tail loses everything below about 1e-10 to rounding, which made a
        /// strong enrichment either p = 0 or a constant, whichever the rounding gave. Each term follows from its neighbour
        /// by their exact ratio, so no factorial is needed, and a sum stays relative to its own first term, so nothing
        /// overflows or vanishes however small p is. 0 ("no evidence of enrichment") for a degenerate test: a malformed or
        /// tiny reference must not stop a classification run.
        /// </summary>
        public static double EnrichmentMinusLog10P(int N, int K, int n, int k)
        {
            if (N <= 0 || K <= 0 || n <= 0 || K > N || n > N || k <= 0 || k > K || k > n)
                return 0.0;
            int lowest = (int)Math.Max(0L, (long)n + K - N), highest = Math.Min(K, n);
            if (k <= lowest)
                return 0.0;

            // P(X = i + 1) / P(X = i)
            double Ratio(int i) => (double)(K - i) * (n - i) / ((i + 1.0) * ((double)N - K - n + i + 1));

            // The term at i and every term above it, relative to the term at i; from the mode on they only fall.
            double Above(int i)
            {
                double term = 1.0, sum = 1.0;
                for (; i < highest && term > sum * 1e-18; i++)
                    sum += term *= Ratio(i);
                return sum;
            }

            // The terms below the mode, relative to the term at the mode, and those of them the tail holds (k and above).
            int mode = (int)Math.Clamp((long)((n + 1.0) * (K + 1.0) / (N + 2.0)), lowest, highest);
            double fromMode = Above(mode), below = 0.0, belowInTail = 0.0, down = 1.0;
            for (int i = mode; i > lowest && down > 1e-18; i--)
            {
                down /= Ratio(i - 1);
                below += down;
                if (i - 1 >= k) belowInTail += down;
            }
            double total = fromMode + below;
            if (k <= mode)
                return Math.Max(0.0, -Math.Log10((fromMode + belowInTail) / total));

            double lnTerm = 0.0;   // ln of the term at k over the term at the mode
            for (int i = mode; i < k; i++)
                lnTerm += Math.Log(Ratio(i));
            return Math.Max(0.0, -(lnTerm + Math.Log(Above(k)) - Math.Log(total)) / Math.Log(10));
        }
    }

    /// <summary>
    /// Result of cell type prediction containing scores for all cell types
    /// </summary>
    public class CellTypePredictionResult
    {
        /// <summary>
        /// The call of a cell no class claims: no marker class reaches its minimum, or the cell lies outside every class
        /// of the reference. Unlike a call below the confidence threshold, it is an outcome, not a close call.
        /// </summary>
        public const string Unassigned = "Unassigned";

        public Dictionary<string, CellTypeScore> Scores { get; set; } = new Dictionary<string, CellTypeScore>();
        public string TopCellType { get; set; }
        public CellTypeScore TopScore { get; set; }

        /// <summary>
        /// The fingerprint of what this call was made from (the run's values, the reference, the method and its
        /// settings; Services.ClassificationInputs), which tells whether a stored call was made from what the project
        /// holds now. Null for a call stored before calls carried one.
        /// </summary>
        public string InputFingerprint { get; set; }

        /// <summary>The parameters of the pass that made a stored call, as stored with it; null for a call made in this session, or stored without.</summary>
        public string Parameters { get; set; }

        /// <summary>When a stored call was made (UTC); null for a call made in this session.</summary>
        public DateTime? ClassifiedAt { get; set; }

        /// <summary>
        /// Why a pass would not make this stored call the same way now, as the end of "1 cell type call was made ..."
        /// (Services.StoredCallOrigin): another input, other settings, another method. Null when it would, or when nothing
        /// known says otherwise.
        /// </summary>
        public string MadeOtherwise { get; set; }

        /// <summary>
        /// The version of its method's calculation a stored call was made with (Services.ClassifierMethods.CalculationVersion),
        /// read from the parameters stored with it; 0 for a call made in this session, always by the current one.
        /// </summary>
        public int CalculationVersion { get; set; }

        /// <summary>Which classifier produced this result: the stored name of the method, or the marker panels' own. Gates
        /// method-specific display, so a method without specificity, hypergeometric p and coverage never renders those as
        /// fake zeros.</summary>
        public string ScorerMethod { get; set; } = "Standard";

        /// <summary>
        /// How sure the call is; higher is surer. Standard and QScore: the probability of the top cell type among the
        /// classes (0 to 1). Profile: the share of the reference's own cells of the class whose margin is smaller
        /// (<see cref="MarginPercentile"/>), or the raw decision margin when the reference has no such scale. Marker
        /// panels: the score of the winning panel (0 to 1).
        /// </summary>
        public double Confidence { get; set; }

        /// <summary>
        /// The Profile method's raw decision margin: the call's lead over the other leading class after its key markers
        /// (a difference of correlations). NaN for the other methods and for results stored before it was kept.
        /// </summary>
        public double DecisionMargin { get; set; } = double.NaN;

        /// <summary>
        /// The Profile method's line for each key marker of the pass: its outcome, where it sits in the cell and the two
        /// leading profiles, its share of the margin and its contribution to the decision. Null for the other methods
        /// and when no key marker was given.
        /// </summary>
        public IReadOnlyList<Services.MarkerTerm> MarkerTerms { get; set; }

        /// <summary>
        /// The Profile call's decision margin as a percentile (0 to 1) of the margins the call's own reference cells
        /// reach, when the reference was built from the project's runs; the confidence then holds the same value. NaN
        /// when there is no such scale (a reference given as profiles, another method, or a result stored before).
        /// </summary>
        public double MarginPercentile { get; set; } = double.NaN;

        /// <summary>
        /// Set on a shown copy only (<see cref="Services.ConfidenceThresholdView.Marked"/>): the cell is unlike its
        /// reference's own cells and is shown with its best class instead of Unassigned. Never stored: the stored result
        /// keeps the Unassigned label and the best class first in its scores.
        /// </summary>
        public bool NotInReference { get; set; }

        /// <summary>
        /// The rank of the cell's correlation with its best class among that class's reference cells: 1 plus the number of
        /// held-out correlations at or below it (<see cref="UnlikeReferenceOf"/> is their number plus 1). Set by the
        /// classification manager from the reference's own scale when it classifies or reloads a Profile result; 0 when
        /// not known. Never stored.
        /// </summary>
        public int UnlikeReferenceRank { get; set; }

        /// <summary>The number the rank is out of: the best class's held-out correlations plus 1; 0 when not known.</summary>
        public int UnlikeReferenceOf { get; set; }

        /// <summary>
        /// The genes of the marker panel this cell detects, when the reference is one (Services.MarkerPanel.Count). Set by
        /// the classification manager when it classifies or reloads; never stored.
        /// </summary>
        public int PanelGenes { get; set; }

        /// <summary>The genes of the marker panel; 0 when the reference is not one.</summary>
        public int PanelSize { get; set; }
    }

    /// <summary>
    /// Individual score components for a cell type prediction
    /// </summary>
    public class CellTypeScore
    {
        /// <summary>
        /// Spearman rank correlation between proteomics and transcriptomics profiles (-1 to +1)
        /// Higher = better rank agreement, negative = inverse correlation
        /// </summary>
        public double SpearmanCorrelation { get; set; }

        /// <summary>
        /// Specificity-weighted similarity score (0 to unbounded, typically 0-10)
        /// Higher = more specific marker genes match
        /// </summary>
        public double SpecificityScore { get; set; }

        /// <summary>
        /// Hypergeometric p-value for marker enrichment (0-1)
        /// Lower = more significant enrichment
        /// </summary>
        public double HypergeometricPValue { get; set; }

        /// <summary>
        /// The same enrichment as -log10 of the p-value (0 = none), the form that is scored and shown: below about 1e-308 the
        /// p-value itself is no number a double can hold. A result stored before this value was kept gives it from its
        /// p-value, where an exact 0 reads as 300.
        /// </summary>
        public double MinusLog10PValue
        {
            get => _minusLog10PValue ?? -Math.Log10(Math.Max(HypergeometricPValue, 1e-300));
            set => _minusLog10PValue = double.IsNaN(value) ? null : value;
        }
        private double? _minusLog10PValue;

        /// <summary>The p-value in scientific notation with three decimals, invariant, also below the smallest double.</summary>
        public string PValueText()
        {
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            if (_minusLog10PValue is not double x || x < 300)
                return HypergeometricPValue.ToString("E3", inv);
            int exponent = (int)Math.Ceiling(x);
            double mantissa = Math.Round(Math.Pow(10, exponent - x), 3);
            if (mantissa >= 10) { mantissa = 1; exponent--; }
            return mantissa.ToString("F3", inv) + "E-" + exponent.ToString("000", inv);
        }

        /// <summary>
        /// Adjustment from user-defined key markers (can be positive or negative)
        /// Positive = key markers present, Negative = key markers absent
        /// </summary>
        public double KeyMarkerAdjustment { get; set; }

        /// <summary>
        /// Adjustment from user-defined prior weights: ln(normalized_weight / uniform)
        /// Positive = cell type expected, Negative = cell type unexpected
        /// </summary>
        public double PriorAdjustment { get; set; }

        /// <summary>
        /// Fraction of strict cell-type markers detected in the sample (0 to 1)
        /// Higher = more expected markers found, stronger evidence for this cell type
        /// </summary>
        public double MarkerCoverage { get; set; }

        /// <summary>
        /// Softmax probability for this cell type (0–1, all cell types sum to 1)
        /// Higher = better overall match. Directly interpretable as classification probability.
        /// </summary>
        public double CompositeScore { get; set; }

        /// <summary>
        /// The classifier's own channel values for this cell type, in the classifier's order (QScore: profile
        /// correlation, signature rank, AUROC, detection log-likelihood), or null when the method has no channels.
        /// </summary>
        public double[] Channels { get; set; }

        /// <summary>
        /// Key markers that were found in this sample (with their abundance)
        /// </summary>
        public Dictionary<string, double> MarkersFound { get; set; } = new Dictionary<string, double>();

        /// <summary>
        /// Key markers that were NOT found in this sample
        /// </summary>
        public List<string> MarkersMissing { get; set; } = new List<string>();

        public override string ToString()
        {
            return $"Spearman: {SpearmanCorrelation:F3}, Specificity: {SpecificityScore:F3}, " +
                   $"P-value: {HypergeometricPValue:E2}, Coverage: {MarkerCoverage:F3}, " +
                   $"KeyMarker: {KeyMarkerAdjustment:+0.00;-0.00;0}, Prior: {PriorAdjustment:+0.00;-0.00;0}, Prob: {CompositeScore:P1}";
        }
    }
}