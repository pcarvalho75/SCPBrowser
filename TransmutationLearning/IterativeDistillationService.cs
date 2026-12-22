using System;
using System.Collections.Generic;
using System.Linq;
using TransmutationLearning.Services;

namespace TransmutationLearning
{
    #region Data Structures

    /// <summary>
    /// Progress reporting for UI updates during iterative distillation
    /// </summary>
    public class IterationProgress
    {
        public int Current { get; set; }
        public int Total { get; set; }
        public string Status { get; set; }
        public double Percent => Total > 0 ? (Current * 100.0 / Total) : 0;
    }

    /// <summary>
    /// Summary of a single iteration
    /// </summary>
    public class IterationSummary
    {
        public int Iteration { get; set; }
        public int ProteinsUsed { get; set; }
        public int MarkersSelected { get; set; }
        public int LabelsChanged { get; set; }
        public double ChangePercent { get; set; }
        public double CVAccuracy { get; set; }  // Share of held-out cells that this round's labels lead back to their original label
        public string Notes { get; set; }
    }

    /// <summary>
    /// Settings for iterative distillation
    /// </summary>
    public class IterativeDistillationSettings
    {
        // Pre-filter (Iteration 0)
        public double MinDetectionRate { get; set; } = 0.30;
        public double VariancePercentile { get; set; } = 0.50;  // Top 50%

        // Auto marker selection
        public double MarkerPValue { get; set; } = 0.01;
        public double MarkerMinDelta { get; set; } = 0.50;
        public double MarkerMinDetection { get; set; } = 0.30;
        public int MinMarkersRequired { get; set; } = 20;

        // Convergence
        public double ConvergenceThreshold { get; set; } = 0.02;  // <2% change
        public int MaxIterations { get; set; } = 5;

        // Cross-validation early stopping
        public bool UseCVEarlyStopping { get; set; } = true;  // Stop if CV accuracy drops
        public int CVFolds { get; set; } = 5;
        public double MinCVAccuracyDrop { get; set; } = 0.05;  // Stop if CV drops by >5% from previous

        // kNN parameters (from UI)
        public int K { get; set; } = 10;
        public double MinConfidence { get; set; } = 0.60;
        public double PriorInfluence { get; set; } = 0.50;
        public int ProtectionRank { get; set; } = 2;

        // Dual-mode similarity: "Dark Matter" metric
        // Weight for detection pattern (Jaccard) vs intensity (Cosine)
        // 0 = pure intensity, 1 = pure detection pattern, 0.3 = recommended default
        public double DetectionPatternWeight { get; set; } = 0.30;

        // Biological Gravity: PPI-informed similarity
        // PPIService instance (null = disabled)
        public PPIService PPIService { get; set; } = null;
        // Weight for PPI boost (0 = no effect, higher = more biological gravity)
        public double PPIWeight { get; set; } = 0.0;

        // Redundancy filter: removes correlated markers (GSFA-lite)
        // Greedy forward selection keeps markers with correlation below threshold
        public bool UseRedundancyFilter { get; set; } = true;
        public double MaxMarkerCorrelation { get; set; } = 0.70;
    }

    /// <summary>
    /// Complete result of iterative distillation
    /// </summary>
    public class IterativeDistillationResult
    {
        public bool Converged { get; set; }
        public int IterationsRun { get; set; }
        public List<IterationSummary> History { get; set; } = new List<IterationSummary>();
        public DistilledDataset FinalLabels { get; set; }
        public List<ProteinStatistics> AutoSelectedMarkers => FinalLabels?.AutoSelectedMarkers ?? new List<ProteinStatistics>();
        public IterativeDistillationSettings SettingsUsed { get; set; }

        // Summary helpers
        public int TotalCells => FinalLabels?.TotalCells ?? 0;
        public int TotalReclassified => FinalLabels?.ReclassifiedCount ?? 0;
        public int FinalMarkerCount => AutoSelectedMarkers?.Count ?? 0;
    }

    #endregion

