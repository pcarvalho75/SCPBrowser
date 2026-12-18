using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading.Tasks;
using static SCPBrowser.Services.ClassifierEvaluationService;

namespace SCPBrowser.Services
{
    /// <summary>
    /// The classification benchmark, run headless with the app's own evaluation code: each scorer under each regime
    /// (full depth, shallow or partial query, small reference), and each channel of the two shipped scorers alone,
    /// written as one CSV and one HTML table; plus, for each class left out of the reference, how well known cells
    /// stand apart from it. Nothing is persisted: every reference is built in memory by
    /// <see cref="ClassifierEvaluationService"/>.
    /// </summary>
    public static class ClassifierBenchmark
    {
        /// <summary>The scorers the benchmark runs; each channel of QScore and Standard alone is read from their runs.</summary>
        public enum Scorer
        {
            /// <summary>QScore at equal channel weights, as live classification runs it.</summary>
            QScore,
            /// <summary>The Standard 4-metric scorer.</summary>
            Standard,
            /// <summary>The per-protein log score, a candidate (see <see cref="ProfileScores.PerProteinLog"/>).</summary>
            PerProteinLog,
            /// <summary>The mean of the profile correlation and the per-protein log score, a candidate.</summary>
            ProfileCorrelationAndPerProteinLog,
            /// <summary>The profile correlation alone, scored directly (equal to QScore's first channel alone).</summary>
            ProfileCorrelation
        }

        /// <summary>Channel names of the two shipped scorers, in their order.</summary>
        public static readonly string[] QScoreChannels = { "Spearman (profile correlation)", "Signature rank", "AUROC", "Detection likelihood" };
        public static readonly string[] StandardChannels = { "Spearman", "Specificity", "Enrichment", "Coverage" };

        /// <summary>
        /// One stress regime. With <see cref="ReferenceCellsPerClass"/> set, the reference is built from that many cells
        /// per class in each of <see cref="Draws"/> draws and every other cell is scored; otherwise every cell is scored
        /// leave-one-out against all the others. <see cref="Cut"/> and <see cref="Fraction"/> cut each scored cell; a
        /// random cut is drawn <see cref="CutDraws"/> times per cell (with different seeds). The review values are those
        /// its Python port measured (QScore, and the profile correlation alone), when it measured this regime.
        /// </summary>
        public sealed record Regime(string Name, int? ReferenceCellsPerClass = null, int Draws = 1,
            QueryCutMode Cut = QueryCutMode.None, double Fraction = 1.0, int CutDraws = 1,
            double? ReviewQScorePercent = null, double? ReviewProfilePercent = null);

        /// <summary>The regimes of the review's table "Measured baseline", in its order, with its values.</summary>
        public static IReadOnlyList<Regime> ReviewRegimes { get; } = new[]
        {
            new Regime("Leave-one-out, full depth", ReviewQScorePercent: 100.0, ReviewProfilePercent: 100.0),
            new Regime("Query keeps its top 50% most abundant proteins", Cut: QueryCutMode.Top, Fraction: 0.50, ReviewQScorePercent: 86.7, ReviewProfilePercent: 100.0),
            new Regime("Query keeps its top 25%", Cut: QueryCutMode.Top, Fraction: 0.25, ReviewQScorePercent: 78.9, ReviewProfilePercent: 100.0),
            new Regime("Random half of the query proteins", Cut: QueryCutMode.Random, Fraction: 0.50, CutDraws: 5, ReviewQScorePercent: 95.1, ReviewProfilePercent: 100.0),
            new Regime("Reference of 5 cells per class", ReferenceCellsPerClass: 5, Draws: 30, ReviewQScorePercent: 93.4, ReviewProfilePercent: 100.0),
            new Regime("Reference of 3 cells per class", ReferenceCellsPerClass: 3, Draws: 30, ReviewQScorePercent: 91.8, ReviewProfilePercent: 99.9),
            new Regime("Reference of 2 cells per class", ReferenceCellsPerClass: 2, Draws: 30, ReviewQScorePercent: 88.0, ReviewProfilePercent: 99.6),
            new Regime("Reference of 1 cell per class", ReferenceCellsPerClass: 1, Draws: 40, ReviewQScorePercent: 79.9, ReviewProfilePercent: 95.4),
            new Regime("2 reference cells, query top 25%", ReferenceCellsPerClass: 2, Draws: 30, Cut: QueryCutMode.Top, Fraction: 0.25, ReviewQScorePercent: 66.0, ReviewProfilePercent: 99.8),
            new Regime("3 reference cells, query top 10%", ReferenceCellsPerClass: 3, Draws: 30, Cut: QueryCutMode.Top, Fraction: 0.10, ReviewQScorePercent: 61.3, ReviewProfilePercent: 97.0),
            new Regime("Full reference, query top 5%", Cut: QueryCutMode.Top, Fraction: 0.05, ReviewQScorePercent: 71.1, ReviewProfilePercent: 100.0),
        };

