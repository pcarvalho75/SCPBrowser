using System;
using System.Collections.Generic;
using System.Linq;
using MathNet.Numerics.Statistics;

namespace SCPBrowser.Services
{
    /// <summary>Which way a marker is expected to differ in the class it is declared for.</summary>
    public enum MarkerDirection
    {
        /// <summary>Expected higher in its class than in the other leading class.</summary>
        High,
        /// <summary>Expected lower in its class than in the other leading class.</summary>
        Low
    }

    /// <summary>How much a declared marker counts.</summary>
    public enum MarkerStrength
    {
        Off,
        Normal,
        Strong
    }

    /// <summary>A gene the user declares as a marker of a class.</summary>
    public sealed record MarkerDeclaration(string Gene, string Class,
        MarkerDirection Direction = MarkerDirection.High, MarkerStrength Strength = MarkerStrength.Normal);

    /// <summary>What became of one declared marker in the second look.</summary>
    public enum MarkerOutcome
    {
        /// <summary>The marker counted; its contribution is in <see cref="MarkerTerm.Contribution"/>.</summary>
        Counted,
        /// <summary>The marker is switched off.</summary>
        Off,
        /// <summary>The marker belongs to a class that is neither the call nor the runner-up.</summary>
        NotForTheLeadingClasses,
        /// <summary>Neither leading class's profile holds the gene.</summary>
        NotInReference,
        /// <summary>
        /// The reference does not place the gene higher (or, for an expected-low marker, lower) in the declared class
        /// than in the other leading class, so the declaration and the reference disagree and the marker does not count.
        /// </summary>
        ReferenceDisagrees
    }

    /// <summary>
    /// One declared marker in the second look: its outcome, where the gene sits in the cell and in the two leading
    /// profiles (percentiles among the genes either profile holds, 0 to 1; a gene not detected sits at the bottom), and
    /// its contribution to the decision value (positive toward the call, negative toward the runner-up; zero unless
    /// counted).
    /// </summary>
    public sealed record MarkerTerm(MarkerDeclaration Marker, MarkerOutcome Outcome,
        double CellPercentile, double DeclaredClassPercentile, double OtherClassPercentile, double Contribution);

    /// <summary>Settings of the second look; the defaults are the ones the design note measured on GroundTruth2.</summary>
    public sealed record MarkerEvidenceOptions
    {
        /// <summary>How many of the reference's genes that best separate the two leading profiles are looked at again.</summary>
        public int SeparatingGenes { get; init; } = 25;
        /// <summary>A Normal marker counts as this many genes (as much as the separating genes together, by default).</summary>
        public double NormalWeight { get; init; } = 25;
        /// <summary>A Strong marker counts as this many genes.</summary>
        public double StrongWeight { get; init; } = 50;
        /// <summary>
        /// The second look may move the decision value by at most this share of the distance between the two leading
        /// profiles (1 minus their Spearman correlation), so a clear profile margin is never overturned.
        /// </summary>
        public double CapFraction { get; init; } = 0.25;

        public static MarkerEvidenceOptions Default { get; } = new();
    }

    /// <summary>
    /// The second look at the two leading classes of one cell, as an additive ledger: the profile margin, the term of
    /// the reference's separating genes and one term per declared marker add up to <see cref="DecisionValue"/>; the
    /// call is the leading class when the decision value is zero or above, the runner-up otherwise.
    /// </summary>
    public sealed class SecondLook
    {
        public string Leader { get; init; }
        public string RunnerUp { get; init; }
        /// <summary>The profile classifier's margin: the leader's correlation minus the runner-up's.</summary>
        public double ProfileMargin { get; init; }
        /// <summary>1 minus the Spearman correlation of the two leading profiles over the genes either holds.</summary>
        public double ProfileDistance { get; init; }
        /// <summary>The most the second look may move the decision value, either way.</summary>
        public double Cap { get; init; }
        /// <summary>The factor (at most 1) every second-look term was multiplied by to stay within <see cref="Cap"/>.</summary>
        public double Scale { get; init; }
        /// <summary>Number of genes either leading profile holds; one gene's share of a margin is 6 divided by this.</summary>
        public int Genes { get; init; }
        /// <summary>The reference's genes that best separate the two leading profiles, most separating first.</summary>
        public IReadOnlyList<string> SeparatingGenes { get; init; }
        /// <summary>The separating genes' contribution together.</summary>
        public double ReferenceContribution { get; init; }
        /// <summary>Every declared marker, in the order declared (a repeated gene and class pair is listed once).</summary>
        public IReadOnlyList<MarkerTerm> Markers { get; init; }
        /// <summary>The counted markers' contribution together.</summary>
        public double MarkerContribution => Markers.Sum(m => m.Contribution);
        /// <summary>Profile margin, plus the reference's contribution, plus each marker's contribution, in that order.</summary>
        public double DecisionValue { get; init; }
        /// <summary>The leading class when the decision value is zero or above, otherwise the runner-up.</summary>
        public string Call => DecisionValue >= 0 ? Leader : RunnerUp;
    }