    /// <summary>
    /// Service for iterative smart distillation.
    /// Each round chooses markers with the labels of the round before, finds the neighbors of every cell again on those
    /// markers, and lets their original labels vote.
    /// </summary>
    public class IterativeDistillationService
    {
        private readonly KnnDistillationService _knnService = new KnnDistillationService();
        private readonly FeatureSelectionService _featureService = new FeatureSelectionService();
        private readonly ValidationService _validationService = new ValidationService();

        /// <summary>
        /// Run iterative distillation with automatic marker selection
        /// </summary>
        /// <param name="retainedCells">Cells that passed confidence filtering</param>
        /// <param name="proteinMatrix">Protein expression matrix</param>
        /// <param name="expectedDistribution">User-defined expected cell type distribution</param>
        /// <param name="settings">Iterative distillation settings</param>
        /// <param name="progress">Optional progress reporter for UI updates</param>
        /// <returns>Complete iterative distillation result</returns>
        public IterativeDistillationResult RunIterativeDistillation(
            List<CellClassification> retainedCells,
            Dictionary<string, Dictionary<string, double>> proteinMatrix,
            ExpectedDistribution expectedDistribution,
            IterativeDistillationSettings settings,
            IProgress<IterationProgress> progress = null)
        {
            var result = new IterativeDistillationResult
            {
                SettingsUsed = settings
            };

            // Validate inputs
            if (retainedCells == null || retainedCells.Count == 0)
            {
                result.History.Add(new IterationSummary
                {
                    Iteration = 0,
                    Notes = "Error: No retained cells provided"
                });
                return result;
            }

            if (proteinMatrix == null || proteinMatrix.Count == 0)
            {
                result.History.Add(new IterationSummary
                {
                    Iteration = 0,
                    Notes = "Error: No protein matrix provided"
                });
                return result;
            }

            // ═══════════════════════════════════════════════════════════════
            // ITERATION 0: Bootstrap with pre-filtered proteins
            // ═══════════════════════════════════════════════════════════════
            progress?.Report(new IterationProgress
            {
                Current = 0,
                Total = settings.MaxIterations + 1,
                Status = "Pre-filtering proteins..."
            });

            var bootstrapProteins = PreFilterProteins(retainedCells, proteinMatrix, settings);

            progress?.Report(new IterationProgress
            {
                Current = 0,
                Total = settings.MaxIterations + 1,
                Status = $"Running bootstrap kNN with {bootstrapProteins.Count} proteins..."
            });

            var currentLabels = _knnService.RunKnnDistillation(
                retainedCells,
                proteinMatrix,
                expectedDistribution,
                settings.K,
                settings.PriorInfluence,
                settings.MinConfidence,
                settings.ProtectionRank,
                bootstrapProteins,
                settings.DetectionPatternWeight,
                settings.PPIService,
                settings.PPIWeight);

            result.History.Add(new IterationSummary
            {
                Iteration = 0,
                ProteinsUsed = bootstrapProteins.Count,
                MarkersSelected = 0,
                LabelsChanged = currentLabels.ReclassifiedCount,
                ChangePercent = currentLabels.ReclassificationPercent,
                Notes = "Bootstrap iteration"
            });

            // ═══════════════════════════════════════════════════════════════
            // ITERATIONS 1-N: Refine with auto-selected markers
            // The labels of each round choose the markers of the next. The original labels vote in every round
            // (see KnnDistillationService).
            // ═══════════════════════════════════════════════════════════════
            double previousCVAccuracy = 0;

            for (int iter = 1; iter <= settings.MaxIterations; iter++)
            {
                progress?.Report(new IterationProgress
                {
                    Current = iter,
                    Total = settings.MaxIterations + 1,
                    Status = $"Iteration {iter}: Selecting markers..."
                });

                // Auto-select markers based on current labels
                var (markers, selectionNotes) = AutoSelectMarkers(
                    retainedCells,
                    proteinMatrix,
                    currentLabels,
                    settings);

                if (markers.Count < settings.MinMarkersRequired)
                {
                    // The round before stands, with its own markers; the first round has only these few.
                    if (iter == 1)
                        currentLabels.AutoSelectedMarkers = markers;
                    result.History.Add(new IterationSummary
                    {
                        Iteration = iter,
                        ProteinsUsed = 0,
                        MarkersSelected = markers.Count,
                        Notes = $"Stopped: Only {markers.Count} markers (min {settings.MinMarkersRequired})"
                    });
                    break;
                }

                // Build protein subset from selected markers
                var markerProteins = new HashSet<string>(markers.Select(m => m.ProteinName));

                progress?.Report(new IterationProgress
                {
                    Current = iter,
                    Total = settings.MaxIterations + 1,
                    Status = $"Iteration {iter}: Running kNN with {markerProteins.Count} markers..."
                });

                // Re-run distillation with marker subset
                var newLabels = _knnService.RunKnnDistillation(
                    retainedCells,
                    proteinMatrix,
                    expectedDistribution,
                    settings.K,
                    settings.PriorInfluence,
                    settings.MinConfidence,
                    settings.ProtectionRank,
                    markerProteins,
                    settings.DetectionPatternWeight,
                    settings.PPIService,
                    settings.PPIWeight);
                newLabels.AutoSelectedMarkers = markers;

                // Check convergence
                int changed = CountLabelChanges(currentLabels.DistilledLabels, newLabels.DistilledLabels);
                double changePercent = (double)changed / retainedCells.Count;

                // Check whether the new labels still lead back to the original ones: the markers are chosen again from the
                // new labels of four fifths of the cells, and the rest are classified. The labels themselves were voted
                // with all cells, so this number compares rounds; it is not the accuracy of the panel.
                double cvAccuracy = 0;
                bool cvDropped = false;

                if (settings.UseCVEarlyStopping && markers.Count >= 10)
                {
                    progress?.Report(new IterationProgress
                    {
                        Current = iter,
                        Total = settings.MaxIterations + 1,
                        Status = $"Iteration {iter}: Checking the labels..."
                    });

                    var cvResult = _validationService.RunCrossValidation(
                        retainedCells,
                        proteinMatrix,
                        training => new TrainedPanel(newLabels.DistilledLabels,
                            AutoSelectMarkers(training, proteinMatrix, newLabels, settings).markers.Select(m => m.ProteinName).ToList()),
                        settings.CVFolds);

                    if (cvResult.IsValid)
                    {
                        cvAccuracy = cvResult.Accuracy;

                        // Check if CV accuracy dropped significantly from previous iteration
                        if (iter > 1 && previousCVAccuracy > 0)
                        {
                            double drop = previousCVAccuracy - cvAccuracy;
                            if (drop > settings.MinCVAccuracyDrop)
                            {
                                cvDropped = true;
                                selectionNotes += $", {drop:P1} fewer cells led back to their original label";
                            }
                        }

                        previousCVAccuracy = cvAccuracy;
                    }
                }

                result.History.Add(new IterationSummary
                {
                    Iteration = iter,
                    ProteinsUsed = markerProteins.Count,
                    MarkersSelected = markers.Count,
                    LabelsChanged = changed,
                    ChangePercent = changePercent * 100,
                    CVAccuracy = cvAccuracy,
                    Notes = selectionNotes
                });

                // Stop if the labels lose touch with the original ones; the round before stands
                if (cvDropped)
                {
                    result.History.Last().Notes += $". Stopped: the labels and markers of round {iter - 1} are kept";
                    result.IterationsRun = iter;
                    break;
                }
                currentLabels = newLabels;

                if (changePercent < settings.ConvergenceThreshold)
                {
                    result.Converged = true;
                    result.IterationsRun = iter;
                    break;
                }

                result.IterationsRun = iter;
            }

            // ═══════════════════════════════════════════════════════════════
            // FINALIZE
            // ═══════════════════════════════════════════════════════════════
            currentLabels.Retrain = training =>
                RunIterativeDistillation(training, proteinMatrix, expectedDistribution, settings).FinalLabels;
            result.FinalLabels = currentLabels;

            if (!result.Converged && result.IterationsRun >= settings.MaxIterations)
            {
                result.History.Last().Notes += " (max iterations reached)";
            }

            progress?.Report(new IterationProgress
            {
                Current = settings.MaxIterations + 1,
                Total = settings.MaxIterations + 1,
                Status = result.Converged
                    ? $"Converged after {result.IterationsRun} iterations"
                    : $"Completed {result.IterationsRun} iterations (not converged)"
            });

            return result;
        }