        /// <summary>Regimes the review measured outside its baseline table: the query without its abundant half.</summary>
        public static IReadOnlyList<Regime> BottomRegimes { get; } = new[]
        {
            new Regime("Query keeps its bottom 50%", Cut: QueryCutMode.Bottom, Fraction: 0.50),
            new Regime("Reference of 1 cell per class, query bottom 50%", ReferenceCellsPerClass: 1, Draws: 40, Cut: QueryCutMode.Bottom, Fraction: 0.50),
        };

        /// <summary>Every regime of the benchmark table.</summary>
        public static IReadOnlyList<Regime> AllRegimes { get; } = ReviewRegimes.Concat(BottomRegimes).ToArray();

        /// <summary>One line of the benchmark: a scorer (or one of its channels alone) under a regime.</summary>
        public sealed class Row
        {
            public Scorer Scorer { get; init; }
            /// <summary>The channel used alone, or null for the scorer as a whole.</summary>
            public int? Channel { get; init; }
            public Regime Regime { get; init; }
            public int Predictions { get; init; }
            public int Correct { get; init; }
            /// <summary>Attempted predictions that got no call; <see cref="AccuracyPercent"/> leaves them out.</summary>
            public int Unclassified { get; init; }
            /// <summary>Accuracy among the predictions with a call.</summary>
            public double AccuracyPercent => Predictions > 0 ? 100.0 * Correct / Predictions : double.NaN;
            /// <summary>Accuracy over every attempted prediction, calls or not.</summary>
            public double AccuracyOverEligiblePercent => Predictions + Unclassified > 0 ? 100.0 * Correct / (Predictions + Unclassified) : double.NaN;

            /// <summary>
            /// Standard error of the accuracy, in points: over the draws for a k-cell regime and over the cut draws for
            /// a random cut (the spread of the per-draw accuracies divided by the square root of their number), and
            /// binomial over the scored cells for leave-one-out.
            /// </summary>
            public double StandardErrorPoints { get; init; } = double.NaN;

            public string ScorerName => Channel is int m
                ? $"{Scorer} channel alone: {(Scorer == Scorer.QScore ? QScoreChannels : StandardChannels)[m]}"
                : Scorer switch
                {
                    Scorer.QScore => "QScore (equal weights)",
                    Scorer.Standard => "Standard",
                    Scorer.PerProteinLog => "Per-protein log score (candidate)",
                    Scorer.ProfileCorrelation => "Profile correlation",
                    _ => "Mean of profile correlation and per-protein log score (candidate)"
                };

            /// <summary>The review's port value: QScore as a whole, or its Spearman channel alone (the profile correlation).</summary>
            public double? ReviewPercent => Scorer == Scorer.QScore
                ? (Channel == null ? Regime.ReviewQScorePercent : Channel == 0 ? Regime.ReviewProfilePercent : null)
                : Scorer == Scorer.ProfileCorrelation ? Regime.ReviewProfilePercent : null;
        }

        /// <summary>For one scorer and one class left out of the reference: how its cells were called and told apart.</summary>
        public sealed class OpenSetRow
        {
            public Scorer Scorer { get; init; }
            public OpenSetClass Result { get; init; }
        }

