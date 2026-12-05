using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MathNet.Numerics.Distributions;

namespace SCPBrowser.Services
{
    /// <summary>One reference cell scored against the reference built without it.</summary>
    /// <param name="Run">The run of the cell.</param>
    /// <param name="Class">Its class in the reference.</param>
    /// <param name="Margin">
    /// How far the decision stands on the side of its own class: the decision value (profile margin plus the second
    /// look) when its class leads, minus it when its class is the runner-up, and its class's correlation minus the
    /// leader's otherwise. Negative when the cell would be called as another class.
    /// </param>
    /// <param name="OwnCorrelation">Its Spearman correlation with its own class profile.</param>
    /// <param name="Call">The class it would be called as.</param>
    public readonly record struct HeldOutCell(string Run, string Class, double Margin, double OwnCorrelation, string Call);

    /// <summary>
    /// The reference's own scale for the profile classifier, from a leave-one-out over the cells it was built from:
    /// each reference cell is scored, exactly as a new cell would be, against the reference built from every other
    /// cell, which gives each class the distribution of the margins its own cells reach and of their correlation with
    /// their class profile. A new cell's margin toward its call is then read as a percentile of its class's margins,
    /// and its correlation with that class as a percentile of the class's correlations (a cell far below every
    /// reference cell of the class it resembles most is likely of a class the reference does not hold).
    /// <para>
    /// A class with a single reference cell has no held-out cell (without it the class has no profile), so it has no
    /// scale and its percentiles are NaN; a reference given only as profiles has none at all. The leave-one-out
    /// profiles are computed from the cells' values directly, with the reference builder's rules (log2 of intensity
    /// plus one, the median of the detecting cells, a gene kept when one cell of the class detects it), so they equal
    /// what the builder gives without that cell.
    /// </para>
    /// </summary>
    public sealed class ReferenceScale
    {
        private readonly Dictionary<string, double[]> _margins = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, double[]> _correlations = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, (double mean, double sd)> _fisher = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>The share of a class's own cells a "not in reference" cut is set to leave below it.</summary>
        public const double NotInReferenceShare = 0.01;

        private ReferenceScale(IReadOnlyList<HeldOutCell> cells)
        {
            Cells = cells;
            foreach (var group in cells.GroupBy(c => c.Class, StringComparer.OrdinalIgnoreCase))
            {
                _margins[group.Key] = group.Select(c => c.Margin).Where(v => !double.IsNaN(v)).OrderBy(v => v).ToArray();
                _correlations[group.Key] = group.Select(c => c.OwnCorrelation).Where(v => !double.IsNaN(v)).OrderBy(v => v).ToArray();

                var z = _correlations[group.Key].Select(Fisher).ToArray();
                if (z.Length >= 3)
                {
                    double mean = z.Average();
                    double sd = Math.Sqrt(z.Sum(v => (v - mean) * (v - mean)) / (z.Length - 1));
                    if (sd > 0) _fisher[group.Key] = (mean, sd);
                }
            }
        }

        /// <summary>The Fisher transform of a correlation, kept finite at plus or minus 1.</summary>
        private static double Fisher(double r) => Math.Atanh(Math.Clamp(r, -1 + 1e-12, 1 - 1e-12));

        /// <summary>
        /// How a cell's correlation with a class stands against the class's own held-out cells: the number of standard
        /// deviations from their mean after the Fisher transform (negative when lower). NaN when the class has fewer
        /// than three held-out cells or no spread.
        /// </summary>
        public double NotInReferenceScore(string cls, double correlation) =>
            cls != null && !double.IsNaN(correlation) && _fisher.TryGetValue(cls, out var f)
                ? (Fisher(correlation) - f.mean) / f.sd
                : double.NaN;

        /// <summary>
        /// The correlation below which a cell called as <paramref name="cls"/> is taken as not of any class the reference
        /// holds ("Unassigned"): the point below which a normal fitted to the Fisher-transformed held-out correlations of
        /// the class leaves <see cref="NotInReferenceShare"/> of them. NaN when the class has no such fit.
        /// </summary>
        public double NotInReferenceCut(string cls) =>
            cls != null && _fisher.TryGetValue(cls, out var f)
                ? Math.Tanh(f.mean + Normal.InvCDF(0, 1, NotInReferenceShare) * f.sd)
                : double.NaN;