        /// <summary>
        /// Pre-filter proteins for bootstrap iteration (detection + variance)
        /// </summary>
        private HashSet<string> PreFilterProteins(
            List<CellClassification> cells,
            Dictionary<string, Dictionary<string, double>> proteinMatrix,
            IterativeDistillationSettings settings)
        {
            var retainedRuns = new HashSet<string>(cells.Select(c => c.Run));
            int totalCells = retainedRuns.Count;

            // Compute detection rate and variance for each protein
            var proteinStats = new List<(string protein, double detectionRate, double variance)>();

            foreach (var kvp in proteinMatrix)
            {
                string protein = kvp.Key;
                var runIntensities = kvp.Value;

                // Get intensities for retained cells only
                var values = new List<double>();
                int detected = 0;

                foreach (var run in retainedRuns)
                {
                    if (runIntensities.TryGetValue(run, out double intensity) && intensity > 0)
                    {
                        values.Add(Math.Log2(intensity));
                        detected++;
                    }
                }

                double detectionRate = (double)detected / totalCells;

                // Compute variance if we have enough values
                double variance = 0;
                if (values.Count >= 3)
                {
                    double mean = values.Average();
                    variance = values.Sum(v => (v - mean) * (v - mean)) / (values.Count - 1);
                }

                proteinStats.Add((protein, detectionRate, variance));
            }

            // Step 1: Filter by detection rate
            double minDetection = settings.MinDetectionRate;
            var detectionFiltered = proteinStats
                .Where(p => p.detectionRate >= minDetection)
                .ToList();

            // If too few pass, progressively relax threshold
            // (only relax to thresholds lower than current setting)
            if (detectionFiltered.Count < 100 && minDetection > 0.20)
            {
                minDetection = 0.20;
                detectionFiltered = proteinStats
                    .Where(p => p.detectionRate >= minDetection)
                    .ToList();
            }

            if (detectionFiltered.Count < 100 && minDetection > 0.10)
            {
                minDetection = 0.10;
                detectionFiltered = proteinStats
                    .Where(p => p.detectionRate >= minDetection)
                    .ToList();
            }

            if (detectionFiltered.Count < 100 && minDetection > 0.05)
            {
                minDetection = 0.05;
                detectionFiltered = proteinStats
                    .Where(p => p.detectionRate >= minDetection)
                    .ToList();
            }

            // Step 2: Filter by variance - keep top N% most variable
            if (detectionFiltered.Count == 0)
            {
                return new HashSet<string>(proteinMatrix.Keys);
            }

            // Sort by variance * detectionRate to avoid dropout-driven bias
            // Pure variance favors proteins detected in few cells with high intensity variation
            // Weighting by detection rate prioritizes consistently detected, variable proteins
            var sortedByVariance = detectionFiltered
                .OrderByDescending(p => p.variance * p.detectionRate)
                .ToList();

            int keepCount = (int)(sortedByVariance.Count * settings.VariancePercentile);
            keepCount = Math.Max(keepCount, 50);  // Keep at least 50
            keepCount = Math.Min(keepCount, sortedByVariance.Count);

            var result = new HashSet<string>(
                sortedByVariance
                    .Take(keepCount)
                    .Select(p => p.protein));

            return result;
        }