    /// <summary>
    /// Marker evidence as a second look at the two leading classes of the profile classifier, on the same scale as
    /// its margin.
    /// <para>
    /// The Spearman margin between the leader A and the runner-up B is a sum over genes: with p the percentile of a gene
    /// among the genes either profile holds (in the cell, in A's profile and in B's profile), each gene adds
    /// 6/N times (pA - pB)(2 pc - pA - pB), its separation in the reference times where the cell sits relative to the
    /// midpoint of the two profiles. The second look counts some genes once more, at that same per-gene share: the
    /// reference's genes that best separate A from B (largest |pA - pB|) once each, and each declared marker of A or B
    /// as many times as its strength says. A gene the cell does not detect sits at the bottom of the cell's ranking, so
    /// a missing marker counts against the class that should express it.
    /// </para>
    /// <para>
    /// A marker counts only for the two leading classes (the evidence is contrastive), only when a leading profile
    /// holds the gene, and only when the reference agrees with its declared direction; otherwise it is reported with
    /// its outcome and adds nothing. The second look together may move the decision value by at most
    /// <see cref="MarkerEvidenceOptions.CapFraction"/> of the distance between the two leading profiles; past that
    /// every term is scaled down by the same factor, so the ledger still adds up and a clear profile is never
    /// overturned.
    /// </para>
    /// </summary>
    public static class MarkerEvidence
    {
        /// <summary>
        /// The second look for one cell, from its profile result. Null when fewer than two classes were scored.
        /// <paramref name="abundances"/> is the cell as the shared extraction gives it (the same the classifier scored).
        /// </summary>
        public static SecondLook Evaluate(ProfileClassifier classifier, ProfileResult result,
            Dictionary<string, double> abundances, IEnumerable<MarkerDeclaration> markers = null,
            MarkerEvidenceOptions options = null)
        {
            if (classifier == null) throw new ArgumentNullException(nameof(classifier));
            if (result == null || result.Classes.Count < 2 || !result.Classes[0].IsScored || !result.Classes[1].IsScored)
                return null;
            options ??= MarkerEvidenceOptions.Default;

            string leader = result.Classes[0].Class, runnerUp = result.Classes[1].Class;
            double margin = result.Classes[0].Correlation - result.Classes[1].Correlation;
            var profileA = classifier.ProfileOf(leader);
            var profileB = classifier.ProfileOf(runnerUp);
            var cell = GeneNameUtility.ToCellAbundances(abundances) ?? new Dictionary<string, double>(GeneNameUtility.Comparer);

            // Genes either leading profile holds, in a fixed order (by name) so ties never depend on a dictionary.
            var genes = profileA.Keys.Concat(profileB.Keys).Distinct(GeneNameUtility.Comparer)
                                .OrderBy(g => g, StringComparer.OrdinalIgnoreCase).ThenBy(g => g, StringComparer.Ordinal)
                                .ToArray();
            int n = genes.Length;
            var index = new Dictionary<string, int>(n, GeneNameUtility.Comparer);
            for (int i = 0; i < n; i++) index[genes[i]] = i;

            double[] pc = Percentiles(genes, cell);
            double[] pa = Percentiles(genes, profileA);
            double[] pb = Percentiles(genes, profileB);
            double share = 6.0 / n;
            double Term(int i) => share * (pa[i] - pb[i]) * (2 * pc[i] - pa[i] - pb[i]);

            // Declared markers, each gene and class pair once, in the order declared.
            var seen = new HashSet<(string, string)>();
            var raw = new List<(MarkerDeclaration marker, MarkerOutcome outcome, double cell, double own, double other, double value)>();
            var counted = new HashSet<int>();
            foreach (var marker in markers ?? Enumerable.Empty<MarkerDeclaration>())
            {
                if (marker?.Gene == null || marker.Class == null) continue;
                if (!seen.Add((marker.Gene.ToUpperInvariant(), marker.Class.ToUpperInvariant()))) continue;

                bool forA = string.Equals(marker.Class, leader, StringComparison.OrdinalIgnoreCase);
                bool forB = string.Equals(marker.Class, runnerUp, StringComparison.OrdinalIgnoreCase);
                if (!index.TryGetValue(marker.Gene, out int i))
                {
                    raw.Add((marker, forA || forB ? MarkerOutcome.NotInReference : MarkerOutcome.NotForTheLeadingClasses,
                             double.NaN, double.NaN, double.NaN, 0.0));
                    continue;
                }
                double own = forB ? pb[i] : pa[i], other = forB ? pa[i] : pb[i];
                MarkerOutcome outcome =
                    marker.Strength == MarkerStrength.Off ? MarkerOutcome.Off
                    : !forA && !forB ? MarkerOutcome.NotForTheLeadingClasses
                    : (marker.Direction == MarkerDirection.High ? own > other : own < other) ? MarkerOutcome.Counted
                    : MarkerOutcome.ReferenceDisagrees;
                if (!forA && !forB) { own = double.NaN; other = double.NaN; }
                double value = 0.0;
                if (outcome == MarkerOutcome.Counted)
                {
                    value = Weight(marker.Strength, options) * Term(i);
                    counted.Add(i);
                }
                raw.Add((marker, outcome, pc[i], own, other, value));
            }

            // The reference's genes that best separate the two leaders, counted markers left out.
            var separating = Enumerable.Range(0, n)
                .Where(i => !counted.Contains(i) && pa[i] != pb[i])
                .OrderByDescending(i => Math.Abs(pa[i] - pb[i])).ThenBy(i => i)
                .Take(Math.Max(0, options.SeparatingGenes))
                .ToList();
            double reference = 0.0;
            foreach (int i in separating) reference += Term(i);

            // Distance between the two leading profiles, and the cap it sets.
            double rho = n >= 2 ? Correlation.Pearson(pa, pb) : double.NaN;
            double distance = double.IsNaN(rho) ? 1.0 : 1.0 - rho;
            double cap = Math.Max(0.0, options.CapFraction * distance);
            double total = reference + raw.Sum(r => r.value);
            double scale = Math.Abs(total) > cap ? (Math.Abs(total) > 0 ? cap / Math.Abs(total) : 0.0) : 1.0;

            var terms = raw.Select(r => new MarkerTerm(r.marker, r.outcome, r.cell, r.own, r.other, r.value * scale)).ToList();
            double referenceScaled = reference * scale;
            double decision = margin + referenceScaled;
            foreach (var t in terms) decision += t.Contribution;

            return new SecondLook
            {
                Leader = leader,
                RunnerUp = runnerUp,
                ProfileMargin = margin,
                ProfileDistance = distance,
                Cap = cap,
                Scale = scale,
                Genes = n,
                SeparatingGenes = separating.Select(i => genes[i]).ToList(),
                ReferenceContribution = referenceScaled,
                Markers = terms,
                DecisionValue = decision
            };
        }

        private static double Weight(MarkerStrength strength, MarkerEvidenceOptions options) => strength switch
        {
            MarkerStrength.Normal => options.NormalWeight,
            MarkerStrength.Strong => options.StrongWeight,
            _ => 0.0
        };

        /// <summary>
        /// The percentile of each gene's value among the genes, (rank - 1/2) / count, ties sharing their average rank; a
        /// value that is missing, zero, negative or NaN is not a detection and ranks below every detection.
        /// </summary>
        private static double[] Percentiles(string[] genes, IReadOnlyDictionary<string, double> values)
        {
            var v = new double[genes.Length];
            for (int i = 0; i < genes.Length; i++)
                v[i] = values.TryGetValue(genes[i], out double x) && x > 0 ? x : 0.0;
            var ranks = Statistics.Ranks(v, RankDefinition.Average);
            for (int i = 0; i < v.Length; i++) v[i] = (ranks[i] - 0.5) / v.Length;
            return v;
        }
    }
}