        /// <summary>
        /// Runs every scorer under every regime on the cells whose condition is in <paramref name="classes"/>, and, when
        /// <paramref name="channelsAlone"/> is set, adds a row for each channel of QScore and Standard used alone (read
        /// from the same predictions: the class with the best value of that channel). <paramref name="draws"/>, when
        /// set, replaces each k-cell regime's own number of draws. The rows come back in scorer, then regime order. Jobs
        /// run one after another: the evaluation already runs its folds and draws in parallel, and a second parallel
        /// loop around it would hold pool threads waiting on the inner one.
        /// </summary>
        public static List<Row> Run(ProteomicsData data, IEnumerable<string> classes, IEnumerable<Regime> regimes,
            IEnumerable<Scorer> scorers, int seed = 42, int? draws = null, bool channelsAlone = false,
            IProgress<string> progress = null)
        {
            var include = new HashSet<string>(classes, StringComparer.OrdinalIgnoreCase);
            var jobs = scorers.SelectMany(s => regimes.Select(r => (scorer: s, regime: draws.HasValue && r.ReferenceCellsPerClass.HasValue ? r with { Draws = draws.Value } : r))).ToList();
            var rows = new List<Row>();
            foreach (var (scorer, regime) in jobs)
            {
                progress?.Report($"{scorer}: {regime.Name}...");
                rows.AddRange(RunOne(data, include, regime, scorer, seed, channelsAlone));
            }
            return rows;
        }

        /// <summary>For each scorer, each class left out of the reference in turn (see <see cref="Options.LeaveOneClassOut"/>).</summary>
        public static List<OpenSetRow> RunOpenSet(ProteomicsData data, IEnumerable<string> classes, IEnumerable<Scorer> scorers)
        {
            var include = new HashSet<string>(classes, StringComparer.OrdinalIgnoreCase);
            var rows = new List<OpenSetRow>();
            foreach (var scorer in scorers)
            {
                var options = BaseOptions(include, scorer, 42);
                options.LeaveOneClassOut = true;
                options.RunLoocv = false;
                var report = ClassifierEvaluationService.Run(data, options);
                rows.AddRange(report.OpenSet.Select(o => new OpenSetRow { Scorer = scorer, Result = o }));
            }
            return rows;
        }

        private static Options BaseOptions(HashSet<string> include, Scorer scorer, int seed) => new Options
        {
            IncludeConditions = include,
            Folds = 5,
            Repeats = 1,
            Seed = seed,
            LearningCurveSizes = new List<int>(),
            RunSubsetStability = false,
            UseQuantitativeScorer = scorer == Scorer.QScore,
            CalibrateQuantWeights = false,
            Candidate = scorer switch
            {
                Scorer.PerProteinLog => CandidateScorer.PerProteinLog,
                Scorer.ProfileCorrelationAndPerProteinLog => CandidateScorer.ProfileCorrelationAndPerProteinLog,
                Scorer.ProfileCorrelation => CandidateScorer.ProfileCorrelation,
                _ => CandidateScorer.None
            },
        };

        private static List<Row> RunOne(ProteomicsData data, HashSet<string> include, Regime regime, Scorer scorer, int seed, bool channelsAlone)
        {
            var predictions = new List<CellPrediction>();
            var passes = new List<List<CellPrediction>>();   // the predictions of each random cut draw
            int unclassified = 0;
            int cutDraws = regime.Cut == QueryCutMode.Random ? Math.Max(1, regime.CutDraws) : 1;
            for (int draw = 0; draw < cutDraws; draw++)
            {
                var options = BaseOptions(include, scorer, seed + draw);
                options.Repeats = regime.ReferenceCellsPerClass.HasValue ? Math.Max(1, regime.Draws) : 1;
                options.RunLoocv = !regime.ReferenceCellsPerClass.HasValue;
                options.QueryCut = regime.Cut;
                options.QueryFraction = regime.Fraction;
                options.ReferenceCellsPerClass = regime.ReferenceCellsPerClass;

                var report = ClassifierEvaluationService.Run(data, options);
                var pass = regime.ReferenceCellsPerClass.HasValue ? report.PerCell : report.LoocvPerCell;
                predictions.AddRange(pass);
                passes.Add(pass);
                unclassified += (regime.ReferenceCellsPerClass.HasValue ? report.Unclassified : report.LoocvUnclassified).Count;
            }

            Row MakeRow(int? channel)
            {
                Func<CellPrediction, bool> right = channel is int m
                    ? p => string.Equals(ChannelWinner(p, m, scorer), p.TrueLabel, StringComparison.OrdinalIgnoreCase)
                    : p => p.Correct;
                List<List<CellPrediction>> groups =
                    regime.ReferenceCellsPerClass.HasValue ? predictions.GroupBy(p => p.Repeat).Select(g => g.ToList()).ToList()
                    : regime.Cut == QueryCutMode.Random ? passes
                    : null;
                return new Row
                {
                    Scorer = scorer, Channel = channel, Regime = regime, Predictions = predictions.Count, Unclassified = unclassified,
                    Correct = predictions.Count(right),
                    StandardErrorPoints = groups != null ? SpreadError(groups.Select(g => g.Count == 0 ? double.NaN : 100.0 * g.Count(right) / g.Count))
                                                         : BinomialError(predictions.Count(right), predictions.Count)
                };
            }

            var rows = new List<Row> { MakeRow(null) };
            if (channelsAlone && (scorer == Scorer.QScore || scorer == Scorer.Standard))
                for (int m = 0; m < 4; m++)
                    rows.Add(MakeRow(m));
            return rows;
        }

