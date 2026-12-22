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
    /// 1. Two similarities in one: how the intensities of two cells go up and down together from protein to protein
    ///    (correlation), and how far they detect the same proteins (Jaccard), because in single-cell proteomics a missing
    ///    value is often a protein below the detection limit. The result is put on the scale of the data at hand: 0 is as
    ///    alike as two cells taken at random, 1 is identical.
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
        /// <param name="sensitivity">0-1, controls prior influence (0=neighbors only, 1=the prior counts fully where the neighbors are no more alike than any two cells)</param>
        /// <param name="minConfidence">Minimum vote confidence to reclassify (e.g., 0.6 = 60%)</param>
        /// <param name="protectionRank">Protect cell types ranked this high or better from removal</param>
        /// <param name="proteinSubset">Optional subset of proteins to use for similarity computation</param>
        /// <param name="detectionPatternWeight">0-1, weight for detection pattern similarity (0=intensity only, 1=detection only)</param>
        /// <param name="ppiService">Optional PPI service for biological gravity</param>
        /// <param name="ppiWeight">0-1, weight for PPI boost (0=no PPI, higher=more biological gravity)</param>
        /// <param name="currentLabels">The labels of the round before, which vote in this one; without them the original labels vote</param>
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
            double ppiWeight = 0.0,
            IReadOnlyDictionary<string, string> currentLabels = null)
        {
            var result = new DistilledDataset
            {
                ExpectedDistribution = expectedDistribution,
                Sensitivity = sensitivity,
                DistillationApplied = true
            };

            // Step 1: Build feature matrix (cells x proteins)
            var (featureMatrix, runOrder, proteinOrder) = BuildFeatureMatrix(retainedCells, proteinMatrix, proteinSubset);

            // Step 2: Compute the similarity of every two cells (correlation + Jaccard + optional PPI)
            var similarityMatrix = ComputeDualModeSimilarity(featureMatrix, detectionPatternWeight, proteinOrder, ppiService, ppiWeight);

            // Step 3: Find k nearest neighbors for each cell
            var neighbors = FindKNearestNeighbors(similarityMatrix, k);

            // Step 4: The label each cell has now and votes with: the one of the round before, or its original label at the
            // start and where that round left none
            var runToLabel = retainedCells.ToDictionary(c => c.Run, c =>
                currentLabels != null && currentLabels[c.Run] != Unassigned ? currentLabels[c.Run] : c.Labels);

            // Step 5: Compute prior weights from expected distribution
            var priorWeights = ComputePriorWeights(expectedDistribution);

            // Step 6: Process each cell with weighted voting
            // All cells are judged by the labels at the start of the round, so the order of the cells does not matter.
            // From round to round the labels are passed on (see IterativeDistillationService).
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
        /// Values are log2 intensities relative to the protein's own mean over these cells, NaN for missing. Raw log2
        /// intensities differ far more from protein to protein than from cell to cell, so on them any two cells look alike.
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

            for (int j = 0; j < nProteins; j++)
            {
                double sum = 0;
                int detected = 0;
                for (int i = 0; i < nCells; i++)
                {
                    if (double.IsNaN(matrix[i, j])) continue;
                    sum += matrix[i, j];
                    detected++;
                }
                for (int i = 0; i < nCells; i++)
                    matrix[i, j] -= sum / Math.Max(1, detected);
            }

            return (matrix, runOrder, proteinOrder);
        }

        /// <summary>
        /// Compute the similarity of every two cells: the correlation of their intensities and the overlap of their detected
        /// proteins (Jaccard), weighted, plus the optional PPI boost, on the scale of these cells (see <see cref="RelateToAverage"/>).
        /// </summary>
        /// <param name="featureMatrix">Cells x Proteins matrix (NaN = missing)</param>
        /// <param name="detectionWeight">Weight of the detected proteins, 0 = intensities only, 1 = detection only</param>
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
                    // Correlation over the proteins both cells detect
                    double correlation = ComputeCorrelation(featureMatrix, i, j, nProteins);

                    // Jaccard similarity on detection patterns
                    double jaccardSim = ComputeJaccardSimilarity(detectionVectors, detectionCounts, i, j, nProteins);

                    double intensityWeight = 1.0 - detectionWeight;
                    double baseSim = intensityWeight * correlation + detectionWeight * jaccardSim;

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

            RelateToAverage(similarity);
            return similarity;
        }

        /// <summary>
        /// Puts the similarities on the scale of these cells: 0 is the average of all pairs, 1 is identical. What counts as a
        /// close neighbor then does not depend on how many proteins the data have or how alike all their cells are.
        /// </summary>
        private static void RelateToAverage(double[,] similarity)
        {
            int cells = similarity.GetLength(0);
            double sum = 0;
            for (int i = 0; i < cells; i++)
                for (int j = i + 1; j < cells; j++)
                    sum += similarity[i, j];
            double average = sum / Math.Max(1, cells * (cells - 1.0) / 2);
            if (average >= 1)
                return;
            for (int i = 0; i < cells; i++)
                for (int j = 0; j < cells; j++)
                    similarity[i, j] = (similarity[i, j] - average) / (1 - average);
        }

        /// <summary>
        /// Pearson correlation of two cells over the proteins that both detect, so a cell with more material than another is
        /// not less like it for that. 0, which is neutral, when they share fewer than 15.
        /// </summary>
        private static double ComputeCorrelation(double[,] values, int i, int j, int nProteins)
        {
            double sumI = 0, sumJ = 0, squaresI = 0, squaresJ = 0, products = 0;
            int shared = 0;
            for (int p = 0; p < nProteins; p++)
            {
                double vi = values[i, p], vj = values[j, p];
                if (double.IsNaN(vi) || double.IsNaN(vj))
                    continue;
                shared++;
                sumI += vi;
                sumJ += vj;
                squaresI += vi * vi;
                squaresJ += vj * vj;
                products += vi * vj;
            }
            if (shared < 15)
                return 0;

            double varianceI = squaresI - sumI * sumI / shared, varianceJ = squaresJ - sumJ * sumJ / shared;
            return varianceI <= 0 || varianceJ <= 0 ? 0 : (products - sumI * sumJ / shared) / Math.Sqrt(varianceI * varianceJ);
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
            // Both below the detection limit: a hint, not a proof, that they are alike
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
            // Taking k neighbors however far they are would make votes out of noise, so a neighbor must be at least a
            // tenth of the way from the average pair of cells to identical ones.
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
            string current = runToLabel[cell.Run];
            var record = new ReclassificationRecord
            {
                Run = cell.Run,
                OriginalLabel = cell.Labels,
                DistilledLabel = current, // Default: keep the label it has
                OriginalScore = cell.MaxScore,
                DistilledScore = cell.MaxScore,
                OriginalDelta = cell.DeltaNext,
                Reason = "Label kept"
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
            // 0 means no closer than any two cells, 1 identical. Close neighbors speak for themselves; the weaker they
            // are, the more the prior counts.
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

            // The prior adds virtual votes to every expected type, fewer the closer the neighbors are:
            //   at quality 0.6 and influence 1.0 they are 0.4 of the neighbors' own weight, at quality 0.2 they are 0.8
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
            if (winnerLabel == current)
            {
                // Neighbors agree with the label - keep it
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
                // But check if neighbors also don't support the label it has
                double totalVotes = votes.Values.Sum();
                double originalSupport = votes.TryGetValue(current, out var origVotes)
                    ? origVotes / totalVotes
                    : 0;

                if (originalSupport < 0.2)
                {
                    // Neighbors don't support original label either - mark as Unassigned
                    record.DistilledLabel = Unassigned;
                    record.Reason = $"Ambiguous: Low confidence in both kNN suggestion ({winnerLabel}, conf={confidence:F2}) and its label (support={originalSupport:P0})";
                    return record;
                }

                // Keep the label - neighbors are ambivalent but not hostile to it
                record.Reason = $"Low confidence ({confidence:F2} < {minConfidence:F2}), neighbors suggest {winnerLabel}, keeping {current} (support={originalSupport:P0})";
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
