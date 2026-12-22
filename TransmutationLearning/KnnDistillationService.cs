using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using TransmutationLearning.Services;

namespace TransmutationLearning
{
    /// <summary>
    /// Hybrid kNN-based distillation service.
    /// Uses proteomic neighborhood (kNN) combined with user biological priors
    /// to refine cell type assignments in a data-driven way.
    ///
    /// Features:
    /// 1. Dual-Mode Similarity ("Dark Matter"): combines intensity-based cosine similarity
    ///    with detection pattern (Jaccard) similarity to leverage the "shared silence"
    ///    of missing values in single-cell proteomics.
    ///
    /// 2. Biological Gravity (PPI): warps the similarity space using protein-protein
    ///    interaction data from STRING database. Cells expressing interacting proteins
    ///    are pulled closer together, respecting the physical interactome.
    /// </summary>
    public class KnnDistillationService
    {
        /// <summary>The label of a cell whose neighbours support neither its own label nor another. It is not a cell type.</summary>
        public const string Unassigned = "Unassigned";

        /// <summary>
        /// Run kNN-based distillation on retained cells
        /// </summary>
        /// <param name="retainedCells">Cells that passed confidence filtering</param>
        /// <param name="proteinMatrix">Protein expression matrix: protein -> run -> intensity</param>
        /// <param name="expectedDistribution">User-defined expected cell type distribution (biological prior)</param>
        /// <param name="k">Number of nearest neighbors to consider</param>
        /// <param name="sensitivity">0-1, controls prior influence (0=pure kNN, 1=strong prior)</param>
        /// <param name="minConfidence">Minimum vote confidence to reclassify (e.g., 0.6 = 60%)</param>
        /// <param name="protectionRank">Protect cell types ranked this high or better from removal</param>
        /// <param name="proteinSubset">Optional subset of proteins to use for similarity computation</param>
        /// <param name="detectionPatternWeight">0-1, weight for detection pattern similarity (0=intensity only, 1=detection only)</param>
        /// <param name="ppiService">Optional PPI service for biological gravity</param>
        /// <param name="ppiWeight">0-1, weight for PPI boost (0=no PPI, higher=more biological gravity)</param>
        /// <returns>DistilledDataset with potentially updated labels</returns>
        public DistilledDataset RunKnnDistillation(
            List<CellClassification> retainedCells,
            Dictionary<string, Dictionary<string, double>> proteinMatrix,
            ExpectedDistribution expectedDistribution,
            int k = 10,
            double sensitivity = 0.5,
            double minConfidence = 0.6,
            int protectionRank = 2,
            HashSet<string> proteinSubset = null,
            double detectionPatternWeight = 0.3,
            PPIService ppiService = null,
            double ppiWeight = 0.0)
        {
            var result = new DistilledDataset
            {
                ExpectedDistribution = expectedDistribution,
                Sensitivity = sensitivity,
                DistillationApplied = true
            };

            // Step 1: Build feature matrix (cells x proteins)
            var (featureMatrix, runOrder, proteinOrder) = BuildFeatureMatrix(retainedCells, proteinMatrix, proteinSubset);

            // Step 2: Compute dual-mode similarity (Cosine + Jaccard + optional PPI)
            var similarityMatrix = ComputeDualModeSimilarity(featureMatrix, detectionPatternWeight, proteinOrder, ppiService, ppiWeight);

            // Step 3: Find k nearest neighbors for each cell
            var neighbors = FindKNearestNeighbors(similarityMatrix, k);

            // Step 4: Build run -> current label mapping
            var runToLabel = retainedCells.ToDictionary(c => c.Run, c => c.Labels);

            // Step 5: Compute prior weights from expected distribution
            var priorWeights = ComputePriorWeights(expectedDistribution);

            // Step 6: Process each cell with weighted voting
            // Note: every cell is judged by the ORIGINAL labels of its neighbors, so the order of the cells does not
            // matter. The rounds of the iterative distillation do the same: they differ in the proteins that decide who
            // is a neighbor, not in the labels that vote. Voting with the labels of the round before was measured on
            // GroundTruth2 with 10% and 25% of the labels made wrong (5 draws each): it left 89% and 80% of the cells
            // right, the original labels 98% and 85%, because the first errors confirm each other.
            for (int i = 0; i < retainedCells.Count; i++)
            {
                var cell = retainedCells[i];
                var cellNeighbors = neighbors[i];

                var record = EvaluateCellWithKnn(
                    cell,
                    cellNeighbors,
                    runOrder,
                    runToLabel,
                    priorWeights,
                    expectedDistribution,
                    sensitivity,
                    minConfidence,
                    protectionRank);

                result.ReclassificationHistory.Add(record);
                result.DistilledCells.Add(cell);
                result.DistilledLabels[cell.Run] = record.DistilledLabel;

            }

            return result;
        }