        /// <summary>Standard deviation (n - 1) of per-draw accuracies divided by the square root of their number.</summary>
        private static double SpreadError(IEnumerable<double> accuracies)
        {
            var values = accuracies.Where(v => !double.IsNaN(v)).ToList();
            if (values.Count < 2) return double.NaN;
            double mean = values.Average();
            return Math.Sqrt(values.Sum(v => (v - mean) * (v - mean)) / (values.Count - 1)) / Math.Sqrt(values.Count);
        }

        /// <summary>Binomial standard error of an accuracy over independent cells, in points.</summary>
        private static double BinomialError(int correct, int total)
        {
            if (total == 0) return double.NaN;
            double p = (double)correct / total;
            return 100.0 * Math.Sqrt(p * (1 - p) / total);
        }

        /// <summary>One regime where a candidate scored below the profile correlation, with both accuracies.</summary>
        public sealed record Shortfall(string Regime, double CandidatePercent, double ProfilePercent);

        /// <summary>
        /// The adoption rule for a candidate score: it is adopted only if it is not worse than the profile correlation
        /// in any regime of the table. The profile correlation is the profile-correlation scorer's row, or else QScore's
        /// Spearman channel alone (the same numbers). Returns the regimes where the candidate is worse; an empty list
        /// means it is adopted. Regimes without a profile-correlation row are not compared.
        /// </summary>
        public static List<Shortfall> WorseThanProfileCorrelation(IReadOnlyList<Row> rows, Scorer candidate)
        {
            var profile = rows.Where(r => r.Scorer == Scorer.ProfileCorrelation && r.Channel == null)
                              .Concat(rows.Where(r => r.Scorer == Scorer.QScore && r.Channel == 0))
                              .GroupBy(r => r.Regime.Name)
                              .ToDictionary(g => g.Key, g => g.First());
            return rows.Where(r => r.Scorer == candidate && r.Channel == null && profile.ContainsKey(r.Regime.Name))
                       .Where(r => r.AccuracyPercent < profile[r.Regime.Name].AccuracyPercent)
                       .Select(r => new Shortfall(r.Regime.Name, r.AccuracyPercent, profile[r.Regime.Name].AccuracyPercent))
                       .ToList();
        }

        /// <summary>
        /// The class with the best value of one channel for a prediction (ties go to the first class name). The
        /// Standard enrichment channel is a p-value, so its best is the smallest.
        /// </summary>
        public static string ChannelWinner(CellPrediction p, int channel, Scorer scorer)
        {
            Func<double[], double> value = scorer == Scorer.Standard && channel == 2
                ? v => -Math.Log10(Math.Max(v[2], 1e-300))
                : v => v[channel];
            return p.RawMetrics
                .OrderByDescending(kv => value(kv.Value))
                .ThenBy(kv => kv.Key, StringComparer.Ordinal)
                .Select(kv => kv.Key)
                .FirstOrDefault();
        }

        private static string Number(double? v, string format = "0.0") =>
            v.HasValue && !double.IsNaN(v.Value) ? v.Value.ToString(format, CultureInfo.InvariantCulture) : "";

