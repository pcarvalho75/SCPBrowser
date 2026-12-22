using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace SCPBrowser.Services
{
    /// <summary>
    /// Cross-validated evaluation of the cell-type classifier against ground-truth biological conditions.
    ///
    /// Design constraints (deliberate: do not "optimise" these away):
    ///  - IT MEASURES WHAT THE PROGRAM DOES. Every prediction goes through the app's own
    ///    <see cref="ReferenceDataService.BuildProteomicReference"/> and the classifier <see cref="ClassifierMethods.Create"/>
    ///    builds for the method, at the settings live classification uses. A figure for anything else (channel weights
    ///    learned from the labels, a candidate score) is named as such and never the headline.
    ///  - NOTHING IS PERSISTED. The normal reference-build path calls WriteTranscriptomicDataAsync(clearExistingData:true),
    ///    which WIPES the project's reference; and raw_file_cell_type_classifications is global (not import-scoped).
    ///    So every fold builds its reference purely in memory and results leave only via the CSV the caller writes.
    ///  - NO LEAKAGE. A fold's reference is built strictly from its training runs (BuildProteomicReference iterates
    ///    runCellTypeMap.Keys, so passing only train runs yields a train-only reference), and test cells are disjoint.
    ///  - Training labels ARE the ground-truth conditions, so the label namespaces are identical by construction
    ///    (the app's normal path uses user-typed labels, which need reconciliation; here that problem cannot arise).
    /// </summary>
    public static class ClassifierEvaluationService
    {
        /// <summary>How each scored cell's detected genes are cut before scoring, to test shallow or partial cells.</summary>
        public enum QueryCutMode
        {
            /// <summary>The whole cell (the normal evaluation).</summary>
            None,
            /// <summary>Keep the most abundant fraction (low-abundance genes drop out first, as in a shallow run).</summary>
            Top,
            /// <summary>Keep the least abundant fraction.</summary>
            Bottom,
            /// <summary>Keep a random fraction, drawn from the seed, the repeat and the cell's name.</summary>
            Random
        }

        /// <summary>A candidate profile score judged in place of Standard or QScore (see <see cref="ProfileScores"/>).</summary>
        public enum CandidateScorer
        {
            /// <summary>No candidate: Standard or QScore, as <see cref="Options.UseQuantitativeScorer"/> says.</summary>
            None,
            /// <summary><see cref="ProfileScores.PerProteinLog"/>: Pearson on log2, the across-class mean removed per protein.</summary>
            PerProteinLog,
            /// <summary><see cref="ClassifierEvaluationService.ProfileCorrelation"/> alone: QScore's first channel, without the scorer around it.</summary>
            ProfileCorrelation,
            /// <summary><see cref="ClassifierEvaluationService.ProfileCorrelationAndPerProteinLog"/>: the mean of the profile correlation and PerProteinLog.</summary>
            ProfileCorrelationAndPerProteinLog
        }

        public sealed class Options
        {
            /// <summary>Conditions to benchmark. Null/empty = every condition present in the data.</summary>
            public HashSet<string> IncludeConditions { get; set; } = new();

            public int Folds { get; set; } = 5;
            public int Repeats { get; set; } = 10;
            public int Seed { get; set; } = 42;

            public bool RunLoocv { get; set; } = true;

            /// <summary>Reference cells per class for the learning curve.</summary>
            public List<int> LearningCurveSizes { get; set; } = new List<int> { 2, 3, 5, 10, 17 };
            public int LearningCurveRepeats { get; set; } = 5;

            /// <summary>Score with QScore (<see cref="QuantitativeClassifier"/>); false: with the Standard method.</summary>
            public bool UseQuantitativeScorer { get; set; } = true;

            /// <summary>
            /// Score with the app's Profile method (<see cref="ProfileMethodClassifier"/>, the Spearman correlation of the
            /// cell with each class profile) instead of QScore or Standard. A candidate scorer, when set, comes first.
            /// </summary>
            public bool UseProfileMethod { get; set; }

            /// <summary>The app's method these options judge, under its stored name (a <see cref="Candidate"/> comes first).</summary>
            public string Method => UseProfileMethod ? ClassifierMethods.Profile : UseQuantitativeScorer ? ClassifierMethods.QScore : ClassifierMethods.Standard;

            /// <summary>
            /// For QScore, score the first cross-validation pass once more with channel weights learned in each fold from its
            /// labelled training cells, and report it as a line of its own. The program itself always uses equal weights:
            /// the user's cells carry no labels to learn from.
            /// </summary>
            public bool AlsoWithLearnedWeights { get; set; }

            // ---- The user's classification settings, for the confidence map. The benchmark judges the unaided classifier. ----
            public Dictionary<string, HashSet<string>> KeyMarkers { get; set; }
            public HashSet<string> ExcludedCellTypes { get; set; }
            public Dictionary<string, double> PriorWeights { get; set; }
            public IReadOnlyDictionary<string, Dictionary<string, MarkerDeclaration>> MarkerOptions { get; set; }

            /// <summary>Protein-subset resampling (reviewer-requested uncertainty quantification).</summary>
            public bool RunSubsetStability { get; set; } = true;
            public int SubsetRepeats { get; set; } = 50;
            public double SubsetFraction { get; set; } = 0.5;

            // ---- Stress options. The defaults leave the evaluation exactly as it is. --------------------------------

            /// <summary>A candidate profile score to judge instead of Standard or QScore; None runs those.</summary>
            public CandidateScorer Candidate { get; set; } = CandidateScorer.None;

            /// <summary>How each scored cell is cut before scoring (every scored cell: folds, LOOCV, learning curve).</summary>
            public QueryCutMode QueryCut { get; set; } = QueryCutMode.None;

            /// <summary>Fraction of a scored cell's detected genes that <see cref="QueryCut"/> keeps (at least 3).</summary>
            public double QueryFraction { get; set; } = 1.0;

            /// <summary>
            /// When set, each of the <see cref="Repeats"/> draws builds the reference from this many cells per class,
            /// drawn with the seed, and scores every other cell, in place of the k-fold split. LOOCV is not run.
            /// </summary>
            public int? ReferenceCellsPerClass { get; set; }

            /// <summary>
            /// When true, each class in turn is left out of the reference: its cells are scored against a reference
            /// of every other cell, and the cells of the classes kept are scored leave-one-out among themselves. This
            /// replaces the k-fold split; LOOCV is not run. Every prediction says whether its true class was in the
            /// reference, the accuracy figures count only the cells whose class was, and the report gives, for each
            /// class left out, how well the scorer's confidence and the best raw correlation tell its cells apart.
            /// </summary>
            public bool LeaveOneClassOut { get; set; }

            /// <summary>True when any stress option differs from the normal evaluation.</summary>
            public bool IsStressed => QueryCut != QueryCutMode.None || ReferenceCellsPerClass.HasValue || LeaveOneClassOut;

            /// <summary>
            /// The plate of each run (any label; a run without one is unknown). When every class has cells on two or more
            /// plates, the normal evaluation also leaves each plate out of the reference in turn and scores its cells
            /// against the other plates only, beside the results whose reference holds cells of the scored cell's plate.
            /// </summary>
            public IReadOnlyDictionary<string, string> RunPlates { get; set; }

            /// <summary>One line describing the stress options, for the report header.</summary>
            public string DescribeStress()
            {
                var parts = new List<string>();
                if (LeaveOneClassOut) parts.Add("each class left out of the reference in turn");
                if (ReferenceCellsPerClass is int k) parts.Add($"reference of {k} cell(s) per class, {Math.Max(1, Repeats)} draws");
                if (QueryCut != QueryCutMode.None)
                    parts.Add($"each scored cell keeps the {QueryCut.ToString().ToLowerInvariant()} {(QueryFraction * 100).ToString("0.#", CultureInfo.InvariantCulture)}% of its detected genes (at least 3)");
                return string.Join("; ", parts);
            }
        }

        /// <summary>
        /// The genes of one cell after a <see cref="QueryCutMode"/> cut: the top, bottom or a random
        /// <paramref name="fraction"/> of its detected genes (rounded half to even, at least 3, at most all). Ties in
        /// abundance keep the cell's own gene order. <paramref name="rng"/> is used only by the random cut.
        /// </summary>
        public static Dictionary<string, double> CutQuery(Dictionary<string, double> abundances, QueryCutMode mode,
            double fraction, Random rng = null)
        {
            if (abundances == null || mode == QueryCutMode.None || abundances.Count == 0)
                return abundances;

            int keep = Math.Min(abundances.Count, Math.Max(3, (int)Math.Round(abundances.Count * fraction, MidpointRounding.ToEven)));
            IEnumerable<KeyValuePair<string, double>> chosen = mode switch
            {
                QueryCutMode.Top => abundances.OrderByDescending(kv => kv.Value),
                QueryCutMode.Bottom => abundances.OrderBy(kv => kv.Value),
                QueryCutMode.Random => Shuffled(abundances.ToList(), rng ?? new Random(0)),
                _ => abundances
            };
            var cut = new Dictionary<string, double>(GeneNameUtility.Comparer);
            foreach (var kv in chosen.Take(keep)) cut[kv.Key] = kv.Value;
            return cut;
        }

        private static List<T> Shuffled<T>(List<T> items, Random rng)
        {
            for (int i = items.Count - 1; i > 0; i--)
            {
                int j = rng.Next(i + 1);
                (items[i], items[j]) = (items[j], items[i]);
            }
            return items;
        }

        /// <summary>
        /// A random generator for the random cut of one cell, fixed by the seed, the repeat and the cell's name (not by
        /// the order in which cells are scored, and not by the process: string hash codes vary between runs).
        /// </summary>
        private static Random CutRandom(int seed, int repeat, string run)
        {
            uint h = 2166136261;
            foreach (char ch in run ?? "") { h ^= ch; h *= 16777619; }
            return new Random(unchecked((int)(h ^ (uint)(seed * 7919) ^ (uint)(repeat * 104729))));
        }

        /// <summary>For one class left out of the reference: how its cells were called and told apart from known cells.</summary>
        public sealed class OpenSetClass
        {
            public string LeftOut { get; set; } = string.Empty;
            public int Cells { get; set; }
            /// <summary>Class the left-out cells were called, with counts.</summary>
            public Dictionary<string, int> CalledAs { get; set; } = new Dictionary<string, int>();
            /// <summary>What the confidences below are (a probability, a decision margin or a score).</summary>
            public ConfidenceMeasure Measure { get; set; }
            public double MedianConfidence { get; set; }
            /// <summary>Share of the left-out cells called with a top probability above 0.9; NaN when the confidence is not a probability.</summary>
            public double ShareAbove09 { get; set; }
            /// <summary>Chance that a known cell's confidence exceeds a left-out cell's (ties count half).</summary>
            public double AurocByConfidence { get; set; }
            /// <summary>The same with the best raw correlation (channel 0 over the classes) in place of the probability.</summary>
            public double AurocByBestCorrelation { get; set; }
        }

        /// <summary>What a scorer's confidence in its call is, so that every report and export names it as what it is.</summary>
        public enum ConfidenceMeasure
        {
            /// <summary>The call's share among the classes (QScore, Standard): a probability, from 0 to 1.</summary>
            Probability,
            /// <summary>The Profile method's decision margin: how far the call's correlation leads the runner-up's. Not a probability.</summary>
            DecisionMargin,
            /// <summary>A candidate scorer's own score of the called class. Not a probability.</summary>
            AssignmentScore,
        }

        /// <summary>The name of a confidence measure in a CSV header.</summary>
        public static string CsvColumn(ConfidenceMeasure measure) => measure switch
        {
            ConfidenceMeasure.DecisionMargin => "decision_margin",
            ConfidenceMeasure.AssignmentScore => "top_assignment_score",
            _ => "top_probability",
        };

        /// <summary>The name of a confidence measure in a sentence.</summary>
        public static string Phrase(ConfidenceMeasure measure) => measure switch
        {
            ConfidenceMeasure.DecisionMargin => "decision margin",
            ConfidenceMeasure.AssignmentScore => "top assignment score",
            _ => "top probability",
        };

        public sealed class CellPrediction
        {
            public string RunName { get; set; } = string.Empty;
            public string TrueLabel { get; set; } = string.Empty;
            public string PredictedLabel { get; set; } = string.Empty;
            public int Repeat { get; set; }
            public int Fold { get; set; }
            /// <summary>The scorer's confidence in the call; <see cref="Report.Measure"/> says what it is.</summary>
            public double Confidence { get; set; }
            /// <summary>The called class's own score where the confidence is not it (the Profile method's correlation); NaN otherwise.</summary>
            public double TopScore { get; set; } = double.NaN;
            public int DetectedGenes { get; set; }
            public Dictionary<string, double> ClassScores { get; set; } = new Dictionary<string, double>();
            /// <summary>class -> [spearman, specificity, -log10 of the hypergeometric p, markerCoverage] as returned by the engine.</summary>
            public Dictionary<string, double[]> RawMetrics { get; set; } = new Dictionary<string, double[]>();
            /// <summary>False when the reference the cell was scored against did not hold its class, so that no call could be right: the class was left out (leave-one-class-out), or this is its only cell.</summary>
            public bool TrueClassInReference { get; set; } = true;
            /// <summary>The class left out of the reference this prediction was made with, or null.</summary>
            public string LeftOutClass { get; set; }
            /// <summary>True for an attempted cell that got no call (no detected gene, or the scorer gave none).</summary>
            public bool Unclassified { get; set; }
            public bool Correct =>
                PredictedLabel != null && string.Equals(PredictedLabel, TrueLabel, StringComparison.OrdinalIgnoreCase);
        }

        public sealed class ClassMetrics
        {
            public string Label { get; set; } = string.Empty;
            public int Support { get; set; }
            public double Precision { get; set; }
            public double Recall { get; set; }
            public double F1 { get; set; }
        }

        public sealed class LearningCurvePoint
        {
            public int ReferenceCellsPerClass { get; set; }
            public double Accuracy { get; set; }
            public int Evaluated { get; set; }
            /// <summary>Attempted predictions that got no call; they are not in <see cref="Accuracy"/>.</summary>
            public int Unclassified { get; set; }
            /// <summary>Correct predictions over every attempted one, calls or not.</summary>
            public double AccuracyOverEligible { get; set; }
        }

        public sealed class Report
        {
            /// <summary>Which scorer produced this report.</summary>
            public string ScorerName { get; set; } = "shipped 4-metric";
            /// <summary>Channel names matching CellPrediction.RawMetrics, in order.</summary>
            public string[] ChannelNames { get; set; } = { "Spearman", "Specificity", "Enrichment", "Coverage" };
            /// <summary>True when RawMetrics came from QScore (channels scaled by their spread, not the Standard temperatures).</summary>
            public bool IsQuantitativeScorer { get; set; }
            /// <summary>What <see cref="CellPrediction.Confidence"/> is for this scorer.</summary>
            public ConfidenceMeasure Measure { get; set; }

            public List<string> Labels { get; set; } = new List<string>();

            /// <summary>The number of folds; null when no k-fold split was made (a stress test).</summary>
            public int? Folds { get; set; }
            public int Repeats { get; set; }
            public int Seed { get; set; }
            /// <summary>The weights of the scorer's channels ("equal"); empty for a method with one channel.</summary>
            public string ChannelWeights { get; set; } = "";
            public int LearningCurveRepeats { get; set; }
            public int SubsetRepeats { get; set; }
            public double SubsetFraction { get; set; }

            /// <summary>How the cells were split, for the reports; null for a stress test, which <see cref="StressDescription"/> describes.</summary>
            public string DescribeSplit() => Folds is int folds
                ? string.Create(CultureInfo.InvariantCulture, $"{folds} folds x {Repeats} repeat{(Repeats == 1 ? "" : "s")}, stratified by condition, seed {Seed}")
                : null;

            /// <summary>
            /// The cells whose class was in no reference they were scored against, by name: each is the only cell of its
            /// condition. They are in none of the accuracies.
            /// </summary>
            public List<string> CellsWithoutTheirClass { get; set; } = new List<string>();
            /// <summary>The conditions of those cells.</summary>
            public List<string> ConditionsOfOneCell { get; set; } = new List<string>();

            /// <summary>What the reports say about <see cref="CellsWithoutTheirClass"/>; null when there are none.</summary>
            public string DescribeCellsWithoutTheirClass()
            {
                int n = CellsWithoutTheirClass.Count;
                if (n == 0) return null;
                string names = string.Join(", ", ConditionsOfOneCell);
                return n == 1
                    ? $"1 cell is the only one of its condition ({names}): with that cell held out the reference has no such condition, so no call could be right. It is in none of the accuracies."
                    : $"{n} cells are each the only one of their condition ({names}): with that cell held out the reference has no such condition, so no call could be right. They are in none of the accuracies.";
            }

            // The first cross-validation pass with channel weights learned from labels (Options.AlsoWithLearnedWeights).
            public int LearnedWeightsCorrect { get; set; }
            /// <summary>0 when it was not run.</summary>
            public int LearnedWeightsTotal { get; set; }

            /// <summary>The learned-weights figure as the reports give it; null when it was not run.</summary>
            public string DescribeLearnedWeights() => LearnedWeightsTotal == 0 ? null
                : $"{Pct((double)LearnedWeightsCorrect / LearnedWeightsTotal, 2)}  ({LearnedWeightsCorrect}/{LearnedWeightsTotal})  [the first pass again, " +
                  "weights learned in each fold from its labelled training cells; your own cells have no labels to learn from, so it is not used for your cells]";

            /// <summary>Cells with an in-scope label (the intended denominator).</summary>
            public int TotalCells { get; set; }
            /// <summary>Distinct cells that actually produced at least one prediction.</summary>
            public int EvaluatedCells { get; set; }
            /// <summary>Total predictions made (cells x repeats).</summary>
            public int PredictionsTotal { get; set; }

            /// <summary>Confusion[trueIdx, predIdx], POOLED over every repeat. Counts PREDICTIONS, not cells.</summary>
            public int[,] Confusion { get; set; }

            /// <summary>Accuracy pooled over all predictions (cells x repeats).</summary>
            public double Accuracy { get; set; }
            public double BalancedAccuracy { get; set; }
            public List<ClassMetrics> PerClass { get; set; } = new List<ClassMetrics>();

            // --- Every attempted cell has an outcome ------------------------------------------------------------
            // A cell that gets no call is recorded here, not dropped: the accuracies above and below count classified
            // predictions; coverage and the accuracy over every eligible prediction count the attempts as well.
            /// <summary>Attempted predictions of the primary evaluation that got no call.</summary>
            public List<CellPrediction> Unclassified { get; set; } = new List<CellPrediction>();
            /// <summary>Attempted predictions with an in-scope class that got no call (pooled over repeats).</summary>
            public int UnclassifiedTotal { get; set; }
            /// <summary>Classified predictions over attempted ones (pooled).</summary>
            public double Coverage { get; set; } = 1.0;
            /// <summary>Correct predictions over attempted ones, calls or not (pooled).</summary>
            public double AccuracyOverEligible { get; set; }
            public int SinglePassUnclassified { get; set; }
            public double SinglePassAccuracyOverEligible { get; set; }

            // --- Honest uncertainty -------------------------------------------------------------------------
            // A CI must be built on INDEPENDENT units. The 90 cells are independent; the 10 repeats are NOT:
            // they re-score the same 90 cells under different fold shuffles. Taking sd across repeats and
            // dividing by sqrt(repeats) yields an interval that measures fold-shuffle jitter and that narrows
            // without bound as Repeats is raised, a fabricated precision. So the CI below is a Wilson score
            // interval on a SINGLE pass (one vote per cell, n = independent cells), and the across-repeat
            // spread is reported separately as what it actually is: partition variability, not a CI.
            public int SinglePassCorrect { get; set; }
            public int SinglePassTotal { get; set; }
            public double SinglePassAccuracy { get; set; }
            public double SinglePassCiLow { get; set; }
            public double SinglePassCiHigh { get; set; }

            /// <summary>SD of accuracy across repeats = fold-partition variability. NOT a CI on accuracy.</summary>
            public double FoldPartitionSd { get; set; }
            public List<double> RepeatAccuracies { get; set; } = new List<double>();

            public double? LoocvAccuracy { get; set; }
            public int LoocvCorrect { get; set; }
            public int LoocvTotal { get; set; }
            public double LoocvCiLow { get; set; }
            public double LoocvCiHigh { get; set; }
            /// <summary>Every leave-one-out prediction (Repeat = -1), for per-channel and per-cell analysis.</summary>
            public List<CellPrediction> LoocvPerCell { get; set; } = new List<CellPrediction>();
            /// <summary>Leave-one-out cells that got no call.</summary>
            public List<CellPrediction> LoocvUnclassified { get; set; } = new List<CellPrediction>();
            /// <summary>Correct leave-one-out calls over every attempted cell.</summary>
            public double? LoocvAccuracyOverEligible { get; set; }
            public List<LearningCurvePoint> LearningCurve { get; set; } = new List<LearningCurvePoint>();

            /// <summary>run → fraction of protein-subsets agreeing with that cell's modal call.</summary>
            public Dictionary<string, double> SubsetStability { get; set; } = new Dictionary<string, double>();
            /// <summary>run → fraction of protein-subsets whose call equals the TRUE label.</summary>
            public Dictionary<string, double> SubsetAccuracy { get; set; } = new Dictionary<string, double>();

            public List<CellPrediction> PerCell { get; set; } = new List<CellPrediction>();

            /// <summary>The stress options in force, in words, or null for the normal evaluation.</summary>
            public string StressDescription { get; set; }

            /// <summary>Leave-one-class-out results, one per class left out (empty otherwise).</summary>
            public List<OpenSetClass> OpenSet { get; set; } = new List<OpenSetClass>();

            /// <summary>
            /// Leave-one-plate-out: every cell scored against a reference built from the other plates only. Null when it
            /// was not run (no plates given, a stress test, or a class on one plate only; see <see cref="LeaveOnePlateOutNote"/>).
            /// </summary>
            public double? LeaveOnePlateOutAccuracy { get; set; }
            public int LeaveOnePlateOutCorrect { get; set; }
            public int LeaveOnePlateOutTotal { get; set; }
            public double LeaveOnePlateOutCiLow { get; set; }
            public double LeaveOnePlateOutCiHigh { get; set; }
            public int PlateCount { get; set; }
            public List<CellPrediction> LeaveOnePlateOutPerCell { get; set; } = new List<CellPrediction>();
            /// <summary>Leave-one-plate-out cells that got no call.</summary>
            public List<CellPrediction> LeaveOnePlateOutUnclassified { get; set; } = new List<CellPrediction>();

            /// <summary>Why leave-one-plate-out was not run although plates were given; null otherwise.</summary>
            public string LeaveOnePlateOutNote { get; set; }

            public List<string> Warnings { get; set; } = new List<string>();
        }

        // ---------------------------------------------------------------------------------------------------------

        /// <summary>
        /// Runs the benchmark; <paramref name="cancel"/> ends it between two references (an OperationCanceledException).
        /// </summary>
        public static Report Run(ProteomicsData data, Options options, IProgress<string> progress = null, CancellationToken cancel = default)
        {
            if (data == null) throw new ArgumentNullException(nameof(data));
            options ??= new Options();

            var labelMap = BuildLabelMap(data, options.IncludeConditions);
            if (labelMap.Count == 0)
                throw new InvalidOperationException("No cells with a biological condition, so there is nothing to evaluate.");

            var labels = labelMap.Values.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(l => l, StringComparer.Ordinal).ToList();
            if (labels.Count < 2)
                throw new InvalidOperationException($"Need at least 2 conditions to benchmark; found {labels.Count}.");

            var report = new Report
            {
                Labels = labels,
                TotalCells = labelMap.Count,
                IsQuantitativeScorer = options.Method == ClassifierMethods.QScore && options.Candidate == CandidateScorer.None,
                Seed = options.Seed,
                Repeats = Math.Max(1, options.Repeats),
                ChannelWeights = options.Method == ClassifierMethods.Profile || options.Candidate != CandidateScorer.None ? "" : "equal",
                LearningCurveRepeats = Math.Max(1, options.LearningCurveRepeats),
                SubsetRepeats = options.SubsetRepeats,
                SubsetFraction = options.SubsetFraction,
                Measure = options.Candidate != CandidateScorer.None ? ConfidenceMeasure.AssignmentScore
                    : options.UseProfileMethod ? ConfidenceMeasure.DecisionMargin
                    : ConfidenceMeasure.Probability,
                ScorerName = options.Candidate == CandidateScorer.PerProteinLog
                    ? "Per-protein log score (Pearson on log2, across-class mean removed per protein; candidate)"
                    : options.Candidate == CandidateScorer.ProfileCorrelationAndPerProteinLog
                    ? "Mean of the profile correlation and the per-protein log score (candidate)"
                    : options.Candidate == CandidateScorer.ProfileCorrelation
                    ? "Profile correlation (Spearman of the cell against each class profile)"
                    : options.UseProfileMethod
                    ? "Profile classifier (the app's Profile method: Spearman correlation of the cell with each class profile)"
                    : options.UseQuantitativeScorer
                    ? "QScore classifier (margin specificity + AUROC + detection likelihood, product-of-experts fusion)"
                    : "Standard 4-metric (Spearman + specificity + enrichment + coverage, arithmetic mean)",
                ChannelNames = options.UseProfileMethod && options.Candidate == CandidateScorer.None
                    ? new[] { "ProfileCorrelation" }
                    : options.UseQuantitativeScorer
                    ? new[] { "Spearman", "SignatureRank", "AUROC", "DetectionLL" }
                    : new[] { "Spearman", "Specificity", "Enrichment", "Coverage" }
            };

            var byClass = CellsByClass(labelMap);
            foreach (var c in byClass.OrderBy(c => c.Key))
                progress?.Report($"  {c.Key}: {c.Value.Count} cells");

            int minClass = byClass.Values.Min(v => v.Count);
            if (minClass < options.Folds && !options.ReferenceCellsPerClass.HasValue && !options.LeaveOneClassOut)
                report.Warnings.Add($"Smallest class has {minClass} cell{(minClass == 1 ? "" : "s")} but {options.Folds} folds requested: some folds will have no test cell for it.");
            if (options.LeaveOneClassOut && labels.Count < 3)
                throw new InvalidOperationException($"Leaving one class out needs at least 3 conditions; found {labels.Count}.");
            if (options.IsStressed)
                report.StressDescription = options.DescribeStress();

            // Every cell's gene intensities, extracted once for all the references and scorings below.
            var cache = new RunCache(data, labelMap.Keys);

            var allPredictions = new List<CellPrediction>();
            int repeats = options.Repeats;
            if (options.LeaveOneClassOut)
            {
                // ---- Each class left out of the reference in turn ---------------------------------------------
                allPredictions = LeaveOneClassOutPredictions(cache, labelMap, byClass, report, progress, options, cancel);
                repeats = labels.Count;
            }
            else if (options.ReferenceCellsPerClass is int perClass)
            {
                // ---- Reference of k cells per class, every other cell scored ----------------------------------
                // Drawn exactly as the learning curve draws them, so its k-point and this agree for the same draws.
                if (perClass >= minClass)
                    report.Warnings.Add($"A reference of {perClass} cells per class leaves no test cell in a class of {minClass}.");
                var draws = new List<(Dictionary<string, string> train, HashSet<string> test)>();
                for (int rep = 0; rep < Math.Max(1, options.Repeats); rep++)
                    draws.Add(DrawReference(byClass, perClass, new Random(options.Seed * 31 + perClass * 7 + rep)));
                progress?.Report($"{draws.Count} reference draws ({perClass} cells per class)...");
                allPredictions = Merge(report, ScoreAll(cache, cancel, labelMap,
                    draws.Select((d, rep) => new Job(rep, 0, d.train, d.test)).ToList(), options), report.Unclassified);
            }
            else
            {
                // ---- Primary: stratified repeated k-fold CV ---------------------------------------------------
                // The folds are drawn in order (each repeat from its own seed), then scored in parallel and merged in
                // repeat and fold order.
                report.Folds = options.Folds;
                progress?.Report($"Cross-validation: {options.Repeats} repeats x {options.Folds} folds...");
                allPredictions = Merge(report, ScoreAll(cache, cancel, labelMap, FoldJobs(labelMap, byClass, options, report.Repeats), options), report.Unclassified);

                var judged = allPredictions.Concat(report.Unclassified).ToList();
                var alone = judged.Where(p => !p.TrueClassInReference).ToList();
                report.CellsWithoutTheirClass = alone.Select(p => p.RunName).Distinct(RunIdentity.Comparer).OrderBy(r => r, StringComparer.Ordinal).ToList();
                report.ConditionsOfOneCell = alone.Select(p => p.TrueLabel).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(c => c, StringComparer.Ordinal).ToList();

                if (options.AlsoWithLearnedWeights && report.IsQuantitativeScorer)
                {
                    progress?.Report("The first pass again, with channel weights learned from the labels...");
                    var learned = ScoreAll(cache, cancel, labelMap, FoldJobs(labelMap, byClass, options, repeats: 1), options, learnedWeights: true)
                        .SelectMany(r => r.Predictions).Where(p => p.TrueClassInReference).ToList();
                    report.LearnedWeightsTotal = learned.Count;
                    report.LearnedWeightsCorrect = learned.Count(p => p.Correct);
                }
            }

            report.PerCell = allPredictions;
            // Accuracy figures count only cells whose class was in the reference they were scored against.
            ComputePrimaryMetrics(report, allPredictions.Where(p => p.TrueClassInReference).ToList(), labels, repeats);
            if (options.LeaveOneClassOut)
                report.OpenSet = OpenSetSummary(allPredictions, labels, report.Measure);

            // ---- LOOCV (deterministic cross-check) ------------------------------------------------------------
            // Not run under a reduced reference: it would measure the full reference, not the regime under test.
            if (options.RunLoocv && !options.LeaveOneClassOut && !options.ReferenceCellsPerClass.HasValue)
            {
                progress?.Report("Leave-one-out cross-validation...");
                report.LoocvPerCell.AddRange(Merge(report, ScoreAll(cache, cancel, labelMap, LeaveOneOutJobs(labelMap), options), report.LoocvUnclassified));
                report.LoocvUnclassified.RemoveAll(p => !p.TrueClassInReference);
                int correct = report.LoocvPerCell.Count(p => p.Correct), n = report.LoocvPerCell.Count(p => p.TrueClassInReference);
                report.LoocvCorrect = correct;
                report.LoocvTotal = n;
                report.LoocvAccuracy = n > 0 ? (double)correct / n : (double?)null;
                int attempted = n + report.LoocvUnclassified.Count;
                report.LoocvAccuracyOverEligible = attempted > 0 ? (double)correct / attempted : (double?)null;
                if (n > 0)
                {
                    var (lo, hi) = WilsonInterval(correct, n);
                    report.LoocvCiLow = lo;
                    report.LoocvCiHigh = hi;
                }
                progress?.Report($"  LOOCV accuracy: {Pct(report.LoocvAccuracy ?? 0, 1)} ({correct}/{n})");
            }

            // ---- Leave one plate out ------------------------------------------------------------------------
            if (!options.IsStressed && options.RunPlates is { Count: > 0 } runPlates)
                LeaveOnePlateOut(cache, labelMap, byClass, runPlates, report, progress, options, cancel);

            // ---- Learning curve ------------------------------------------------------------------------------
            // Every draw of every size is scored in parallel; the sizes are then reported in order.
            var sizes = (options.LearningCurveSizes ?? new List<int>()).OrderBy(x => x).ToList();
            var curveJobs = new List<Job>();   // the fold is the size
            foreach (int k in sizes.Where(k => k >= 1 && k < minClass))
                for (int r = 0; r < Math.Max(1, options.LearningCurveRepeats); r++)
                {
                    var (train, test) = DrawReference(byClass, k, new Random(options.Seed * 31 + k * 7 + r));
                    curveJobs.Add(new Job(-2, k, train, test));
                }
            if (curveJobs.Count > 0)
                progress?.Report($"Learning curve: {curveJobs.Count} reference draws...");
            var curveResults = ScoreAll(cache, cancel, labelMap, curveJobs, options);
            foreach (int k in sizes)
            {
                if (k < 1) continue;
                if (k >= minClass)
                {
                    report.Warnings.Add($"Learning-curve k={k} skipped: smallest class has only {minClass} cells (no test cells left).");
                    continue;
                }
                var ofSize = Enumerable.Range(0, curveJobs.Count).Where(i => curveJobs[i].Fold == k).Select(i => curveResults[i]).ToList();
                var noCall = new List<CellPrediction>();
                var preds = Merge(report, ofSize, noCall);
                int correct = preds.Count(p => p.Correct), total = preds.Count;
                report.LearningCurve.Add(new LearningCurvePoint
                {
                    ReferenceCellsPerClass = k,
                    Accuracy = total > 0 ? (double)correct / total : 0,
                    Evaluated = total,
                    Unclassified = noCall.Count,
                    AccuracyOverEligible = total + noCall.Count > 0 ? (double)correct / (total + noCall.Count) : 0,
                });
            }

            // ---- Protein-subset stability (uncertainty quantification) ----------------------------------------
            if (options.RunSubsetStability)
            {
                progress?.Report($"Protein-subset resampling ({options.SubsetRepeats} x {Pct(options.SubsetFraction, 0)})...");
                RunSubsetStability(cache, labelMap, byClass, options, report, progress, cancel);
            }

            return report;
        }

        /// <summary>The number of cells up to which <see cref="HeldOutCalls"/> holds out one cell at a time.</summary>
        public const int LeaveOneOutCells = 150;

        /// <summary>
        /// One held-out call per labelled cell, for the confidence map: this benchmark's leave-one-out up to
        /// <see cref="LeaveOneOutCells"/> cells, and above that its first cross-validation pass, with the user's
        /// classification settings when the options carry them. A cell that got no call is marked
        /// <see cref="CellPrediction.Unclassified"/>; one in a fold that had to be skipped is absent.
        /// </summary>
        public static List<CellPrediction> HeldOutCalls(ProteomicsData data, Options options)
        {
            var labelMap = BuildLabelMap(data, options.IncludeConditions);
            var jobs = labelMap.Count <= LeaveOneOutCells ? LeaveOneOutJobs(labelMap) : FoldJobs(labelMap, CellsByClass(labelMap), options, repeats: 1);
            return ScoreAll(new RunCache(data, labelMap.Keys), CancellationToken.None, labelMap, jobs, options)
                .SelectMany(r => r.Predictions.Concat(r.Unclassified ?? new List<CellPrediction>())).ToList();
        }

        // ---------------------------------------------------------------------------------------------------------

        /// <summary>One reference to build and the cells to score against it.</summary>
        private sealed record Job(int Repeat, int Fold, Dictionary<string, string> Train, HashSet<string> Test);

        private static List<Job> FoldJobs(Dictionary<string, string> labelMap, Dictionary<string, List<string>> byClass, Options options, int repeats)
        {
            var jobs = new List<Job>();
            for (int rep = 0; rep < repeats; rep++)
            {
                var folds = StratifiedFolds(byClass, options.Folds, new Random(options.Seed + rep));
                for (int f = 0; f < options.Folds; f++)
                    if (folds[f].Count > 0)
                        jobs.Add(new Job(rep, f, Without(labelMap, folds[f]), folds[f]));
            }
            return jobs;
        }

        private static List<Job> LeaveOneOutJobs(Dictionary<string, string> labelMap) =>
            labelMap.Keys.Select(run => new HashSet<string>(RunIdentity.Comparer) { run })
                    .Select(test => new Job(-1, -1, Without(labelMap, test), test)).ToList();

        private static Dictionary<string, string> Without(Dictionary<string, string> labelMap, HashSet<string> test) =>
            labelMap.Where(kv => !test.Contains(kv.Key)).ToDictionary(kv => kv.Key, kv => kv.Value, RunIdentity.Comparer);

        private static Dictionary<string, List<string>> CellsByClass(Dictionary<string, string> labelMap) =>
            labelMap.GroupBy(kv => kv.Value, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Key, g => g.Select(kv => kv.Key).ToList(), StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// A reference of <paramref name="perClass"/> cells per class drawn with <paramref name="rng"/> (each class's
        /// cells shuffled in turn), and every other cell to score.
        /// </summary>
        private static (Dictionary<string, string> train, HashSet<string> test) DrawReference(
            Dictionary<string, List<string>> byClass, int perClass, Random rng)
        {
            var trainMap = new Dictionary<string, string>(RunIdentity.Comparer);
            var testRuns = new HashSet<string>(RunIdentity.Comparer);
            foreach (var c in byClass)
            {
                var shuffled = c.Value.OrderBy(_ => rng.Next()).ToList();
                foreach (var run in shuffled.Take(perClass)) trainMap[run] = c.Key;
                foreach (var run in shuffled.Skip(perClass)) testRuns.Add(run);
            }
            return (trainMap, testRuns);
        }

        /// <summary>
        /// The condition of each cell in scope, by run name: every split below shuffles from this order, so the same cells
        /// and seed give the same folds in whatever order the runs were imported.
        /// </summary>
        internal static Dictionary<string, string> BuildLabelMap(ProteomicsData data, HashSet<string> include)
        {
            var map = new Dictionary<string, string>(RunIdentity.Comparer);
            foreach (var kv in data.BiologicalConditionPerFile.OrderBy(kv => kv.Key, StringComparer.Ordinal))
            {
                if (string.IsNullOrWhiteSpace(kv.Value)) continue;
                if (include != null && include.Count > 0 && !include.Contains(kv.Value)) continue;
                map[kv.Key] = kv.Value.Trim();
            }
            return map;
        }

        private static List<HashSet<string>> StratifiedFolds(
            Dictionary<string, List<string>> byClass, int folds, Random rng)
        {
            var result = new List<HashSet<string>>();
            for (int i = 0; i < folds; i++) result.Add(new HashSet<string>(RunIdentity.Comparer));

            // Round-robin each class's shuffled cells across folds: near-equal class balance in every fold.
            foreach (var c in byClass.OrderBy(c => c.Key, StringComparer.Ordinal))
            {
                var shuffled = c.Value.OrderBy(_ => rng.Next()).ToList();
                for (int i = 0; i < shuffled.Count; i++)
                    result[i % folds].Add(shuffled[i]);
            }
            return result;
        }

        /// <summary>
        /// The gene intensities of every cell of an evaluation, extracted once and shared, read only, by every reference
        /// and every scored cell of it (the folds run in parallel).
        /// </summary>
        private sealed class RunCache
        {
            private readonly ProteomicsData _data;
            private readonly Dictionary<string, Dictionary<string, double>> _intensities;

            public RunCache(ProteomicsData data, IEnumerable<string> runs)
            {
                _data = data;
                _intensities = CellTypeClassificationManager.ExtractGeneAbundances(data, runs);
            }

            public IReadOnlyDictionary<string, Dictionary<string, double>> All => _intensities;

            /// <summary>One cell's gene intensities; a cell outside the evaluation is extracted on the spot.</summary>
            public Dictionary<string, double> Of(string run) =>
                _intensities.TryGetValue(run, out var intensities) ? intensities : CellTypeClassificationManager.ExtractProteinAbundances(_data, run);
        }

        /// <summary>
        /// The one way the harness builds a reference: in memory, from the training cells only, with nothing written to
        /// disk. Null when the training cells give no profile.
        /// </summary>
        private static TranscriptomicDatabase BuildReference(RunCache cache, Dictionary<string, string> trainMap)
        {
            var parsed = new ReferenceDataService().BuildProteomicReference(cache.All, trainMap);
            return parsed?.CellTypeProfiles == null || parsed.CellTypeProfiles.Count == 0 ? null : TranscriptomicDatabase.FromParsed(parsed);
        }

        /// <summary>What scoring one fold gave: its predictions, its warning, if any, and the attempted cells that got no call.</summary>
        private sealed record FoldResult(List<CellPrediction> Predictions, string Warning, List<CellPrediction> Unclassified = null);

        /// <summary>
        /// Scores the cells of each plate against a reference built from the cells of the other plates, when every class
        /// has cells on two or more plates (otherwise leaving a plate out would take a class out of the reference); else
        /// records why it was not run.
        /// </summary>
        private static void LeaveOnePlateOut(RunCache cache, Dictionary<string, string> labelMap, Dictionary<string, List<string>> byClass,
            IReadOnlyDictionary<string, string> runPlates, Report report, IProgress<string> progress, Options options, CancellationToken cancel)
        {
            string PlateOf(string run) => runPlates.TryGetValue(run, out var plate) && !string.IsNullOrWhiteSpace(plate) ? plate : null;

            int unknown = labelMap.Keys.Count(r => PlateOf(r) == null);
            if (unknown > 0)
            {
                report.LeaveOnePlateOutNote = $"not run: {unknown} of {labelMap.Count} cells have no plate.";
                return;
            }
            var plates = labelMap.Keys.Select(PlateOf).Distinct(StringComparer.Ordinal).OrderBy(p => p, StringComparer.Ordinal).ToList();
            report.PlateCount = plates.Count;
            if (plates.Count < 2)
            {
                report.LeaveOnePlateOutNote = $"not run: every cell is on one plate ({plates[0]}).";
                return;
            }
            var onOnePlate = byClass.Where(c => c.Value.Select(PlateOf).Distinct(StringComparer.Ordinal).Count() < 2)
                                    .Select(c => c.Key).OrderBy(c => c, StringComparer.Ordinal).ToList();
            if (onOnePlate.Count > 0)
            {
                report.LeaveOnePlateOutNote = $"not run: {string.Join(", ", onOnePlate)} {(onOnePlate.Count == 1 ? "has" : "have")} " +
                                              "cells on one plate only, so leaving that plate out would take the class out of the reference.";
                return;
            }

            progress?.Report($"Leave one plate out: {plates.Count} plates...");
            var results = ScoreAll(cache, cancel, labelMap, plates.Select((plate, i) =>
            {
                var test = new HashSet<string>(labelMap.Keys.Where(r => PlateOf(r) == plate), RunIdentity.Comparer);
                return new Job(-3, i, Without(labelMap, test), test);
            }).ToList(), options);
            report.LeaveOnePlateOutPerCell.AddRange(Merge(report, results, report.LeaveOnePlateOutUnclassified));
            int correct = report.LeaveOnePlateOutPerCell.Count(p => p.Correct), n = report.LeaveOnePlateOutPerCell.Count;
            report.LeaveOnePlateOutCorrect = correct;
            report.LeaveOnePlateOutTotal = n;
            report.LeaveOnePlateOutAccuracy = n > 0 ? (double)correct / n : (double?)null;
            if (n > 0)
                (report.LeaveOnePlateOutCiLow, report.LeaveOnePlateOutCiHigh) = WilsonInterval(correct, n);
            progress?.Report($"  Leave-one-plate-out accuracy: {Pct(report.LeaveOnePlateOutAccuracy ?? 0, 1)} ({correct}/{n})");
        }

        /// <summary>Scores independent jobs on all processors; the results keep the job order.</summary>
        private static FoldResult[] ScoreAll(RunCache cache, CancellationToken cancel, Dictionary<string, string> labelMap, IReadOnlyList<Job> jobs, Options options,
            bool learnedWeights = false)
        {
            var results = new FoldResult[jobs.Count];
            Parallel.For(0, jobs.Count, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount), CancellationToken = cancel },
                i => results[i] = ScoreCells(cache, jobs[i], labelMap, options, learnedWeights));
            return results;
        }

        /// <summary>
        /// The classifier the app itself builds for the method over a reference, with the user's marker options when given;
        /// null when the reference holds fewer than two classes, against which there is nothing to tell apart.
        /// </summary>
        private static IClassifier AppClassifier(TranscriptomicDatabase reference, Options options) =>
            reference == null || reference.CellTypeProfiles.Count < 2 ? null
                : ClassifierMethods.WithMarkerOptions(ClassifierMethods.Create(options.Method, reference), options.MarkerOptions);

        /// <summary>
        /// Adds the folds' warnings to the report in job order and returns their predictions; their cells that got no
        /// call go to <paramref name="unclassified"/>, so every attempted cell has an outcome.
        /// </summary>
        private static List<CellPrediction> Merge(Report report, IEnumerable<FoldResult> results, List<CellPrediction> unclassified = null)
        {
            var all = new List<CellPrediction>();
            foreach (var r in results)
            {
                all.AddRange(r.Predictions);
                if (unclassified != null && r.Unclassified != null) unclassified.AddRange(r.Unclassified);
                if (r.Warning != null) report.Warnings.Add(r.Warning);
            }
            return all;
        }

        /// <summary>
        /// The profile correlation (<see cref="QuantitativeCellTypeScorer.Spearman"/>, QScore's first channel) of a cell
        /// against every class of the reference.
        /// </summary>
        public static Dictionary<string, double> ProfileCorrelation(TranscriptomicDatabase reference, Dictionary<string, double> abundances)
        {
            var classes = reference.CellTypeProfiles.Keys.OrderBy(c => c, StringComparer.Ordinal).ToList();
            if (abundances == null || abundances.Count == 0) return classes.ToDictionary(c => c, _ => 0.0);
            abundances = GeneNameUtility.ToCellAbundances(abundances);
            return classes.ToDictionary(c => c, c => QuantitativeCellTypeScorer.Spearman(abundances,
                GeneNameUtility.ToReferenceColumn(reference.CellTypeProfiles[c].MedianExpression)));
        }

        /// <summary>A candidate score: the mean of <see cref="ProfileCorrelation"/> and <see cref="ProfileScores.PerProteinLog"/>.</summary>
        public static Dictionary<string, double> ProfileCorrelationAndPerProteinLog(TranscriptomicDatabase reference, Dictionary<string, double> abundances)
        {
            var spearman = ProfileCorrelation(reference, abundances);
            var perProtein = ProfileScores.PerProteinLog(reference, abundances);
            return spearman.ToDictionary(kv => kv.Key, kv => (kv.Value + perProtein[kv.Key]) / 2.0);
        }

        /// <summary>
        /// Builds the reference from a job's training cells and scores its held-out cells against it. Touches nothing shared,
        /// so jobs can run in parallel; the caller merges the results in order.
        /// </summary>
        /// <param name="learnedWeights">For QScore, weigh the channels as learned from the training cells' labels, in place of the program's equal weights.</param>
        private static FoldResult ScoreCells(RunCache cache, Job job, Dictionary<string, string> labelMap, Options options, bool learnedWeights)
        {
            var results = new List<CellPrediction>();
            var noCall = new List<CellPrediction>();
            var db = BuildReference(cache, job.Train);
            if (db == null)
                return new FoldResult(results, $"Fold {job.Fold} (repeat {job.Repeat}) produced an empty reference and was skipped.");
            var classifier = options.Candidate == CandidateScorer.None ? AppClassifier(db, options) : null;
            if (classifier == null && options.Candidate == CandidateScorer.None)
                return new FoldResult(results, $"Fold {job.Fold} (repeat {job.Repeat}) has fewer than two conditions in its reference and was skipped.");
            if (learnedWeights && classifier is QuantitativeClassifier qscore)
                qscore.SetChannelWeights(LearnChannelWeights(cache, job.Train, options, job.Fold));

            var classes = new HashSet<string>(db.CellTypeProfiles.Keys, StringComparer.OrdinalIgnoreCase);
            foreach (var run in job.Test)
            {
                var abundances = cache.Of(run);
                if (options.QueryCut != QueryCutMode.None)
                    abundances = CutQuery(abundances, options.QueryCut, options.QueryFraction, CutRandom(options.Seed, job.Repeat, run));

                string truth = labelMap.TryGetValue(run, out var label) ? label : "";
                var cp = new CellPrediction
                {
                    RunName = run,
                    TrueLabel = truth,
                    Repeat = job.Repeat,
                    Fold = job.Fold,
                    DetectedGenes = abundances.Count,
                    TrueClassInReference = classes.Contains(truth),
                };
                // A cell with more detected genes than the reference holds is scored like any other: the Standard
                // scorer counts only the detected genes the reference holds in its hypergeometric test.
                bool called = abundances.Count > 0
                    && (classifier != null ? FillFromApp(cp, classifier, abundances, options) : FillFromCandidate(cp, db, abundances, options.Candidate));
                if (called)
                    results.Add(cp);
                else
                {
                    // An attempted cell that gets no call is recorded, not dropped.
                    cp.Confidence = double.NaN;
                    cp.Unclassified = true;
                    noCall.Add(cp);
                }
            }
            return new FoldResult(results, null, noCall);
        }

        /// <summary>The app's own call of a cell, with its confidence and raw metrics; false when it makes none.</summary>
        private static bool FillFromApp(CellPrediction cp, IClassifier classifier, Dictionary<string, double> abundances, Options options)
        {
            var result = classifier.PredictCellType(abundances, options.KeyMarkers, options.ExcludedCellTypes, options.PriorWeights);
            if (string.IsNullOrEmpty(result?.TopCellType)) return false;

            cp.PredictedLabel = result.TopCellType;
            bool profile = classifier.MethodName == ClassifierMethods.Profile;
            cp.Confidence = !profile ? result.Confidence : result.Scores.Count >= 2 ? result.DecisionMargin : double.NaN;
            if (profile) cp.TopScore = result.TopScore?.CompositeScore ?? double.NaN;
            foreach (var (cls, score) in result.Scores)
            {
                cp.ClassScores[cls] = score.CompositeScore;
                cp.RawMetrics[cls] = profile ? new[] { score.SpearmanCorrelation }
                    : score.Channels ?? new[] { score.SpearmanCorrelation, score.SpecificityScore, score.MinusLog10PValue, score.MarkerCoverage };
            }
            return true;
        }

        /// <summary>A candidate score's call: the highest score wins, equal scores go to the first class name.</summary>
        private static bool FillFromCandidate(CellPrediction cp, TranscriptomicDatabase db, Dictionary<string, double> abundances, CandidateScorer candidate)
        {
            var scores = candidate switch
            {
                CandidateScorer.PerProteinLog => ProfileScores.PerProteinLog(db, abundances),
                CandidateScorer.ProfileCorrelation => ProfileCorrelation(db, abundances),
                _ => ProfileCorrelationAndPerProteinLog(db, abundances)
            };
            var top = scores.OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key, StringComparer.Ordinal).First();
            cp.PredictedLabel = top.Key;
            cp.Confidence = top.Value;
            foreach (var kv in scores)
            {
                cp.ClassScores[kv.Key] = kv.Value;
                cp.RawMetrics[kv.Key] = new[] { kv.Value };
            }
            return true;
        }

        /// <summary>
        /// Leave-one-class-out: for each class, its cells against a reference of every other cell (flagged as not in
        /// the reference), and every kept cell leave-one-out against the other kept cells. Repeat = the index of the
        /// class left out, in name order.
        /// </summary>
        private static List<CellPrediction> LeaveOneClassOutPredictions(RunCache cache, Dictionary<string, string> labelMap,
            Dictionary<string, List<string>> byClass, Report report, IProgress<string> progress, Options options, CancellationToken cancel)
        {
            // One job for each class's own cells and one per kept cell, all run in parallel and merged in this order.
            var jobs = new List<Job>();
            var classes = byClass.Keys.OrderBy(c => c, StringComparer.Ordinal).ToList();
            for (int ci = 0; ci < classes.Count; ci++)
            {
                string left = classes[ci];
                var kept = labelMap.Where(kv => !string.Equals(kv.Value, left, StringComparison.OrdinalIgnoreCase))
                                   .ToDictionary(kv => kv.Key, kv => kv.Value, RunIdentity.Comparer);
                jobs.Add(new Job(ci, -1, kept, new HashSet<string>(byClass[left], RunIdentity.Comparer)));
                jobs.AddRange(LeaveOneOutJobs(kept).Select(j => j with { Repeat = ci }));
            }

            progress?.Report($"Leaving out each of {classes.Count} classes ({jobs.Count} references)...");
            var results = ScoreAll(cache, cancel, labelMap, jobs, options);
            foreach (var p in results.SelectMany(r => r.Predictions.Concat(r.Unclassified ?? new List<CellPrediction>())))
                p.LeftOutClass = classes[p.Repeat];
            return Merge(report, results, report.Unclassified);
        }

        /// <summary>Per class left out: what its cells were called and how well known cells stand apart from them.</summary>
        private static List<OpenSetClass> OpenSetSummary(List<CellPrediction> all, List<string> labels, ConfidenceMeasure measure)
        {
            static double BestCorrelation(CellPrediction p) => p.RawMetrics.Count == 0 ? 0 : p.RawMetrics.Values.Max(v => v[0]);

            var result = new List<OpenSetClass>();
            foreach (var left in labels)
            {
                var unknown = all.Where(p => string.Equals(p.TrueLabel, left, StringComparison.OrdinalIgnoreCase)
                                          && string.Equals(p.LeftOutClass, left, StringComparison.OrdinalIgnoreCase)).ToList();
                var known = all.Where(p => p.TrueClassInReference && string.Equals(p.LeftOutClass, left, StringComparison.OrdinalIgnoreCase)).ToList();
                if (unknown.Count == 0) continue;
                var unknownConfidence = unknown.Select(p => p.Confidence);
                var knownConfidence = known.Select(p => p.Confidence);
                if (measure == ConfidenceMeasure.DecisionMargin)
                {
                    unknownConfidence = unknownConfidence.Where(double.IsFinite);
                    knownConfidence = knownConfidence.Where(double.IsFinite);
                }
                result.Add(new OpenSetClass
                {
                    LeftOut = left,
                    Cells = unknown.Count,
                    CalledAs = unknown.GroupBy(p => p.PredictedLabel ?? "")
                                      .OrderBy(g => g.Key, StringComparer.Ordinal)
                                      .ToDictionary(g => g.Key, g => g.Count()),
                    Measure = measure,
                    MedianConfidence = Median(unknownConfidence),
                    // 0.9 is a probability; a margin or a score above it means nothing.
                    ShareAbove09 = measure == ConfidenceMeasure.Probability
                        ? (double)unknown.Count(p => p.Confidence > 0.9) / unknown.Count
                        : double.NaN,
                    AurocByConfidence = Auroc(knownConfidence, unknownConfidence),
                    // Candidate channel zero is already the assignment score, not a separate raw correlation.
                    AurocByBestCorrelation = measure == ConfidenceMeasure.AssignmentScore
                        ? double.NaN
                        : Auroc(known.Select(BestCorrelation), unknown.Select(BestCorrelation))
                });
            }
            return result;
        }

        /// <summary>Chance that a random value of <paramref name="higher"/> exceeds one of <paramref name="lower"/>; ties count half.</summary>
        public static double Auroc(IEnumerable<double> higher, IEnumerable<double> lower)
        {
            var h = higher.ToList();
            var l = lower.ToList();
            if (h.Count == 0 || l.Count == 0) return double.NaN;
            double wins = 0;
            foreach (var a in h)
                foreach (var b in l)
                    wins += a > b ? 1.0 : a == b ? 0.5 : 0.0;
            return wins / ((double)h.Count * l.Count);
        }

        private static string FormatOpenSetConfidence(double value, ConfidenceMeasure measure) =>
            measure == ConfidenceMeasure.DecisionMargin && double.IsNaN(value)
                ? "unavailable"
                : value.ToString("F2", CultureInfo.InvariantCulture);

        private static double Median(IEnumerable<double> values)
        {
            var s = values.OrderBy(v => v).ToList();
            if (s.Count == 0) return double.NaN;
            return s.Count % 2 == 1 ? s[s.Count / 2] : (s[s.Count / 2 - 1] + s[s.Count / 2]) / 2.0;
        }

        private static void ComputePrimaryMetrics(Report report, List<CellPrediction> all, List<string> labels, int repeats)
        {
            var idx = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < labels.Count; i++) idx[labels[i]] = i;

            report.PredictionsTotal = all.Count;
            report.EvaluatedCells = all.Select(p => p.RunName).Distinct(RunIdentity.Comparer).Count();

            // Confusion POOLED over every repeat. Using repeat 0 alone would rest claims about the error structure
            // on a handful of errors; pooling uses all of them. It counts predictions (cells x repeats), so the
            // matrix is labelled as such and the binomial CI is taken from a single pass instead (see below).
            var cm = new int[labels.Count, labels.Count];
            foreach (var p in all)
            {
                if (!idx.TryGetValue(p.TrueLabel ?? "", out int ti)) continue;
                if (!idx.TryGetValue(p.PredictedLabel ?? "", out int pi)) continue;
                cm[ti, pi]++;
            }
            report.Confusion = cm;
            report.Accuracy = all.Count > 0 ? (double)all.Count(p => p.Correct) / all.Count : 0;
            // Coverage and the accuracy over every eligible prediction count the attempts that got no call as well.
            var noCall = report.Unclassified.Where(p => p.TrueClassInReference).ToList();
            report.UnclassifiedTotal = noCall.Count;
            int attempted = all.Count + noCall.Count;
            report.Coverage = attempted > 0 ? (double)all.Count / attempted : 1.0;
            report.AccuracyOverEligible = attempted > 0 ? (double)all.Count(p => p.Correct) / attempted : 0;
            report.SinglePassUnclassified = noCall.Count(p => p.Repeat == 0);

            // Wilson score interval on ONE pass = one vote per cell, so n is the number of independent cells.
            var single = all.Where(p => p.Repeat == 0).ToList();
            report.SinglePassTotal = single.Count;
            report.SinglePassCorrect = single.Count(p => p.Correct);
            if (report.SinglePassTotal > 0)
            {
                report.SinglePassAccuracy = (double)report.SinglePassCorrect / report.SinglePassTotal;
                report.SinglePassAccuracyOverEligible = (double)report.SinglePassCorrect / (report.SinglePassTotal + report.SinglePassUnclassified);
                var (lo, hi) = WilsonInterval(report.SinglePassCorrect, report.SinglePassTotal);
                report.SinglePassCiLow = lo;
                report.SinglePassCiHigh = hi;
            }

            var perClass = new List<ClassMetrics>();
            double recallSum = 0;
            for (int i = 0; i < labels.Count; i++)
            {
                int tp = cm[i, i];
                int support = 0, predicted = 0;
                for (int j = 0; j < labels.Count; j++) { support += cm[i, j]; predicted += cm[j, i]; }
                double precision = predicted > 0 ? (double)tp / predicted : 0;
                double recall = support > 0 ? (double)tp / support : 0;
                double f1 = (precision + recall) > 0 ? 2 * precision * recall / (precision + recall) : 0;
                recallSum += recall;
                perClass.Add(new ClassMetrics { Label = labels[i], Support = support, Precision = precision, Recall = recall, F1 = f1 });
            }
            report.PerClass = perClass;
            // Over the classes that have a judged cell: the others have no recall.
            int judged = perClass.Count(c => c.Support > 0);
            report.BalancedAccuracy = judged > 0 ? recallSum / judged : 0;

            // Across-repeat spread = how much the score moves when the fold partition is reshuffled. This is NOT
            // sampling uncertainty and must never be divided by sqrt(repeats) and called a CI.
            var accs = new List<double>();
            for (int r = 0; r < repeats; r++)
            {
                var rep = all.Where(p => p.Repeat == r).ToList();
                if (rep.Count > 0) accs.Add((double)rep.Count(p => p.Correct) / rep.Count);
            }
            report.RepeatAccuracies = accs;
            if (accs.Count > 1)
            {
                double mean = accs.Average();
                report.FoldPartitionSd = Math.Sqrt(accs.Sum(a => (a - mean) * (a - mean)) / (accs.Count - 1));
            }
        }

        /// <summary>
        /// Wilson score interval for a binomial proportion: the honest 95% CI for k successes in n independent
        /// trials. Preferred over the normal approximation, which misbehaves badly near p=1 (as here).
        /// </summary>
        private static (double lo, double hi) WilsonInterval(int successes, int n, double z = 1.96)
        {
            if (n <= 0) return (0, 0);
            double p = (double)successes / n;
            double z2 = z * z;
            double denom = 1.0 + z2 / n;
            double centre = (p + z2 / (2.0 * n)) / denom;
            double half = (z / denom) * Math.Sqrt(p * (1 - p) / n + z2 / (4.0 * (double)n * n));
            return (Math.Max(0, centre - half), Math.Min(1, centre + half));
        }

        /// <summary>
        /// Reviewer-requested uncertainty quantification: re-classify each held-out cell using many random subsets
        /// of the measured proteins and report how often the calls agree. Unlike the softmax confidence (which is a
        /// RELATIVE quantity that shrinks toward 1/N as classes are added), this is an empirical per-cell stability.
        /// </summary>
        private static void RunSubsetStability(
            RunCache cache,
            Dictionary<string, string> labelMap,
            Dictionary<string, List<string>> byClass,
            Options options,
            Report report,
            IProgress<string> progress,
            CancellationToken cancel)
        {
            var rng = new Random(options.Seed + 977);

            // One leak-free stratified split (fold 0 of a fresh partition) so the reference never sees the test cells.
            var folds = StratifiedFolds(byClass, options.Folds, new Random(options.Seed));
            var perRunCalls = new Dictionary<string, List<string>>(RunIdentity.Comparer);

            for (int f = 0; f < folds.Count; f++)
            {
                var testRuns = folds[f];
                if (testRuns.Count == 0) continue;
                // Subset stability must use the SAME scorer the report is branded with, or the "uncertainty" figure
                // silently measures a different classifier than everything else in the report.
                var db = BuildReference(cache, Without(labelMap, testRuns));
                var classifier = AppClassifier(db, options);
                if (classifier == null) continue;
                var classes = new HashSet<string>(db.CellTypeProfiles.Keys, StringComparer.OrdinalIgnoreCase);

                foreach (var run in testRuns)
                {
                    cancel.ThrowIfCancellationRequested();
                    if (!classes.Contains(labelMap[run])) continue;   // the only cell of its condition: no call can be right
                    // By gene name, so that the subsets do not depend on the order in which the runs were imported.
                    var full = cache.Of(run).OrderBy(kv => kv.Key, StringComparer.Ordinal).ToList();
                    if (full.Count == 0) continue;
                    var calls = new List<string>();

                    for (int s = 0; s < options.SubsetRepeats; s++)
                    {
                        // Random subset of the measured proteins: "what if we'd measured only these?"
                        var subset = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
                        foreach (var kv in full)
                            if (rng.NextDouble() < options.SubsetFraction) subset[kv.Key] = kv.Value;

                        if (subset.Count < 10) continue;

                        var top = classifier.PredictCellType(subset, null, null, null)?.TopCellType;
                        if (!string.IsNullOrEmpty(top)) calls.Add(top);
                    }

                    if (calls.Count > 0) perRunCalls[run] = calls;
                }
                progress?.Report($"  subset fold {f + 1}/{folds.Count}");
            }

            foreach (var kv in perRunCalls)
            {
                var calls = kv.Value;
                var modal = calls.GroupBy(c => c, StringComparer.OrdinalIgnoreCase).OrderByDescending(g => g.Count()).First();
                report.SubsetStability[kv.Key] = (double)modal.Count() / calls.Count;

                string trueLabel = labelMap.TryGetValue(kv.Key, out var t) ? t : "";
                int hits = calls.Count(c => string.Equals(c, trueLabel, StringComparison.OrdinalIgnoreCase));
                report.SubsetAccuracy[kv.Key] = (double)hits / calls.Count;
            }
        }

        // ---------------------------------------------------------------------------------------------------------

        /// <summary>Per-cell CSV: the durable artefact every figure derives from (confusion, curve, ROC, calibration).</summary>
        public static void WritePerCellCsv(Report report, string path)
        {
            var sb = new StringBuilder();
            var labels = report.Labels;

            // The confidence column is named after what it is: a probability, the Profile method's decision margin (with
            // the called class's correlation beside it), or a candidate's score; never a margin under a probability's name.
            bool margin = report.Measure == ConfidenceMeasure.DecisionMargin;
            sb.Append("run,true_label,predicted_label,correct,repeat,fold,").Append(CsvColumn(report.Measure))
              .Append(margin ? ",top_assignment_score" : "")
              .Append(",detected_genes,subset_stability,subset_accuracy");
            foreach (var l in labels) sb.Append(",score_").Append(Sanitize(l));
            // How the calls were made, the same in every row but for whether the reference held the cell's own condition.
            sb.AppendLine(",true_class_in_reference,folds,repeats,seed,channel_weights");
            string made = string.Create(CultureInfo.InvariantCulture, $",{report.Folds},{report.Repeats},{report.Seed},") + TextEscape.CsvField(report.ChannelWeights);

            // Every attempted cell has a row: one that got no call has a blank predicted label and blank scores.
            foreach (var p in report.PerCell.Concat(report.Unclassified))
            {
                sb.Append(TextEscape.CsvField(p.RunName)).Append(',')
                  .Append(TextEscape.CsvField(p.TrueLabel)).Append(',')
                  .Append(TextEscape.CsvField(p.PredictedLabel)).Append(',')
                  .Append(p.Correct ? "1" : "0").Append(',')
                  .Append(p.Repeat.ToString(CultureInfo.InvariantCulture)).Append(',')
                  .Append(p.Fold.ToString(CultureInfo.InvariantCulture)).Append(',')
                  .Append((margin || p.Unclassified) && double.IsNaN(p.Confidence) ? "" : p.Confidence.ToString("R", CultureInfo.InvariantCulture)).Append(',');
                if (margin)
                    sb.Append(double.IsNaN(p.TopScore) ? "" : p.TopScore.ToString("R", CultureInfo.InvariantCulture)).Append(',');
                sb.Append(p.DetectedGenes.ToString(CultureInfo.InvariantCulture)).Append(',')
                  .Append(report.SubsetStability.TryGetValue(p.RunName ?? "", out var st) ? st.ToString("R", CultureInfo.InvariantCulture) : "")
                  .Append(',')
                  .Append(report.SubsetAccuracy.TryGetValue(p.RunName ?? "", out var sa) ? sa.ToString("R", CultureInfo.InvariantCulture) : "");

                foreach (var l in labels)
                    sb.Append(',').Append(p.ClassScores.TryGetValue(l, out var v) ? v.ToString("R", CultureInfo.InvariantCulture) : "");
                sb.Append(',').Append(p.TrueClassInReference ? "1" : "0").AppendLine(made);
            }

            File.WriteAllText(path, sb.ToString(), Encoding.UTF8);
        }

        /// <summary>A share as a percentage with a decimal point on every machine, for the texts, the HTML and the CSV alike.</summary>
        internal static string Pct(double v, int decimals) => (v * 100).ToString("F" + decimals, CultureInfo.InvariantCulture) + "%";

        /// <summary>Human-readable summary: confusion matrix, per-class metrics, learning curve, stability.</summary>
        public static string FormatSummary(Report r)
        {
            var sb = new StringBuilder();
            sb.AppendLine($"Scorer          : {r.ScorerName}");
            if (r.Measure == ConfidenceMeasure.DecisionMargin)
                sb.AppendLine("Decision margin is the gap between the two highest correlations. Cells with no runner-up do not enter the margin summaries.");
            if (!string.IsNullOrEmpty(r.StressDescription))
                sb.AppendLine($"Stress test     : {r.StressDescription}");
            sb.AppendLine("                  (scored WITHOUT key markers, priors or cell-type exclusions: the live app");
            sb.AppendLine("                   applies those if configured, so this measures the unaided classifier)");
            if (r.ChannelWeights.Length > 0)
                sb.AppendLine($"Channel weights : {r.ChannelWeights}, as the program uses for your cells");
            var silentChannels = ChannelStats(r).Where(s => s.TotalCells > 0 && s.FlatCells == s.TotalCells).Select(s => s.Name).ToList();
            if (silentChannels.Count > 0)
                sb.AppendLine($"Silent channels : {string.Join(", ", silentChannels)} (as good as the same for every class in every cell; the calls rest on the others)");
            if (r.DescribeSplit() is string split)
                sb.AppendLine($"Cross-validation: {split}");
            sb.AppendLine($"Cells in scope  : {r.TotalCells}   evaluated: {r.EvaluatedCells}   predictions: {r.PredictionsTotal}");
            sb.AppendLine($"Classes         : {r.Labels.Count} ({string.Join(", ", r.Labels)})");
            int uncalled = r.TotalCells - r.EvaluatedCells - r.CellsWithoutTheirClass.Count;
            if (uncalled > 0)
                sb.AppendLine($"  !! {uncalled} cell(s) produced no prediction; the accuracies among classified predictions leave them out, coverage and the accuracies over eligible predictions count them.");
            if (r.DescribeCellsWithoutTheirClass() is string alone)
                sb.AppendLine($"  !! {alone}");
            sb.AppendLine();

            if (r.UnclassifiedTotal > 0)
            {
                // Some attempted predictions got no call: coverage, accuracy among classified and accuracy over every
                // eligible prediction are three different numbers, so each is printed.
                int attempted = r.PredictionsTotal + r.UnclassifiedTotal;
                sb.AppendLine($"Coverage                             : {Pct(r.Coverage, 2)}   [{r.PredictionsTotal} of {attempted} attempted predictions got a call; {r.UnclassifiedTotal} got none]");
                sb.AppendLine($"Accuracy over every eligible prediction : {Pct(r.AccuracyOverEligible, 2)}");
                sb.AppendLine($"Accuracy among classified (pooled over {r.RepeatAccuracies.Count} repeats) : {Pct(r.Accuracy, 2)}   [{r.PredictionsTotal} predictions]");
            }
            else
                sb.AppendLine($"Accuracy (pooled over {r.RepeatAccuracies.Count} repeats) : {Pct(r.Accuracy, 2)}   [{r.PredictionsTotal} predictions]");
            sb.AppendLine($"Balanced accuracy                    : {Pct(r.BalancedAccuracy, 2)}");
            sb.AppendLine();
            sb.AppendLine("Uncertainty (binomial on independent cells, NOT on repeats):");
            sb.AppendLine($"  single CV pass : {Pct(r.SinglePassAccuracy, 2)}  ({r.SinglePassCorrect}/{r.SinglePassTotal})  Wilson 95% CI [{Pct(r.SinglePassCiLow, 1)}, {Pct(r.SinglePassCiHigh, 1)}]");
            if (r.SinglePassUnclassified > 0)
                sb.AppendLine($"                   over every eligible cell: {Pct(r.SinglePassAccuracyOverEligible, 2)}  ({r.SinglePassCorrect}/{r.SinglePassTotal + r.SinglePassUnclassified}; {r.SinglePassUnclassified} got no call)");
            if (r.LoocvAccuracy.HasValue)
                sb.AppendLine($"  LOOCV          : {Pct(r.LoocvAccuracy.Value, 2)}  ({r.LoocvCorrect}/{r.LoocvTotal})  Wilson 95% CI [{Pct(r.LoocvCiLow, 1)}, {Pct(r.LoocvCiHigh, 1)}]");
            if (r.LoocvUnclassified.Count > 0)
                sb.AppendLine($"                   over every eligible cell: {Pct(r.LoocvAccuracyOverEligible ?? 0, 2)}  ({r.LoocvCorrect}/{r.LoocvTotal + r.LoocvUnclassified.Count}; {r.LoocvUnclassified.Count} got no call)");
            if (r.LeaveOnePlateOutAccuracy.HasValue)
            {
                sb.AppendLine($"  leave plate out: {Pct(r.LeaveOnePlateOutAccuracy.Value, 2)}  ({r.LeaveOnePlateOutCorrect}/{r.LeaveOnePlateOutTotal})  Wilson 95% CI [{Pct(r.LeaveOnePlateOutCiLow, 1)}, {Pct(r.LeaveOnePlateOutCiHigh, 1)}]");
                sb.AppendLine($"                   (reference from the other {r.PlateCount - 1} of {r.PlateCount} plates only; the lines above draw it from every plate, the scored cell's own included)");
                if (r.LeaveOnePlateOutUnclassified.Count > 0)
                {
                    int eligible = r.LeaveOnePlateOutTotal + r.LeaveOnePlateOutUnclassified.Count;
                    sb.AppendLine($"                   over every eligible cell: {Pct((double)r.LeaveOnePlateOutCorrect / eligible, 2)}  ({r.LeaveOnePlateOutCorrect}/{eligible}; {r.LeaveOnePlateOutUnclassified.Count} got no call)");
                }
            }
            else if (r.LeaveOnePlateOutNote != null)
                sb.AppendLine($"  leave plate out: {r.LeaveOnePlateOutNote}");
            if (r.RepeatAccuracies.Count > 1)
                sb.AppendLine($"  fold-partition SD across {r.RepeatAccuracies.Count} repeats: {Pct(r.FoldPartitionSd, 2)}  (reshuffle stability, NOT a CI on accuracy)");
            if (r.DescribeLearnedWeights() is string learned)
                sb.AppendLine($"  with learned channel weights : {learned}");
            sb.AppendLine();

            sb.AppendLine("Confusion matrix (rows = true, cols = predicted; counts PREDICTIONS pooled over repeats):");
            int w = Math.Max(8, r.Labels.Max(l => l.Length) + 1);
            sb.Append("".PadRight(w));
            foreach (var l in r.Labels) sb.Append(l.PadLeft(w));
            sb.AppendLine();
            for (int i = 0; i < r.Labels.Count; i++)
            {
                sb.Append(r.Labels[i].PadRight(w));
                for (int j = 0; j < r.Labels.Count; j++) sb.Append(r.Confusion[i, j].ToString().PadLeft(w));
                sb.AppendLine();
            }
            sb.AppendLine();

            sb.AppendLine("Per-class metrics:");
            sb.AppendLine($"  {"class".PadRight(w)}{"support",9}{"precision",11}{"recall",9}{"F1",9}");
            foreach (var c in r.PerClass)
                sb.AppendLine(c.Support == 0 ? $"  {c.Label.PadRight(w)}{0,9}{"n/a",11}{"n/a",9}{"n/a",9}"
                    : $"  {c.Label.PadRight(w)}{c.Support,9}{Pct(c.Precision, 1),11}{Pct(c.Recall, 1),9}{Pct(c.F1, 1),9}");
            sb.AppendLine();

            if (r.LearningCurve.Count > 0)
            {
                sb.AppendLine($"Learning curve (reference cells/class -> accuracy; {r.LearningCurveRepeats} random draws of each size):");
                foreach (var p in r.LearningCurve)
                    sb.AppendLine($"  k={p.ReferenceCellsPerClass,-3} {Pct(p.Accuracy, 1),7}   ({p.Evaluated} predictions" +
                                  (p.Unclassified > 0 ? $"; {p.Unclassified} got no call, {Pct(p.AccuracyOverEligible, 1)} over every cell)" : ")"));
                sb.AppendLine();
            }

            if (r.OpenSet.Count > 0)
            {
                sb.AppendLine("Each class left out of the reference, its cells scored anyway:");
                sb.AppendLine("  (AUROC = chance a known cell scores above a left-out cell; 0.5 = no separation)");
                foreach (var o in r.OpenSet)
                {
                    // Only a probability has a share above 0.9.
                    string above = o.Measure == ConfidenceMeasure.Probability
                        ? string.Create(CultureInfo.InvariantCulture, $" | above 0.9: {o.ShareAbove09 * 100:F0}%")
                        : "";
                    string median = FormatOpenSetConfidence(o.MedianConfidence, o.Measure);
                    string auroc = FormatOpenSetConfidence(o.AurocByConfidence, o.Measure);
                    string correlation = o.Measure == ConfidenceMeasure.AssignmentScore
                        ? ""
                        : string.Create(CultureInfo.InvariantCulture, $", by best raw correlation {o.AurocByBestCorrelation:F2}");
                    sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
                        $"  {o.LeftOut,-10} {o.Cells,3} cells called {string.Join(", ", o.CalledAs.Select(kv => $"{kv.Key} {kv.Value}"))}" +
                        $" | median {Phrase(o.Measure)} {median}{above}" +
                        $" | AUROC by {Phrase(o.Measure)} {auroc}{correlation}"));
                }
                sb.AppendLine();
            }

            if (r.SubsetStability.Count > 0)
            {
                var vals = r.SubsetStability.Values.ToList();
                var accs = r.SubsetAccuracy.Values.ToList();
                sb.AppendLine($"Protein-subset resampling (uncertainty quantification; {r.SubsetRepeats} random subsets of {Pct(r.SubsetFraction, 0)} of each cell's proteins):");
                sb.AppendLine($"  cells assessed        : {vals.Count}");
                sb.AppendLine($"  mean modal agreement  : {Pct(vals.Average(), 1)}   (min {Pct(vals.Min(), 1)})");
                sb.AppendLine($"  mean subset accuracy  : {Pct(accs.Average(), 1)}");
                sb.AppendLine($"  fully stable cells    : {vals.Count(v => v >= 0.999)}/{vals.Count}");
                sb.AppendLine();
            }

            foreach (var warn in r.Warnings) sb.AppendLine($"WARNING: {warn}");

            return sb.ToString();
        }

        /// <summary>
        /// Diagnostic: how much does each of the four metrics ACTUALLY contribute to the decision?
        ///
        /// Standard turns each raw metric into a softmax probability across classes and averages the four. A channel whose
        /// softmax is (near-)uniform contributes a constant ~1/N to every class: it cannot discriminate at all, yet it
        /// still absorbs 25% of the composite and dilutes the channels that do work. QScore first divides each channel by
        /// its own spread over the classes, so there the spread says nothing about a channel's voice.
        /// </summary>
        public sealed class ChannelStat
        {
            public string Name { get; set; } = string.Empty;
            public double MeanSpread { get; set; }
            public double MaxSpread { get; set; }
            public int FlatCells { get; set; }
            public int TotalCells { get; set; }
            public double StandaloneAccuracy { get; set; }
            /// <summary>Uniform in essentially every cell: contributes a constant and cannot move the argmax.</summary>
            public bool IsInert => MeanSpread < 0.01;
        }

        /// <summary>
        /// Structured per-channel contribution: the data behind the "feature strength" figure, from the first pass.
        /// </summary>
        public static List<ChannelStat> ChannelStats(Report report)
        {
            var result = new List<ChannelStat>();
            var single = report.PerCell.Where(p => p.Repeat == 0 && HasFourChannels(p)).ToList();
            if (single.Count == 0) return result;

            var spread = new List<double>[4];
            var correct = new int[4];
            for (int i = 0; i < 4; i++) spread[i] = new List<double>();

            foreach (var p in single)
            {
                var classes = p.RawMetrics.Keys.ToArray();
                var probs = ChannelProbabilities(p, classes, report.IsQuantitativeScorer);
                for (int m = 0; m < 4; m++)
                {
                    spread[m].Add(probs[m].Max() - probs[m].Min());
                    int argmax = 0;
                    for (int i = 1; i < probs[m].Length; i++) if (probs[m][i] > probs[m][argmax]) argmax = i;
                    if (string.Equals(classes[argmax], p.TrueLabel, StringComparison.OrdinalIgnoreCase)) correct[m]++;
                }
            }

            for (int m = 0; m < 4; m++)
                result.Add(new ChannelStat
                {
                    Name = report.ChannelNames[m],
                    MeanSpread = spread[m].Average(),
                    MaxSpread = spread[m].Max(),
                    FlatCells = spread[m].Count(x => x < 0.01),
                    TotalCells = spread[m].Count,
                    StandaloneAccuracy = (double)correct[m] / single.Count
                });
            return result;
        }

        public static string AnalyzeChannels(Report report)
        {
            var stats = ChannelStats(report);
            if (stats.Count == 0) return "(no per-cell raw metrics captured)";

            double uniform = 1.0 / report.Labels.Count;
            var sb = new StringBuilder();
            string F(double v, string format) => v.ToString(format, CultureInfo.InvariantCulture);
            sb.AppendLine($"Per-channel contribution ({stats[0].TotalCells} cells, {report.Labels.Count} classes, uniform = {F(uniform, "F3")}):");
            if (report.IsQuantitativeScorer)
            {
                sb.AppendLine($"  {"channel",-14}{"standalone acc",16}{"tied cells",12}");
                foreach (var s in stats)
                    sb.AppendLine($"  {s.Name,-14}{Pct(s.StandaloneAccuracy, 1),16}{$"{s.FlatCells}/{s.TotalCells}",12}");
                sb.AppendLine();
                sb.AppendLine("  Each channel is scaled to the same spread over the classes and all four are added with equal weight.");
                sb.AppendLine("  tied = the channel had the same value for every class in that cell: it is left out there.");
                return sb.ToString();
            }
            sb.AppendLine($"  {"channel",-14}{"mean spread",13}{"max spread",12}{"flat cells",12}{"standalone acc",16}");
            foreach (var s in stats)
                sb.AppendLine($"  {s.Name,-14}{F(s.MeanSpread, "F4"),13}{F(s.MaxSpread, "F4"),12}" +
                              $"{$"{s.FlatCells}/{s.TotalCells}",12}{Pct(s.StandaloneAccuracy, 1),16}");
            sb.AppendLine();
            sb.AppendLine("  spread = max(prob) - min(prob) across classes. ~0 means the channel is uniform:");
            sb.AppendLine("  it adds a constant to every class and cannot discriminate, while still taking a full share.");
            return sb.ToString();
        }

        /// <summary>
        /// Sweeps every non-empty subset of the four channels over ALL predictions, re-deriving the engine's
        /// composite from the raw metrics it already exposed. Answers "which channels actually carry the decision?"
        /// NOTE: picking the best subset post-hoc on the same cells is a selection effect: treat as DIAGNOSTIC,
        /// not as a validated accuracy for that subset.
        /// </summary>
        public static string AnalyzeChannelCombinations(Report report)
        {
            // The text of the sweep ChannelCombinations computes, which the report's chart draws too.
            var rows = ChannelCombinations(report);
            if (rows.Count == 0) return "(no raw metrics captured)";
            var cache = report.PerCell.Where(HasFourChannels).ToList();   // the predictions the sweep counts

            var sb = new StringBuilder();
            sb.AppendLine($"Channel-combination sweep over ALL {cache.Count} predictions (DIAGNOSTIC: post-hoc selection):");
            sb.AppendLine($"  {"channels",-46}{"accuracy",10}{"correct",10}");
            foreach (var r in rows.OrderByDescending(r => r.Accuracy))
                sb.AppendLine($"  {string.Join("+", r.ChannelList),-46}{Pct(r.Accuracy, 2),10}{r.Correct,10}");
            sb.AppendLine();
            sb.AppendLine($"  (full set = the scorer being evaluated: {report.ScorerName})");
            return sb.ToString();
        }

        public sealed class ComboStat
        {
            /// <summary>The channels of the combination, in channel order.</summary>
            public IReadOnlyList<string> ChannelList { get; set; } = Array.Empty<string>();
            public string Channels { get; set; } = string.Empty;
            public int ChannelCount { get; set; }
            public double Accuracy { get; set; }
            public int Correct { get; set; }
            public int Total { get; set; }
            public bool IsFullSet { get; set; }
        }

        /// <summary>
        /// True for a prediction the channel figures count: one with the four channel values of Standard or QScore (a candidate
        /// score has one), scored against a reference that held its class.
        /// </summary>
        private static bool HasFourChannels(CellPrediction p) => p.TrueClassInReference && p.RawMetrics.Count > 0 && p.RawMetrics.Values.All(v => v.Length >= 4);

        /// <summary>Structured channel-combination sweep: the data behind the ablation figure and the text above. Diagnostic
        /// only: the best subset is chosen post-hoc, so it is not a validated accuracy for that subset.</summary>
        public static List<ComboStat> ChannelCombinations(Report report)
        {
            var result = new List<ComboStat>();
            var preds = report.PerCell.Where(HasFourChannels).ToList();
            if (preds.Count == 0) return result;

            string[] names = report.ChannelNames;
            var cache = preds.Select(p =>
            {
                var classes = p.RawMetrics.Keys.ToArray();
                return (classes, probs: ChannelProbabilities(p, classes, report.IsQuantitativeScorer), p.TrueLabel);
            }).ToList();

            for (int mask = 1; mask < 16; mask++)
            {
                int correct = 0;
                foreach (var (classes, probs, trueLabel) in cache)
                {
                    int argmax = FuseArgmax(probs, mask, classes.Length, report.IsQuantitativeScorer);
                    if (string.Equals(classes[argmax], trueLabel, StringComparison.OrdinalIgnoreCase)) correct++;
                }
                var channels = Enumerable.Range(0, 4).Where(m => (mask & (1 << m)) != 0).Select(m => names[m]).ToArray();
                result.Add(new ComboStat
                {
                    ChannelList = channels,
                    Channels = string.Join(" + ", channels),
                    ChannelCount = channels.Length,
                    Accuracy = (double)correct / cache.Count,
                    Correct = correct,
                    Total = cache.Count,
                    IsFullSet = mask == 15
                });
            }
            return result;
        }

        /// <summary>
        /// Learns QScore's channel weights by an INNER CV inside the training set.
        ///
        /// Learning them on the training cells directly is optimistically biased: those cells BUILT the reference, so
        /// a channel that memorises them looks perfect (measured: the shipped Specificity channel scores 100% on
        /// train vs 93.3% on held-out cells, earning an undeserved full-strength veto). An inner CV scores each
        /// training cell against a reference built WITHOUT it, so the weights reflect generalisation.
        /// Leak-free: the outer test fold plays no part.
        /// </summary>
        private static double[] LearnChannelWeights(RunCache cache, Dictionary<string, string> trainMap,
            Options options, int seedSalt)
        {
            var innerByClass = CellsByClass(trainMap);
            var innerFolds = StratifiedFolds(innerByClass, options.Folds, new Random(options.Seed * 101 + seedSalt));

            var correct = new int[4];
            int n = 0, classCount = innerByClass.Count;

            foreach (var innerTest in innerFolds)
            {
                if (innerTest.Count == 0) continue;
                var db = BuildReference(cache, Without(trainMap, innerTest));
                if (db == null || db.CellTypeProfiles.Count < 2) continue;
                var scorer = new QuantitativeCellTypeScorer(db);   // equal voice while measuring

                foreach (var run in innerTest)
                {
                    var ab = cache.Of(run);
                    if (ab.Count == 0) continue;
                    var r = scorer.Score(ab);
                    if (r.Channels.Count == 0) continue;
                    n++;
                    for (int m = 0; m < 4; m++)
                    {
                        var best = r.Channels.OrderByDescending(kv => kv.Value[m]).First().Key;
                        if (string.Equals(best, trainMap[run], StringComparison.OrdinalIgnoreCase)) correct[m]++;
                    }
                }
            }

            var w = new double[4];
            if (n == 0) { for (int m = 0; m < 4; m++) w[m] = 1; return w; }
            double chance = 1.0 / Math.Max(2, classCount);
            for (int m = 0; m < 4; m++)
                w[m] = Math.Max(0.0, ((double)correct[m] / n - chance) / (1.0 - chance));
            return w;
        }

        /// <summary>
        /// Fuses the selected channels the way the SCORER BEING EVALUATED fuses them, and returns the winning class
        /// index. Standard averages the per-channel softmaxes (an arithmetic mean, so a uniform channel dilutes the
        /// decision toward 1/N); QScore LOG-POOLS them at equal weights (a product of experts, so a uniform channel
        /// contributes a constant that cancels on renormalisation). The full set is therefore the scorer itself.
        /// </summary>
        private static int FuseArgmax(double[][] probs, int mask, int classCount, bool quant)
        {
            var agg = new double[classCount];
            for (int m = 0; m < 4; m++)
            {
                if ((mask & (1 << m)) == 0) continue;
                for (int i = 0; i < classCount; i++)
                    agg[i] += quant ? QuantitativeCellTypeScorer.PoolTerm(probs[m][i]) : probs[m][i];
            }
            int argmax = 0;
            for (int i = 1; i < agg.Length; i++) if (agg[i] > agg[argmax]) argmax = i;
            return argmax;
        }

        /// <summary>
        /// Each channel's probabilities over <paramref name="classes"/> for one scored cell, computed by the scorer's own
        /// code: QScore's spread-standardised softmax (a channel without spread counts as uniform here, which leaves
        /// every comparison as the scorer's skip does), or the Standard predictor's four softmaxes at its temperatures.
        /// </summary>
        private static double[][] ChannelProbabilities(CellPrediction p, string[] classes, bool quant)
        {
            if (!quant)
                return CellTypePredictor.ChannelProbabilities(
                    classes.Select(c => p.RawMetrics[c][0]).ToList(), classes.Select(c => p.RawMetrics[c][1]).ToList(),
                    classes.Select(c => p.RawMetrics[c][2]).ToList(), classes.Select(c => p.RawMetrics[c][3]).ToList());

            var probs = new double[4][];
            for (int m = 0; m < 4; m++)
                probs[m] = QuantitativeCellTypeScorer.StandardisedSoftmax(classes.Select(c => p.RawMetrics[c][m]).ToArray(), out _)
                           ?? Enumerable.Repeat(1.0 / classes.Length, classes.Length).ToArray();
            return probs;
        }

        private static string Sanitize(string s) => (s ?? "").Replace(",", "_").Replace("\"", "");
    }
}