        /// <summary>
        /// Build feature matrix: rows = cells, columns = proteins
        /// Values are log2 intensities, NaN for missing
        /// </summary>
        private (double[,] matrix, List<string> runOrder, List<string> proteinOrder) BuildFeatureMatrix(
            List<CellClassification> cells,
            Dictionary<string, Dictionary<string, double>> proteinMatrix,
            HashSet<string> proteinSubset = null)
        {
            // Get ordered lists
            var runOrder = cells.Select(c => c.Run).ToList();

            // Use subset if provided, otherwise all proteins
            var proteinOrder = proteinSubset != null && proteinSubset.Count > 0
                ? proteinMatrix.Keys.Where(p => proteinSubset.Contains(p)).OrderBy(p => p).ToList()
                : proteinMatrix.Keys.OrderBy(p => p).ToList();

            int nCells = runOrder.Count;
            int nProteins = proteinOrder.Count;

            var matrix = new double[nCells, nProteins];

            // Fill matrix
            for (int i = 0; i < nCells; i++)
            {
                string run = runOrder[i];
                for (int j = 0; j < nProteins; j++)
                {
                    string protein = proteinOrder[j];
                    if (proteinMatrix[protein].TryGetValue(run, out double intensity) && intensity > 0)
                    {
                        matrix[i, j] = Math.Log2(intensity);
                    }
                    else
                    {
                        matrix[i, j] = double.NaN; // Missing value
                    }
                }
            }

            return (matrix, runOrder, proteinOrder);
        }

