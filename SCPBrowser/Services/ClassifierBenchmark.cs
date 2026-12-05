using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using static SCPBrowser.Services.ClassifierEvaluationService;

namespace SCPBrowser.Services
{
    /// <summary>
    /// The classification benchmark, run headless with the app's own evaluation code: each scorer under each regime
    /// (full depth, shallow or partial query, small reference), written as one CSV. Nothing is persisted: every
    /// reference is built in memory by <see cref="ClassifierEvaluationService"/>.
    /// </summary>
    public static class ClassifierBenchmark
    {
        /// <summary>The scorers the benchmark can run.</summary>
        public enum Scorer
        {
            /// <summary>QScore at equal channel weights, as live classification runs it.</summary>
            QScore,
            /// <summary>The Standard 4-metric scorer.</summary>
            Standard
        }

        /// <summary>
        /// One stress regime. With <see cref="ReferenceCellsPerClass"/> set, the reference is built from that many cells
        /// per class in each of <see cref="Draws"/> draws and every other cell is scored; otherwise every cell is scored
        /// leave-one-out against all the others. <see cref="Cut"/> and <see cref="Fraction"/> cut each scored cell; a
        /// random cut is drawn <see cref="CutDraws"/> times per cell (with different seeds).
        /// <see cref="ReviewQScorePercent"/> is the value measured for QScore by the Python port of the review, if any.
        /// </summary>
        public sealed record Regime(string Name, int? ReferenceCellsPerClass = null, int Draws = 1,
            QueryCutMode Cut = QueryCutMode.None, double Fraction = 1.0, int CutDraws = 1, double? ReviewQScorePercent = null);

        /// <summary>The regimes of the review's table "Measured baseline", in its order, with its QScore values.</summary>
        public static IReadOnlyList<Regime> ReviewRegimes { get; } = new[]
        {
            new Regime("Leave-one-out, full depth", ReviewQScorePercent: 100.0),
            new Regime("Query keeps its top 50% most abundant proteins", Cut: QueryCutMode.Top, Fraction: 0.50, ReviewQScorePercent: 86.7),
            new Regime("Query keeps its top 25%", Cut: QueryCutMode.Top, Fraction: 0.25, ReviewQScorePercent: 78.9),
            new Regime("Random half of the query proteins", Cut: QueryCutMode.Random, Fraction: 0.50, CutDraws: 5, ReviewQScorePercent: 95.1),
            new Regime("Reference of 5 cells per class", ReferenceCellsPerClass: 5, Draws: 30, ReviewQScorePercent: 93.4),
            new Regime("Reference of 3 cells per class", ReferenceCellsPerClass: 3, Draws: 30, ReviewQScorePercent: 91.8),
            new Regime("Reference of 2 cells per class", ReferenceCellsPerClass: 2, Draws: 30, ReviewQScorePercent: 88.0),
            new Regime("Reference of 1 cell per class", ReferenceCellsPerClass: 1, Draws: 40, ReviewQScorePercent: 79.9),
            new Regime("2 reference cells, query top 25%", ReferenceCellsPerClass: 2, Draws: 30, Cut: QueryCutMode.Top, Fraction: 0.25, ReviewQScorePercent: 66.0),
            new Regime("3 reference cells, query top 10%", ReferenceCellsPerClass: 3, Draws: 30, Cut: QueryCutMode.Top, Fraction: 0.10, ReviewQScorePercent: 61.3),
            new Regime("Full reference, query top 5%", Cut: QueryCutMode.Top, Fraction: 0.05, ReviewQScorePercent: 71.1),
        };

        /// <summary>One line of the benchmark: a scorer under a regime.</summary>
        public sealed class Row
        {
            public Scorer Scorer { get; init; }
            public Regime Regime { get; init; }
            public int Predictions { get; init; }
            public int Correct { get; init; }
            /// <summary>Cells the Standard scorer could not score (more detected genes than the reference holds).</summary>
            public int Skipped { get; init; }
            public double AccuracyPercent => Predictions > 0 ? 100.0 * Correct / Predictions : double.NaN;
            /// <summary>The review's port value for this regime, for QScore rows only.</summary>
            public double? ReviewPercent => Scorer == Scorer.QScore ? Regime.ReviewQScorePercent : null;
        }