        /// <summary>
        /// Auto-select markers based on current labels with self-adjusting thresholds
        /// </summary>
        private (List<ProteinStatistics> markers, string notes) AutoSelectMarkers(
            List<CellClassification> cells,
            Dictionary<string, Dictionary<string, double>> proteinMatrix,
            DistilledDataset currentLabels,
            IterativeDistillationSettings settings)
        {
            var notes = new List<string>();

            // Build a temporary dataset structure for FeatureSelectionService
            var tempDataset = new TransmutationDataset
            {
                ProteinMatrix = proteinMatrix,
                AllProteins = proteinMatrix.Keys.ToList()
            };

            // Build filtered dataset with current distilled labels
            var tempFiltered = new FilteredDataset
            {
                RetainedCells = cells
            };

            // Start with strict criteria
            double pValue = settings.MarkerPValue;
            double minDelta = settings.MarkerMinDelta;
            double minDetection = settings.MarkerMinDetection;

            // The statistics depend on the labels only, not on the criteria
            var proteins = _featureService.ComputeProteinStatistics(
                tempFiltered, tempDataset, new FeatureSelectionCriteria(), currentLabels).AllProteinStats;

            List<ProteinStatistics> selectedMarkers = null;
            int attempts = 0;
            const int maxAttempts = 4;

            while (attempts < maxAttempts)
            {
                attempts++;

                var criteria = new FeatureSelectionCriteria
                {
                    MaxPValue = pValue,
                    MinDetectionRate = minDetection,
                    MinSpecificityDelta = minDelta,
                    RequireRobustness = false,  // Don't require robustness for auto-selection
                    MaxMissingRate = 0.80
                };

                // Get proteins that pass the filter
                _featureService.ApplyCriteria(proteins, criteria);
                selectedMarkers = proteins
                    .Where(p => p.PassesFilter)
                    .OrderByDescending(p => p.WeightedSpecificityScore)
                    .ToList();

                // Check if we have enough markers
                if (selectedMarkers.Count >= settings.MinMarkersRequired)
                {
                    // No cap - let all passing markers through for user refinement in Feature Selection
                    break;
                }

                // Not enough markers - relax thresholds
                if (attempts == 1)
                {
                    // First relaxation: loosen p-value
                    pValue = 0.05;
                    notes.Add("Relaxed p≤0.05");
                }
                else if (attempts == 2)
                {
                    // Second relaxation: loosen delta
                    minDelta = 0.25;
                    notes.Add("Relaxed Δ≥0.25");
                }
                else if (attempts == 3)
                {
                    // Third relaxation: loosen detection
                    minDetection = 0.15;
                    notes.Add("Relaxed det≥15%");
                }
            }

            // Apply redundancy filter if enabled (GSFA-lite: greedy forward selection)
            if (settings.UseRedundancyFilter && selectedMarkers != null && selectedMarkers.Count > 0)
            {
                var retainedRuns = new HashSet<string>(cells.Select(c => c.Run));
                int beforeCount = selectedMarkers.Count;

                selectedMarkers = _featureService.ApplyRedundancyFilter(
                    selectedMarkers,
                    proteinMatrix,
                    retainedRuns,
                    settings.MaxMarkerCorrelation);

                int filtered = beforeCount - selectedMarkers.Count;
                if (filtered > 0)
                {
                    notes.Add($"Filtered {filtered} redundant (r>{settings.MaxMarkerCorrelation:F2})");
                }
            }

            string notesStr = notes.Count > 0 ? string.Join(", ", notes) : "Standard criteria";
            return (selectedMarkers ?? new List<ProteinStatistics>(), notesStr);
        }

        /// <summary>
        /// Count how many labels changed between iterations
        /// </summary>
        private int CountLabelChanges(
            Dictionary<string, string> previousLabels,
            Dictionary<string, string> currentLabels)
        {
            int changed = 0;
            foreach (var kvp in currentLabels)
            {
                if (previousLabels.TryGetValue(kvp.Key, out var prevLabel))
                {
                    if (prevLabel != kvp.Value)
                        changed++;
                }
            }
            return changed;
        }
    }
}