        /// <summary>
        /// Compute dual-mode similarity combining intensity-based cosine similarity
        /// with detection pattern (Jaccard) similarity, plus optional PPI boost.
        ///
        /// Formula: Similarity = α × Cosine(intensities) + (1-α) × Jaccard(detection)
        ///          Final = Similarity × (1 + β × PPIBoost)
        ///
        /// The "Dark Matter" insight: In SCP, missing values are rarely random - they indicate
        /// abundance below detection limit. Two cells sharing the same pattern of detected vs
        /// missing proteins ("shared silence") are likely the same cell type, even if they
        /// have few proteins in common for intensity comparison.
        ///
        /// The "Biological Gravity" insight: Proteins form physical complexes. Cells expressing
        /// interacting proteins should be considered more similar, warping the mathematical
        /// space to respect the physical interactome.
        /// </summary>
        /// <param name="featureMatrix">Cells x Proteins matrix (NaN = missing)</param>
        /// <param name="detectionWeight">Weight for detection pattern (1-α), 0 = pure cosine, 1 = pure Jaccard</param>
        /// <param name="proteinOrder">Ordered list of protein names (for PPI lookup)</param>
        /// <param name="ppiService">Optional PPI service for biological gravity</param>
        /// <param name="ppiWeight">Weight for PPI boost (0 = no PPI effect)</param>
        private double[,] ComputeDualModeSimilarity(double[,] featureMatrix, double detectionWeight,
            List<string> proteinOrder = null, PPIService ppiService = null, double ppiWeight = 0.0)
        {
            int nCells = featureMatrix.GetLength(0);
            int nProteins = featureMatrix.GetLength(1);

            // Precompute detection vectors (binary: detected or not)
            var detectionVectors = new bool[nCells, nProteins];
            var detectionCounts = new int[nCells];

            // Also build detected protein sets for PPI (if enabled)
            var detectedProteinSets = ppiService != null && ppiWeight > 0 && proteinOrder != null
                ? new HashSet<string>[nCells]
                : null;

            for (int i = 0; i < nCells; i++)
            {
                if (detectedProteinSets != null)
                    detectedProteinSets[i] = new HashSet<string>();

                for (int p = 0; p < nProteins; p++)
                {
                    bool detected = !double.IsNaN(featureMatrix[i, p]);
                    detectionVectors[i, p] = detected;
                    if (detected)
                    {
                        detectionCounts[i]++;
                        if (detectedProteinSets != null)
                            detectedProteinSets[i].Add(proteinOrder[p]);
                    }
                }
            }

            var similarity = new double[nCells, nCells];

            // Each pair of cells is computed once, by the row of its first cell, so the rows can run side by side.
            Parallel.For(0, nCells, i =>
            {
                similarity[i, i] = 1.0; // Self-similarity

                for (int j = i + 1; j < nCells; j++)
                {
                    // Mode A: Cosine similarity on shared intensities
                    double cosineSim = ComputeCosineSimilarity(featureMatrix, i, j, nProteins);

                    // Mode B: Jaccard similarity on detection patterns
                    double jaccardSim = ComputeJaccardSimilarity(detectionVectors, detectionCounts, i, j, nProteins);

                    // Dual-mode combination
                    // If cosine is unreliable (few shared proteins), lean more on Jaccard
                    double intensityWeight = 1.0 - detectionWeight;
                    double baseSim = intensityWeight * cosineSim + detectionWeight * jaccardSim;

                    // Apply PPI boost ("Biological Gravity")
                    // Formula: finalSim = baseSim × (1 + β × PPIBoost)
                    // PPIBoost rewards cells that co-express interacting proteins
                    double finalSim = baseSim;
                    if (ppiService != null && ppiWeight > 0 && detectedProteinSets != null)
                    {
                        double ppiBoost = ppiService.ComputePPIBoost(detectedProteinSets[i], detectedProteinSets[j]);
                        finalSim = baseSim * (1.0 + ppiWeight * ppiBoost);
                        // Clamp to [0, 1]
                        finalSim = Math.Min(1.0, finalSim);
                    }

                    similarity[i, j] = finalSim;
                    similarity[j, i] = finalSim;
                }
            });

            return similarity;
        }

        /// <summary>
        /// Compute cosine similarity between two cells using pairwise complete observations.
        /// Only uses proteins detected in BOTH cells.
        /// </summary>
        private double ComputeCosineSimilarity(double[,] featureMatrix, int i, int j, int nProteins)
        {
            double dotProduct = 0;
            double normI = 0;
            double normJ = 0;
            int sharedCount = 0;

            for (int p = 0; p < nProteins; p++)
            {
                double vi = featureMatrix[i, p];
                double vj = featureMatrix[j, p];

                // Only use proteins detected in BOTH cells (pairwise complete)
                if (!double.IsNaN(vi) && !double.IsNaN(vj))
                {
                    dotProduct += vi * vj;
                    normI += vi * vi;
                    normJ += vj * vj;
                    sharedCount++;
                }
            }

            if (sharedCount < 15 || normI == 0 || normJ == 0)
            {
                // Too few shared proteins or zero vector
                // Return 0 but this will be compensated by Jaccard in dual-mode
                return 0;
            }

            double sim = dotProduct / (Math.Sqrt(normI) * Math.Sqrt(normJ));
            return Math.Max(0, sim); // Clamp to [0, 1]
        }