        /// <summary>
        /// Runs every scorer under every regime on the cells whose condition is in <paramref name="classes"/>.
        /// </summary>
        public static List<Row> Run(ProteomicsData data, IEnumerable<string> classes, IEnumerable<Regime> regimes,
            IEnumerable<Scorer> scorers, int seed = 42, IProgress<string> progress = null)
        {
            var include = new HashSet<string>(classes, StringComparer.OrdinalIgnoreCase);
            var rows = new List<Row>();
            foreach (var scorer in scorers)
                foreach (var regime in regimes)
                {
                    progress?.Report($"{scorer}: {regime.Name}...");
                    rows.Add(RunOne(data, include, regime, scorer, seed));
                }
            return rows;
        }

        private static Row RunOne(ProteomicsData data, HashSet<string> include, Regime regime, Scorer scorer, int seed)
        {
            int predictions = 0, correct = 0, skipped = 0;
            int cutDraws = regime.Cut == QueryCutMode.Random ? Math.Max(1, regime.CutDraws) : 1;
            for (int draw = 0; draw < cutDraws; draw++)
            {
                var options = new Options
                {
                    IncludeConditions = include,
                    Folds = 5,
                    Repeats = regime.ReferenceCellsPerClass.HasValue ? Math.Max(1, regime.Draws) : 1,
                    Seed = seed + draw,
                    RunLoocv = !regime.ReferenceCellsPerClass.HasValue,
                    LearningCurveSizes = new List<int>(),
                    RunSubsetStability = false,
                    UseQuantitativeScorer = scorer == Scorer.QScore,
                    CalibrateQuantWeights = false,
                    QueryCut = regime.Cut,
                    QueryFraction = regime.Fraction,
                    ReferenceCellsPerClass = regime.ReferenceCellsPerClass,
                };
                var report = ClassifierEvaluationService.Run(data, options);
                if (regime.ReferenceCellsPerClass.HasValue)
                {
                    predictions += report.PerCell.Count;
                    correct += report.PerCell.Count(p => p.Correct);
                }
                else
                {
                    predictions += report.LoocvTotal;
                    correct += report.LoocvCorrect;
                }
                skipped += report.SkippedNGreaterThanN;
            }
            return new Row { Scorer = scorer, Regime = regime, Predictions = predictions, Correct = correct, Skipped = skipped };
        }

        /// <summary>Writes the rows as one CSV (invariant numbers): scorer, regime, the regime's settings, counts, accuracy, the review's value.</summary>
        public static void WriteCsv(IEnumerable<Row> rows, string path)
        {
            static string Q(string s) => "\"" + (s ?? "").Replace("\"", "\"\"") + "\"";
            static string N(double? v) => v.HasValue && !double.IsNaN(v.Value) ? v.Value.ToString("0.0", CultureInfo.InvariantCulture) : "";

            var sb = new StringBuilder();
            sb.AppendLine("scorer,regime,reference_cells_per_class,draws,query_cut,query_fraction,cut_draws,predictions,correct,skipped,accuracy_percent,review_percent,difference_points");
            foreach (var r in rows)
            {
                // Rounded first, and + 0.0 turns a negative zero into "0.0".
                double? difference = r.ReviewPercent.HasValue ? Math.Round(r.AccuracyPercent - r.ReviewPercent.Value, 1) + 0.0 : null;
                sb.Append(r.Scorer).Append(',')
                  .Append(Q(r.Regime.Name)).Append(',')
                  .Append(r.Regime.ReferenceCellsPerClass?.ToString(CultureInfo.InvariantCulture) ?? "all but the scored cell").Append(',')
                  .Append(r.Regime.ReferenceCellsPerClass.HasValue ? r.Regime.Draws.ToString(CultureInfo.InvariantCulture) : "").Append(',')
                  .Append(r.Regime.Cut.ToString().ToLowerInvariant()).Append(',')
                  .Append(r.Regime.Fraction.ToString("0.##", CultureInfo.InvariantCulture)).Append(',')
                  .Append(r.Regime.Cut == QueryCutMode.Random ? r.Regime.CutDraws.ToString(CultureInfo.InvariantCulture) : "").Append(',')
                  .Append(r.Predictions.ToString(CultureInfo.InvariantCulture)).Append(',')
                  .Append(r.Correct.ToString(CultureInfo.InvariantCulture)).Append(',')
                  .Append(r.Skipped.ToString(CultureInfo.InvariantCulture)).Append(',')
                  .Append(N(r.AccuracyPercent)).Append(',')
                  .Append(N(r.ReviewPercent)).Append(',')
                  .Append(N(difference)).AppendLine();
            }
            File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
        }
    }
}