        /// <summary>
        /// How many units of log-odds one unit of margin is worth between two classes, from their held-out margins. Each
        /// class's held-out margins toward its own class are taken as normal with a common mean mu and standard deviation
        /// sigma (pooled over the two classes); a margin m between them then has the log-likelihood ratio 2 mu m / sigma^2
        /// (two normals of means +mu and -mu and a common sigma), and 2 mu / sigma^2 is returned. NaN when either class
        /// has fewer than two held-out cells, or the pooled mean is not above zero or the spread is zero.
        /// </summary>
        public double LogOddsPerMargin(string a, string b)
        {
            if (a == null || b == null || !_margins.TryGetValue(a, out var ma) || !_margins.TryGetValue(b, out var mb)
                || ma.Length < 2 || mb.Length < 2)
                return double.NaN;
            double meanA = ma.Average(), meanB = mb.Average();
            double mean = (ma.Sum() + mb.Sum()) / (ma.Length + mb.Length);
            double variance = (ma.Sum(v => (v - meanA) * (v - meanA)) + mb.Sum(v => (v - meanB) * (v - meanB)))
                              / (ma.Length + mb.Length - 2);
            return mean > 0 && variance > 0 ? 2 * mean / variance : double.NaN;
        }

        /// <summary>
        /// The margin a prior of <paramref name="weightA"/> against <paramref name="weightB"/> is worth between classes a
        /// and b: ln(weightA / weightB) divided by <see cref="LogOddsPerMargin"/>; positive favours a. NaN when there is
        /// no such scale or a weight is not above zero.
        /// </summary>
        public double PriorShift(string a, string b, double weightA, double weightB)
        {
            if (!(weightA > 0) || !(weightB > 0)) return double.NaN;
            double perMargin = LogOddsPerMargin(a, b);
            return double.IsNaN(perMargin) ? double.NaN : Math.Log(weightA / weightB) / perMargin;
        }

        /// <summary>True when the cell's correlation with the class it is called as is below that class's cut.</summary>
        public bool IsNotInReference(string cls, double correlation)
        {
            double cut = NotInReferenceCut(cls);
            return !double.IsNaN(cut) && correlation < cut;
        }

        /// <summary>
        /// A scale from held-out cells already computed (stored with a reference, or a subset of another scale's cells).
        /// </summary>
        public static ReferenceScale FromHeldOut(IEnumerable<HeldOutCell> cells) =>
            new ReferenceScale((cells ?? Enumerable.Empty<HeldOutCell>()).ToList());

        /// <summary>Every held-out reference cell, in the order of the runs given.</summary>
        public IReadOnlyList<HeldOutCell> Cells { get; }

        /// <summary>Number of held-out cells of a class (0 when the class has no scale).</summary>
        public int CellsOf(string cls) => cls != null && _margins.TryGetValue(cls, out var m) ? m.Length : 0;

        /// <summary>
        /// The share of the class's held-out margins below <paramref name="margin"/>, ties counting half (0 to 1); NaN
        /// when the class has no scale.
        /// </summary>
        public double MarginPercentile(string cls, double margin) =>
            cls != null && _margins.TryGetValue(cls, out var values) ? Percentile(values, margin) : double.NaN;

        /// <summary>
        /// The share of the class's held-out correlations with their own profile below <paramref name="correlation"/>,
        /// ties counting half (0 to 1); NaN when the class has no scale.
        /// </summary>
        public double CorrelationPercentile(string cls, double correlation) =>
            cls != null && _correlations.TryGetValue(cls, out var values) ? Percentile(values, correlation) : double.NaN;

        private static double Percentile(double[] sorted, double x)
        {
            if (sorted.Length == 0 || double.IsNaN(x)) return double.NaN;
            int below = LowerBound(sorted, x);
            int upTo = UpperBound(sorted, x);
            return (below + 0.5 * (upTo - below)) / sorted.Length;
        }

        private static int LowerBound(double[] a, double x)
        {
            int lo = 0, hi = a.Length;
            while (lo < hi) { int mid = (lo + hi) >> 1; if (a[mid] < x) lo = mid + 1; else hi = mid; }
            return lo;
        }

        private static int UpperBound(double[] a, double x)
        {
            int lo = 0, hi = a.Length;
            while (lo < hi) { int mid = (lo + hi) >> 1; if (a[mid] <= x) lo = mid + 1; else hi = mid; }
            return lo;
        }

        /// <summary>
        /// The margin toward <paramref name="cls"/> of a scored cell, as <see cref="HeldOutCell.Margin"/> defines it;
        /// for the call it is how far the decision value is from turning it over. <paramref name="look"/> is the second
        /// look of the same cell, or null to read the profile margin alone. NaN when the class was not scored.
        /// </summary>
        public static double MarginToward(string cls, ProfileResult result, SecondLook look)
        {
            if (result == null || cls == null) return double.NaN;
            if (look != null)
            {
                if (string.Equals(cls, look.Leader, StringComparison.OrdinalIgnoreCase)) return look.DecisionValue;
                if (string.Equals(cls, look.RunnerUp, StringComparison.OrdinalIgnoreCase)) return -look.DecisionValue;
            }
            double own = result.CorrelationOf(cls);
            if (double.IsNaN(own)) return double.NaN;
            double best = double.NegativeInfinity;
            foreach (var c in result.Classes)
                if (c.IsScored && !string.Equals(c.Class, cls, StringComparison.OrdinalIgnoreCase) && c.Correlation > best)
                    best = c.Correlation;
            return double.IsNegativeInfinity(best) ? double.NaN : own - best;
        }