        /// <summary>
        /// Compute Jaccard similarity on binary detection patterns.
        ///
        /// Jaccard(A, B) = |A ∩ B| / |A ∪ B|
        ///
        /// This measures the overlap of "protein fingerprints" - which proteins are
        /// detected vs missing. Two cells with identical detection patterns have
        /// Jaccard = 1, even if their intensities differ.
        /// </summary>
        private double ComputeJaccardSimilarity(bool[,] detectionVectors, int[] detectionCounts, int i, int j, int nProteins)
        {
            int intersection = 0; // Both detected
            int unionDetected = 0; // Either detected

            for (int p = 0; p < nProteins; p++)
            {
                bool di = detectionVectors[i, p];
                bool dj = detectionVectors[j, p];

                if (di && dj)
                    intersection++;
                if (di || dj)
                    unionDetected++;
            }

            // Standard Jaccard on detected proteins
            if (unionDetected == 0)
                return 0;

            double jaccardDetected = (double)intersection / unionDetected;

            // Bonus: "Shared silence" - both cells missing the same proteins
            // This is the "Dark Matter" signal
            int bothMissing = 0;
            int eitherMissing = 0;

            for (int p = 0; p < nProteins; p++)
            {
                bool mi = !detectionVectors[i, p]; // missing in i
                bool mj = !detectionVectors[j, p]; // missing in j

                if (mi && mj)
                    bothMissing++;
                if (mi || mj)
                    eitherMissing++;
            }

            double jaccardMissing = eitherMissing > 0 ? (double)bothMissing / eitherMissing : 0;

            // Combine detected and missing pattern similarity
            // Weight by how sparse the data is - sparser data benefits more from missing pattern
            double sparsity = 1.0 - (detectionCounts[i] + detectionCounts[j]) / (2.0 * nProteins);

            // CAP missingness contribution to prevent batch/depth artifacts from dominating
            // Problem: Two low-depth cells can appear similar just because they're both missing
            // the same proteins (technical artifact, not biology). This creates neighborhoods
            // that cluster by depth rather than cell identity.
            // 
            // Old behavior: At sparsity=0.8, missingness got 40% weight (sparsity * 0.5)
            // New behavior: Cap missingness weight at 15% regardless of sparsity
            // 
            // This preserves the "shared silence" signal for genuinely informative patterns
            // while preventing technical artifacts from dominating the similarity metric.
            const double maxMissingnessWeight = 0.15;
            double missingnessWeight = Math.Min(maxMissingnessWeight, sparsity * 0.5);
            double combinedJaccard = (1.0 - missingnessWeight) * jaccardDetected + missingnessWeight * jaccardMissing;

            return combinedJaccard;
        }

        /// <summary>
        /// Find k nearest neighbors for each cell based on similarity matrix.
        /// Only includes neighbors with similarity above threshold to prevent noise-driven votes.
        /// Returns both neighbor indices and their similarities for quality-weighted voting.
        /// </summary>
        private List<(int index, double similarity)>[] FindKNearestNeighbors(double[,] similarityMatrix, int k)
        {
            int nCells = similarityMatrix.GetLength(0);
            var neighbors = new List<(int index, double similarity)>[nCells];

            // Minimum similarity threshold to be considered a valid neighbor
            // Problem: Taking k neighbors regardless of similarity can manufacture votes from noise
            // when cosine is gated out (few shared proteins) and Jaccard doesn't separate well.
            // Solution: Only include neighbors with meaningful similarity (> 0.1)
            // If fewer than minNeighbors pass, return empty list → cell keeps original label
            const double minSimilarity = 0.10;
            const int minNeighbors = 3;

            for (int i = 0; i < nCells; i++)
            {
                // Get similarities to all other cells, filtered by minimum threshold
                var similarities = new List<(int index, double sim)>();
                for (int j = 0; j < nCells; j++)
                {
                    if (i != j)
                    {
                        double sim = similarityMatrix[i, j];
                        if (sim >= minSimilarity)
                        {
                            similarities.Add((j, sim));
                        }
                    }
                }

                // Sort by similarity descending and take top k
                var topK = similarities
                    .OrderByDescending(x => x.sim)
                    .Take(k)
                    .ToList();

                // If too few meaningful neighbors, return empty list
                // This cell will keep its original label (handled by EvaluateCellWithKnn)
                if (topK.Count < minNeighbors)
                {
                    neighbors[i] = new List<(int index, double similarity)>();
                }
                else
                {
                    neighbors[i] = topK.Select(x => (x.index, x.sim)).ToList();
                }
            }

            return neighbors;
        }