        /// <summary>Writes the rows as one CSV (invariant numbers): scorer, regime, the regime's settings, counts, accuracy, the review's value.</summary>
        public static void WriteCsv(IEnumerable<Row> rows, string path)
        {
            var sb = new StringBuilder();
            sb.AppendLine("scorer,regime,reference_cells_per_class,draws,query_cut,query_fraction,cut_draws,predictions,correct,unclassified,accuracy_percent,accuracy_over_eligible_percent,standard_error_points,review_percent,difference_points");
            foreach (var r in rows)
            {
                // Rounded first, and + 0.0 turns a negative zero into "0.0".
                double? difference = r.ReviewPercent.HasValue ? Math.Round(r.AccuracyPercent - r.ReviewPercent.Value, 1) + 0.0 : null;
                sb.Append(TextEscape.CsvField(r.ScorerName)).Append(',')
                  .Append(TextEscape.CsvField(r.Regime.Name)).Append(',')
                  .Append(r.Regime.ReferenceCellsPerClass?.ToString(CultureInfo.InvariantCulture) ?? "all but the scored cell").Append(',')
                  .Append(r.Regime.ReferenceCellsPerClass.HasValue ? r.Regime.Draws.ToString(CultureInfo.InvariantCulture) : "").Append(',')
                  .Append(r.Regime.Cut.ToString().ToLowerInvariant()).Append(',')
                  .Append(r.Regime.Fraction.ToString("0.##", CultureInfo.InvariantCulture)).Append(',')
                  .Append(r.Regime.Cut == QueryCutMode.Random ? r.Regime.CutDraws.ToString(CultureInfo.InvariantCulture) : "").Append(',')
                  .Append(r.Predictions.ToString(CultureInfo.InvariantCulture)).Append(',')
                  .Append(r.Correct.ToString(CultureInfo.InvariantCulture)).Append(',')
                  .Append(r.Unclassified.ToString(CultureInfo.InvariantCulture)).Append(',')
                  .Append(Number(r.AccuracyPercent)).Append(',')
                  .Append(Number(r.AccuracyOverEligiblePercent)).Append(',')
                  .Append(Number(r.StandardErrorPoints, "0.00")).Append(',')
                  .Append(Number(r.ReviewPercent)).Append(',')
                  .Append(Number(difference)).AppendLine();
            }
            File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
        }