        /// <summary>
        /// The scale of the reference built from <paramref name="runClasses"/> (run to class) over
        /// <paramref name="data"/>, with the second look as <paramref name="secondLook"/> sets it (null: the profile
        /// margin alone). Classes are compared without regard to case. Cells run in parallel; the result does not depend
        /// on the order of the runs or on the number of threads.
        /// </summary>
        public static ReferenceScale FromRuns(ProteomicsData data, IReadOnlyDictionary<string, string> runClasses,
            MarkerEvidenceOptions secondLook)
        {
            if (data == null) throw new ArgumentNullException(nameof(data));
            var runs = (runClasses ?? new Dictionary<string, string>())
                .Where(kv => kv.Key != null && !string.IsNullOrWhiteSpace(kv.Value)).ToList();
            var log2 = CellTypeClassificationManager.ExtractGeneAbundances(data, runs.Select(kv => kv.Key), v => Math.Log2(v + 1));
            var raw = CellTypeClassificationManager.ExtractGeneAbundances(data, runs.Select(kv => kv.Key));

            // Class name as the reference builder keys it: the first spelling met, compared without case.
            var classOf = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (_, cls) in runs) if (!classOf.ContainsKey(cls)) classOf[cls] = cls;
            var members = runs.GroupBy(kv => classOf[kv.Value], StringComparer.OrdinalIgnoreCase)
                              .ToDictionary(g => g.Key, g => g.Select(kv => kv.Key).ToList(), StringComparer.OrdinalIgnoreCase);

            // Per class and gene, the sorted values of the cells that detect it; and the full profile.
            var sorted = new Dictionary<string, Dictionary<string, List<double>>>(StringComparer.OrdinalIgnoreCase);
            var full = new Dictionary<string, Dictionary<string, double>>(StringComparer.OrdinalIgnoreCase);
            foreach (var (cls, cells) in members)
            {
                var values = new Dictionary<string, List<double>>(GeneNameUtility.Comparer);
                foreach (string run in cells)
                    foreach (var (gene, v) in log2[run])
                    {
                        if (!values.TryGetValue(gene, out var list)) values[gene] = list = new List<double>();
                        list.Add(v);
                    }
                var medians = new Dictionary<string, double>(values.Count, GeneNameUtility.Comparer);
                foreach (var (gene, list) in values)
                {
                    list.Sort();
                    medians[gene] = Median(list, double.NaN);
                }
                sorted[cls] = values;
                full[cls] = medians;
            }

            var held = new HeldOutCell[runs.Count];
            Parallel.For(0, runs.Count, i =>
            {
                string run = runs[i].Key, cls = classOf[runs[i].Value];
                if (members.Count < 2 || members[cls].Count < 2)
                {
                    held[i] = new HeldOutCell(run, cls, double.NaN, double.NaN, null);
                    return;
                }

                // The class profile without this cell: only the genes it detects change.
                var without = new Dictionary<string, double>(full[cls], GeneNameUtility.Comparer);
                foreach (var (gene, v) in log2[run])
                {
                    var list = sorted[cls][gene];
                    if (list.Count == 1) without.Remove(gene);
                    else without[gene] = Median(list, v);
                }
                var reference = new TranscriptomicDatabase();
                foreach (var (c, medians) in full)
                    reference.CellTypeProfiles[c] = new CellTypeProfile
                    {
                        CellType = c,
                        MedianExpression = string.Equals(c, cls, StringComparison.OrdinalIgnoreCase) ? without : medians
                    };

                var classifier = new ProfileClassifier(reference);
                var result = classifier.Score(raw[run]);
                var look = secondLook == null ? null : MarkerEvidence.Evaluate(classifier, result, raw[run], null, secondLook);
                string call = look?.Call ?? result.TopClass;
                held[i] = new HeldOutCell(run, cls, MarginToward(cls, result, look), result.CorrelationOf(cls), call);
            });
            return new ReferenceScale(held);
        }

        /// <summary>
        /// The median of a sorted list, leaving out one occurrence of <paramref name="leaveOut"/> (none when NaN), with
        /// the reference builder's rule: the middle value, or the mean of the two middle values.
        /// </summary>
        private static double Median(List<double> sorted, double leaveOut)
        {
            int skip = double.IsNaN(leaveOut) ? -1 : sorted.BinarySearch(leaveOut);
            int n = sorted.Count - (skip >= 0 ? 1 : 0);
            double At(int k) => sorted[skip >= 0 && k >= skip ? k + 1 : k];
            return n % 2 == 0 ? (At(n / 2 - 1) + At(n / 2)) / 2.0 : At(n / 2);
        }
    }
}