        /// <summary>
        /// Compute prior weights from expected distribution
        /// Uses explicit proportions if set, otherwise falls back to exponential decay
        /// </summary>
        private Dictionary<string, double> ComputePriorWeights(ExpectedDistribution expectedDistribution)
        {
            // Use explicit proportions if provided
            if (expectedDistribution.Proportions != null && expectedDistribution.Proportions.Count > 0)
            {
                return new Dictionary<string, double>(expectedDistribution.Proportions);
            }

            // Fall back to exponential decay calculation
            return expectedDistribution.ToProportions(decayFactor: 0.6);
        }

        /// <summary>
        /// Evaluate a single cell using kNN weighted voting.
        /// Uses similarity-weighted voting and scales priors by neighborhood quality.
        /// </summary>
        private ReclassificationRecord EvaluateCellWithKnn(
            CellClassification cell,
            List<(int index, double similarity)> neighborData,
            List<string> runOrder,
            Dictionary<string, string> runToLabel,
            Dictionary<string, double> priorWeights,
            ExpectedDistribution expectedDistribution,
            double sensitivity,
            double minConfidence,
            int protectionRank)
        {
            var record = new ReclassificationRecord
            {
                Run = cell.Run,
                OriginalLabel = cell.Labels,
                DistilledLabel = cell.Labels, // Default: keep original
                OriginalScore = cell.MaxScore,
                DistilledScore = cell.MaxScore,
                OriginalDelta = cell.DeltaNext,
                Reason = "Kept original"
            };

            // Protection check: if original label is in top-N expected, don't remove it
            int originalRank = expectedDistribution.GetRank(cell.Labels);
            bool isProtected = protectionRank > 0 && originalRank <= protectionRank;

            // No neighbors → keep original
            if (neighborData.Count == 0)
            {
                record.Reason = "No neighbor votes";
                return record;
            }

            // Compute neighborhood quality (mean similarity)
            // High quality (0.7+) → neighbors are reliable → trust the data
            // Low quality (0.2-0.4) → neighbors are weak → apply more prior regularization
            double neighborhoodQuality = neighborData.Average(n => n.similarity);

            // Count neighbor votes weighted by similarity
            // More similar neighbors have more influence on the vote
            var votes = new Dictionary<string, double>();
            foreach (var (neighborIdx, similarity) in neighborData)
            {
                string neighborRun = runOrder[neighborIdx];
                string neighborLabel = runToLabel[neighborRun];

                if (!votes.ContainsKey(neighborLabel))
                    votes[neighborLabel] = 0;
                
                // Similarity-weighted voting: closer neighbors count more
                votes[neighborLabel] += similarity;
            }

            if (votes.Count == 0)
            {
                record.Reason = "No neighbor votes";
                return record;
            }

            // Apply prior weighting with virtual votes, SCALED BY NEIGHBORHOOD QUALITY
            // 
            // Old behavior: priors applied uniformly regardless of neighborhood strength
            //   → could force distribution even when data was clear
            // 
            // New behavior: priors scale inversely with neighborhood quality
            //   → strong neighborhoods (high similarity) → trust data, reduce prior
            //   → weak neighborhoods (low similarity) → apply more prior regularization
            // 
            // Formula: effectiveSensitivity = sensitivity * (1 - neighborhoodQuality)
            //   At quality=0.8, sensitivity=1.0 → effectiveSensitivity = 0.2 (prior mostly ignored)
            //   At quality=0.2, sensitivity=1.0 → effectiveSensitivity = 0.8 (prior dominates)
            double effectiveSensitivity = sensitivity * (1.0 - neighborhoodQuality);

            var weightedVotes = new Dictionary<string, double>();
            double maxPrior = priorWeights.Values.Max();
            double totalNeighborWeight = neighborData.Sum(n => n.similarity);

            // Add virtual votes for ALL expected types based on effective sensitivity
            foreach (var kvp in priorWeights)
            {
                string label = kvp.Key;
                double priorScore = kvp.Value / maxPrior; // 0 to 1

                // Virtual votes scaled by effective sensitivity and total neighbor weight
                double virtualVotes = effectiveSensitivity * priorScore * totalNeighborWeight;
                weightedVotes[label] = virtualVotes;
            }

            // Add actual neighbor votes (similarity-weighted)
            foreach (var kvp in votes)
            {
                string label = kvp.Key;
                double actualVotes = kvp.Value;

                if (!weightedVotes.ContainsKey(label))
                    weightedVotes[label] = 0;

                // Actual votes weighted by (1 - effectiveSensitivity/2) 
                double actualWeight = 1.0 - (0.5 * effectiveSensitivity);
                weightedVotes[label] += actualVotes * actualWeight;
            }

            // Find winning label and runner-up
            var sortedVotes = weightedVotes.OrderByDescending(kvp => kvp.Value).ToList();
            string winnerLabel = sortedVotes[0].Key;
            double winnerVotes = sortedVotes[0].Value;
            double runnerUpVotes = sortedVotes.Count > 1 ? sortedVotes[1].Value : 0;

            // Calculate confidence as winner's margin over runner-up
            double confidence = (winnerVotes + runnerUpVotes) > 0
                ? winnerVotes / (winnerVotes + runnerUpVotes)
                : 0.5;

            // Record vote details
            double rawWinnerVotes = votes.TryGetValue(winnerLabel, out var rv) ? rv : 0;
            record.ScoreGap = confidence;

            // Decision logic
            if (winnerLabel == cell.Labels)
            {
                // Neighbors agree with original - keep it
                record.Reason = $"Neighbors confirm (sim={rawWinnerVotes:F2}, qual={neighborhoodQuality:F2}, conf={confidence:F2})";
                return record;
            }

            // Neighbors suggest a different label
            if (isProtected)
            {
                // Original is protected - don't remove it
                record.Reason = $"Protected (rank {originalRank} ≤ {protectionRank}), neighbors suggest {winnerLabel}";
                return record;
            }

            if (confidence < minConfidence)
            {
                // Not confident enough to reclassify
                // But check if neighbors also don't support the original label
                double totalVotes = votes.Values.Sum();
                double originalSupport = votes.TryGetValue(cell.Labels, out var origVotes)
                    ? origVotes / totalVotes
                    : 0;

                if (originalSupport < 0.2)
                {
                    // Neighbors don't support original label either - mark as Unassigned
                    record.DistilledLabel = Unassigned;
                    record.Reason = $"Ambiguous: Low confidence in both kNN suggestion ({winnerLabel}, conf={confidence:F2}) and original (support={originalSupport:P0})";
                    return record;
                }

                // Keep original - neighbors are ambivalent but not hostile to it
                record.Reason = $"Low confidence ({confidence:F2} < {minConfidence:F2}), neighbors suggest {winnerLabel}, keeping original (support={originalSupport:P0})";
                return record;
            }

            // Reclassify
            record.DistilledLabel = winnerLabel;
            record.DistilledScore = confidence;
            record.Reason = $"kNN vote: {winnerLabel} (sim={rawWinnerVotes:F2}, qual={neighborhoodQuality:F2}, conf={confidence:F2})";

            return record;
        }

        /// <summary>
        /// Preview kNN distillation without applying (for UI feedback)
        /// </summary>
        public (int wouldReclassify, Dictionary<string, int> newDistribution) PreviewKnnDistillation(
            List<CellClassification> retainedCells,
            Dictionary<string, Dictionary<string, double>> proteinMatrix,
            ExpectedDistribution expectedDistribution,
            int k = 10,
            double sensitivity = 0.5,
            double minConfidence = 0.6,
            int protectionRank = 2,
            HashSet<string> proteinSubset = null,
            double detectionPatternWeight = 0.3,
            PPIService ppiService = null,
            double ppiWeight = 0.0)
        {
            var result = RunKnnDistillation(
                retainedCells,
                proteinMatrix,
                expectedDistribution,
                k,
                sensitivity,
                minConfidence,
                protectionRank,
                proteinSubset,
                detectionPatternWeight,
                ppiService,
                ppiWeight);

            return (result.ReclassifiedCount, result.GetDistilledDistribution());
        }
    }
}