        /// <summary>
        /// Writes one self-contained HTML page: the accuracy table (a row per scorer or channel, a column per regime,
        /// the review's port value under a number when there is one) and the leave-one-class-out table.
        /// </summary>
        public static void WriteHtml(IReadOnlyList<Row> rows, IReadOnlyList<OpenSetRow> openSet, string path, string subtitle,
            string? searchEngines = null)
        {
            if (!string.IsNullOrWhiteSpace(searchEngines))
                subtitle = $"Search engine: {searchEngines} \u00b7 {subtitle}";
            var regimes = rows.Select(r => r.Regime.Name).Distinct().ToList();
            var regimeOf = rows.GroupBy(r => r.Regime.Name).ToDictionary(g => g.Key, g => g.First().Regime);
            var names = rows.Select(r => r.ScorerName).Distinct().ToList();

            var sb = new StringBuilder();
            sb.AppendLine("<!DOCTYPE html><html lang=\"en\"><head><meta charset=\"utf-8\"><title>Classifier benchmark</title><style>");
            sb.AppendLine("body{font-family:Segoe UI,Arial,sans-serif;margin:24px;color:#0f172a;background:#fff}h1{font-size:20px}p{color:#475569;max-width:70em}");
            sb.AppendLine("table{border-collapse:collapse;margin:12px 0 28px}th,td{border:1px solid #cbd5e1;padding:4px 8px;font-size:13px}");
            sb.AppendLine("th{background:#f1f5f9;vertical-align:bottom}td.n{text-align:right;font-variant-numeric:tabular-nums}td.s{white-space:nowrap}");
            sb.AppendLine(".r{display:block;color:#64748b;font-size:11px}tr.main td{font-weight:600}</style></head><body>");
            sb.AppendLine("<h1>Classifier benchmark</h1>");
            sb.Append("<p>").Append(TextEscape.Markup(subtitle)).AppendLine("</p>");
            sb.AppendLine("<p>Accuracy in percent of the predictions of each regime, with its standard error after the &plusmn; (over the draws for the k-cell regimes and the random cut; binomial over the scored cells for leave-one-out). Under a number, in grey: the value the review measured with its Python port, where it measured one. Channel rows use the same predictions as their scorer: the class with the best value of that channel alone.</p>");

            sb.Append("<table><tr><th>Scorer</th>");
            foreach (var regime in regimes)
            {
                var r = regimeOf[regime];
                string detail = r.ReferenceCellsPerClass.HasValue ? $"{r.Draws} draws" : "leave-one-out";
                if (r.Cut == QueryCutMode.Random) detail += $", {r.CutDraws} cuts per cell";
                sb.Append("<th>").Append(TextEscape.Markup(regime)).Append("<span class=\"r\">").Append(TextEscape.Markup(detail)).Append("</span></th>");
            }
            sb.AppendLine("</tr>");
            foreach (var name in names)
            {
                bool main = rows.First(r => r.ScorerName == name).Channel == null;
                sb.Append(main ? "<tr class=\"main\">" : "<tr>").Append("<td class=\"s\">").Append(TextEscape.Markup(name)).Append("</td>");
                foreach (var regime in regimes)
                {
                    var row = rows.FirstOrDefault(r => r.ScorerName == name && r.Regime.Name == regime);
                    sb.Append("<td class=\"n\">");
                    if (row != null)
                    {
                        sb.Append(Number(row.AccuracyPercent));
                        if (!double.IsNaN(row.StandardErrorPoints)) sb.Append(" &plusmn; ").Append(Number(row.StandardErrorPoints, "0.0"));
                        if (row.ReviewPercent.HasValue) sb.Append("<span class=\"r\">").Append(Number(row.ReviewPercent)).Append("</span>");
                        if (row.Unclassified > 0) sb.Append("<span class=\"r\">").Append(row.Unclassified).Append(" with no call; ")
                                                    .Append(Number(row.AccuracyOverEligiblePercent)).Append(" over every cell</span>");
                    }
                    sb.Append("</td>");
                }
                sb.AppendLine("</tr>");
            }
            sb.AppendLine("</table>");

            if (openSet.Count > 0)
            {
                sb.AppendLine("<h1>Each class left out of the reference</h1>");
                bool namesMeasure = openSet.Any(o => o.Result.Measure != ConfidenceMeasure.Probability);
                if (namesMeasure)
                {
                    sb.AppendLine("<p>The cells of one class are scored against a reference of every other cell. Cells of the retained classes are scored leave-one-out among themselves. AUROC is the chance that a known cell scores above a left-out one (0.5 = no separation). A decision margin is the gap between the two highest correlations and requires two scored classes. The share above 0.9 is for probabilities. A candidate's score has no separate raw-correlation AUROC.</p>");
                    sb.AppendLine("<table><tr><th>Scorer</th><th>Left out</th><th>Cells</th><th>Called as</th><th>Confidence</th><th>Median confidence</th><th>Above 0.9</th><th>AUROC by confidence</th><th>AUROC by best correlation</th></tr>");
                }
                else
                {
                    sb.AppendLine("<p>The cells of one class are scored against a reference of every other cell; the cells of the other classes are scored leave-one-out among themselves. AUROC: the chance that a known cell scores above a left-out one (0.5 = no separation), by the top probability (or score) and by the best raw correlation (first channel).</p>");
                    sb.AppendLine("<table><tr><th>Scorer</th><th>Left out</th><th>Cells</th><th>Called as</th><th>Median top value</th><th>Above 0.9</th><th>AUROC by top value</th><th>AUROC by best correlation</th></tr>");
                }
                foreach (var o in openSet)
                {
                    var r = o.Result;
                    sb.Append("<tr><td class=\"s\">").Append(TextEscape.Markup(o.Scorer.ToString())).Append("</td><td>").Append(TextEscape.Markup(r.LeftOut)).Append("</td><td class=\"n\">").Append(r.Cells)
                      .Append("</td><td>").Append(TextEscape.Markup(string.Join(", ", r.CalledAs.Select(kv => $"{kv.Key} {kv.Value}"))));
                    if (namesMeasure)
                        sb.Append("</td><td>").Append(TextEscape.Markup(ClassifierEvaluationService.Phrase(r.Measure)));
                    sb.Append("</td><td class=\"n\">").Append(Number(r.MedianConfidence, "0.00"))
                      .Append("</td><td class=\"n\">").Append(r.Measure == ConfidenceMeasure.Probability ? Number(r.ShareAbove09 * 100, "0") + "%" : "")
                      .Append("</td><td class=\"n\">").Append(Number(r.AurocByConfidence, "0.00"))
                      .Append("</td><td class=\"n\">").Append(Number(r.AurocByBestCorrelation, "0.00")).AppendLine("</td></tr>");
                }
                sb.AppendLine("</table>");
            }
            sb.AppendLine("</body></html>");
            File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
        }
    }
}
