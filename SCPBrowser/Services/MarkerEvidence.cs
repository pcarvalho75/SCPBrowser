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
        ReferenceDisagrees,
        /// <summary>
        /// The cell does not detect the gene. The profile margin is computed over the genes the cell detects, so an
        /// undetected gene has no share of it and the marker adds nothing.
        /// </summary>
        NotDetected,
        /// <summary>
        /// Fewer than two classes could be scored for the cell (the others excluded or sharing too few genes with it,
        /// or no gene detected at all), so there is no runner-up and no second look: the marker was declared and not
        /// applied, and adds nothing.
        /// </summary>
        NotAppliedNoRunnerUp,
        /// <summary>A stored outcome this version does not know, written by a newer one. Never computed here.</summary>
        Unknown
    }

    /// <summary>
    /// One declared marker in the second look: its outcome; where the gene sits among the genes the cell detects and in
    /// the two leading profiles (percentiles from 0 to 1 among the genes either profile holds, a gene a profile does not
    /// hold at the bottom; NaN where it does not apply); its share of the profile margin; and its contribution to the
    /// decision value (positive toward the leader, negative toward the runner-up; zero unless counted).
    /// </summary>
    public sealed record MarkerTerm(MarkerDeclaration Marker, MarkerOutcome Outcome,
        double CellPercentile, double DeclaredClassPercentile, double OtherClassPercentile,
        double MarginShare, double Contribution);

    /// <summary>
    /// The user's prior weights per class (a missing class weighs 1; class names match without case) and the reference's
    /// own scale, which puts a prior on the margin's scale (<see cref="ReferenceScale.PriorShift"/>).
    /// </summary>
    public sealed record PriorWeights(ReferenceScale Scale, IReadOnlyDictionary<string, double> Weights);

    /// <summary>Settings of the second look; the defaults are the ones measured on GroundTruth2 (see the design note).</summary>
    public sealed record MarkerEvidenceOptions
    {
        /// <summary>
        /// How many of the genes that best separate the two leading profiles are counted a second time. None by
        /// default: counting them again did not help on GroundTruth2 and cost up to 1.7 points on shallow cells.
        /// </summary>
        public int SeparatingGenes { get; init; } = 0;
        /// <summary>
        /// A Normal marker's share of the margin is counted again this fraction of the number of genes in the leader's
        /// correlation times, as if the marker were that share of the cell's genes. A share of the margin is of the order
        /// of 1 over that number, so the marker's weight does not change with the depth of the cell.
        /// </summary>
        public double NormalFraction { get; init; } = 0.005;
        /// <summary>As <see cref="NormalFraction"/>, for a Strong marker.</summary>
        public double StrongFraction { get; init; } = 0.01;
        /// <summary>
        /// A call is clear when its profile margin is at least this share of the distance between the two leading
        /// profiles (1 minus their Spearman correlation, the margin a cell identical to the leader's profile would
        /// have); the second look may move the decision value by at most that much, so it never reverses a clear call.
        /// </summary>
        public double CapFraction { get; init; } = 0.25;

        public static MarkerEvidenceOptions Default { get; } = new();
    }

    /// <summary>
    /// The second look at the two leading classes of one cell, as an additive ledger: the profile margin, the term of
    /// the separating genes and one term per declared marker add up to <see cref="DecisionValue"/>; the call is the
    /// leading class when the decision value is zero or above, the runner-up otherwise.
    /// </summary>
    public sealed class SecondLook
    {
        public string Leader { get; init; }
        public string RunnerUp { get; init; }
        /// <summary>The profile classifier's margin: the leader's correlation minus the runner-up's.</summary>
        public double ProfileMargin { get; init; }
        /// <summary>1 minus the Spearman correlation of the two leading profiles over the genes both hold.</summary>
        public double ProfileDistance { get; init; }
        /// <summary>The most the second look may move the decision value, either way; also the least margin of a clear call.</summary>
        public double Cap { get; init; }
        /// <summary>True when the profile margin is at least <see cref="Cap"/>: the second look cannot reverse the call.</summary>
        public bool IsClearCall => ProfileMargin >= Cap;
        /// <summary>The factor (at most 1) every second-look term was multiplied by to stay within <see cref="Cap"/>.</summary>
        public double Scale { get; init; }
        /// <summary>The genes, detected by the cell, that best separate the two leading profiles, most separating first.</summary>
        public IReadOnlyList<string> SeparatingGenes { get; init; }
        /// <summary>The separating genes' shares of the profile margin, counted again, together.</summary>
        public double ReferenceContribution { get; init; }
        /// <summary>Every declared marker, in the order declared (a repeated gene and class pair is listed once).</summary>
        public IReadOnlyList<MarkerTerm> Markers { get; init; }
        /// <summary>The counted markers' contribution together.</summary>
        public double MarkerContribution => Markers.Sum(m => m.Contribution);
        /// <summary>
        /// The margin the prior weights of the two leading classes are worth (positive toward the leader), not capped:
        /// a prior is the user's own statement, not evidence from the cell. Zero when no prior applies.
        /// </summary>
        public double PriorContribution { get; init; }
        /// <summary>False when no prior was given or the reference has no scale to put it on the margin's.</summary>
        public bool PriorApplied { get; init; }
        /// <summary>Profile margin, plus the separating genes' contribution, plus each marker's contribution, plus the prior, in that order.</summary>
        public double DecisionValue { get; init; }
        /// <summary>The leading class when the decision value is zero or above, otherwise the runner-up.</summary>
        public string Call => DecisionValue >= 0 ? Leader : RunnerUp;
    }

    /// <summary>
    /// Marker evidence as a second look at the two leading classes of the profile classifier, on the scale of its
    /// margin by construction.
    /// <para>
    /// The profile margin m = r(A) - r(B) is a difference of two Spearman correlations, each the Pearson correlation of
    /// average ranks over the genes the cell detects that the class profile holds. A Pearson correlation is a sum over
    /// its genes of (x - mean x)(y - mean y) / sqrt(Sxx Syy), so m splits exactly into one share per gene: its term in
    /// r(A) minus its term in r(B) (zero where the gene is not among a correlation's genes). The shares add up to m
    /// (<see cref="MarginShares"/>). The second look counts the shares of the declared markers of A or B again, a
    /// Normal marker as if it were 0.5% of the genes of the leader's correlation and a Strong one 1%, and, when asked
    /// (<see cref="MarkerEvidenceOptions.SeparatingGenes"/>), those of the genes, detected by the cell, that best
    /// separate the two leading profiles (largest difference of percentile in the two profiles, a gene a profile does
    /// not hold at its bottom), once each. An undetected gene has no share, so an undetected marker adds nothing.
    /// </para>
    /// <para>
    /// A marker counts only for the two leading classes (the evidence is contrastive), only when a leading profile
    /// holds the gene, and only when the reference agrees with its declared direction; otherwise its outcome is
    /// reported and it adds nothing. The second look together may move the decision value by at most a quarter of the
    /// distance between the two leading profiles (<see cref="MarkerEvidenceOptions.CapFraction"/>); past that every term
    /// is scaled down by the same factor, so the ledger still adds up, and a call whose margin reaches that bound (a
    /// clear call) is never reversed.
    /// </para>
    /// </summary>
    public static class MarkerEvidence
    {
        /// <summary>
        /// Two class profiles side by side, as the second look compares them: every gene either holds, in a fixed order (by
        /// name), and its percentile in each, a gene a profile lacks at its bottom. The one place that says whether the
        /// reference agrees with a declared marker, for the classification and for the marker check of the reference browser.
        /// </summary>
        public sealed class ProfilePair
        {
            internal string[] Genes { get; }
            internal Dictionary<string, int> Index { get; }
            internal double[] InA { get; }
            internal double[] InB { get; }

            public ProfilePair(IReadOnlyDictionary<string, double> profileA, IReadOnlyDictionary<string, double> profileB)
            {
                Genes = profileA.Keys.Concat(profileB.Keys).Distinct(GeneNameUtility.Comparer)
                                .OrderBy(g => g, StringComparer.OrdinalIgnoreCase).ThenBy(g => g, StringComparer.Ordinal)
                                .ToArray();
                Index = new Dictionary<string, int>(Genes.Length, GeneNameUtility.Comparer);
                for (int i = 0; i < Genes.Length; i++) Index[Genes[i]] = i;
                InA = Percentiles(Genes, profileA);
                InB = Percentiles(Genes, profileB);
            }

            /// <summary>Whether a marker expected in <paramref name="direction"/> in its class is so by these percentiles; a tie is not.</summary>
            internal static bool Agrees(MarkerDirection direction, double inItsClass, double inTheOther) =>
                direction == MarkerDirection.High ? inItsClass > inTheOther : inItsClass < inTheOther;

            /// <summary>
            /// Whether a marker declared for the first class counts when the second is the other leading class: one of the
            /// profiles holds the gene, and the reference agrees with its direction.
            /// </summary>
            public bool Counts(string gene, MarkerDirection direction) =>
                gene != null && Index.TryGetValue(gene, out int i) && Agrees(direction, InA[i], InB[i]);
        }

        /// <summary>
        /// The second look for one cell, from its profile result. Null when fewer than two classes were scored.
        /// <paramref name="abundances"/> is the cell as the shared extraction gives it (the same the classifier scored).
        /// </summary>
        public static SecondLook Evaluate(ProfileClassifier classifier, ProfileResult result,
            Dictionary<string, double> abundances, IEnumerable<MarkerDeclaration> markers = null,
            MarkerEvidenceOptions options = null, PriorWeights priors = null)
        {
            if (classifier == null) throw new ArgumentNullException(nameof(classifier));
            if (result == null || result.Classes.Count < 2 || !result.Classes[0].IsScored || !result.Classes[1].IsScored)
                return null;
            options ??= MarkerEvidenceOptions.Default;

            string leader = result.Classes[0].Class, runnerUp = result.Classes[1].Class;
            double margin = result.Classes[0].Correlation - result.Classes[1].Correlation;
            int depth = result.Classes[0].SharedGenes;
            var profileA = classifier.ProfileOf(leader);
            var profileB = classifier.ProfileOf(runnerUp);
            var cell = GeneNameUtility.ToCellAbundances(abundances) ?? new Dictionary<string, double>(GeneNameUtility.Comparer);
            var shares = MarginShares(cell, profileA, profileB);

            // Percentiles of the genes either leading profile holds, in each profile, and of the genes the cell detects, in
            // the cell.
            var pair = new ProfilePair(profileA, profileB);
            var genes = pair.Genes;
            var index = pair.Index;
            double[] pa = pair.InA, pb = pair.InB;
            var detected = cell.Where(kv => kv.Value > 0).Select(kv => kv.Key).ToArray();
            double[] pcDetected = Percentiles(detected, cell);
            var cellPercentile = new Dictionary<string, double>(detected.Length, GeneNameUtility.Comparer);
            for (int i = 0; i < detected.Length; i++) cellPercentile[detected[i]] = pcDetected[i];

            // Declared markers, each gene and class pair once, in the order declared.
            var seen = new HashSet<(string, string)>();
            var raw = new List<(MarkerDeclaration marker, MarkerOutcome outcome, double cell, double own, double other, double share, double value)>();
            var counted = new HashSet<string>(GeneNameUtility.Comparer);
            foreach (var marker in markers ?? Enumerable.Empty<MarkerDeclaration>())
            {
                if (marker?.Gene == null || marker.Class == null) continue;
                if (!seen.Add((marker.Gene.ToUpperInvariant(), marker.Class.ToUpperInvariant()))) continue;

                bool forA = string.Equals(marker.Class, leader, StringComparison.OrdinalIgnoreCase);
                bool forB = string.Equals(marker.Class, runnerUp, StringComparison.OrdinalIgnoreCase);
                double inCell = cellPercentile.TryGetValue(marker.Gene, out double pc) ? pc : double.NaN;
                double share = shares.TryGetValue(marker.Gene, out double s) ? s : 0.0;
                if (marker.Strength == MarkerStrength.Off || (!forA && !forB) || !index.TryGetValue(marker.Gene, out int i))
                {
                    var outcome = marker.Strength == MarkerStrength.Off ? MarkerOutcome.Off
                        : !forA && !forB ? MarkerOutcome.NotForTheLeadingClasses
                        : MarkerOutcome.NotInReference;
                    double ownOff = double.NaN, otherOff = double.NaN;
                    if ((forA || forB) && index.TryGetValue(marker.Gene, out int j)) { ownOff = forB ? pb[j] : pa[j]; otherOff = forB ? pa[j] : pb[j]; }
                    raw.Add((marker, outcome, inCell, ownOff, otherOff, share, 0.0));
                    continue;
                }

                double own = forB ? pb[i] : pa[i], other = forB ? pa[i] : pb[i];
                bool agrees = ProfilePair.Agrees(marker.Direction, own, other);
                MarkerOutcome result2 = !agrees ? MarkerOutcome.ReferenceDisagrees
                    : double.IsNaN(inCell) ? MarkerOutcome.NotDetected
                    : MarkerOutcome.Counted;
                double value = result2 == MarkerOutcome.Counted ? Weight(marker.Strength, options) * depth * share : 0.0;
                if (result2 == MarkerOutcome.Counted) counted.Add(marker.Gene);
                raw.Add((marker, result2, inCell, own, other, share, value));
            }

            // The genes the cell detects that best separate the two leaders in the reference, counted markers left out.
            var separating = detected
                .Where(g => index.ContainsKey(g) && !counted.Contains(g) && pa[index[g]] != pb[index[g]])
                .OrderByDescending(g => Math.Abs(pa[index[g]] - pb[index[g]])).ThenBy(g => index[g])
                .Take(Math.Max(0, options.SeparatingGenes))
                .ToList();
            double reference = 0.0;
            foreach (string g in separating) reference += shares.TryGetValue(g, out double s) ? s : 0.0;

            // The distance between the two leading profiles over the genes both hold (in the fixed order, so the sum
            // does not depend on how either profile was built), and the cap it sets.
            var both = genes.Where(g => profileA.ContainsKey(g) && profileB.ContainsKey(g)).ToArray();
            double rho = both.Length >= 3
                ? Correlation.Spearman(both.Select(g => profileA[g]).ToArray(), both.Select(g => profileB[g]).ToArray())
                : double.NaN;
            double distance = double.IsNaN(rho) ? 1.0 : 1.0 - rho;
            double cap = Math.Max(0.0, options.CapFraction * distance);
            double total = reference + raw.Sum(r => r.value);
            double scale = Math.Abs(total) > cap ? cap / Math.Abs(total) : 1.0;

            var terms = raw.Select(r => new MarkerTerm(r.marker, r.outcome, r.cell, r.own, r.other, r.share, r.value * scale)).ToList();
            double referenceScaled = reference * scale;
            double decision = margin + referenceScaled;
            foreach (var t in terms) decision += t.Contribution;

            // The prior, on the margin's scale, after the capped terms and outside the cap.
            double prior = 0.0;
            bool priorApplied = false;
            if (priors?.Scale != null && priors.Weights != null && priors.Weights.Count > 0)
            {
                double shift = priors.Scale.PriorShift(leader, runnerUp, PriorWeight(priors.Weights, leader), PriorWeight(priors.Weights, runnerUp));
                if (!double.IsNaN(shift))
                {
                    prior = shift;
                    priorApplied = true;
                    decision += prior;
                }
            }

            return new SecondLook
            {
                Leader = leader,
                RunnerUp = runnerUp,
                ProfileMargin = margin,
                ProfileDistance = distance,
                Cap = cap,
                Scale = scale,
                SeparatingGenes = separating,
                ReferenceContribution = referenceScaled,
                Markers = terms,
                PriorContribution = prior,
                PriorApplied = priorApplied,
                DecisionValue = decision
            };
        }

        /// <summary>
        /// Each gene's share of the margin r(A) - r(B) of a cell between two class profiles: its term in the Spearman
        /// correlation with A (the Pearson correlation of average ranks over the genes the cell detects that A's profile
        /// holds) minus its term in the correlation with B. The shares add up to the margin up to rounding. A correlation
        /// over fewer than <see cref="ProfileClassifier.MinSharedGenes"/> genes, or with no spread, contributes nothing.
        /// </summary>
        public static Dictionary<string, double> MarginShares(Dictionary<string, double> cell,
            IReadOnlyDictionary<string, double> profileA, IReadOnlyDictionary<string, double> profileB)
        {
            var shares = new Dictionary<string, double>(GeneNameUtility.Comparer);
            cell = GeneNameUtility.ToCellAbundances(cell);
            if (cell == null) return shares;
            AddCorrelationTerms(cell, profileA, +1.0, shares);
            AddCorrelationTerms(cell, profileB, -1.0, shares);
            return shares;
        }

        /// <summary>Adds sign times each gene's term of the cell's Spearman correlation with one profile.</summary>
        private static void AddCorrelationTerms(Dictionary<string, double> cell, IReadOnlyDictionary<string, double> profile,
            double sign, Dictionary<string, double> shares)
        {
            if (profile == null) return;
            var genes = new List<string>();
            var x = new List<double>();
            var y = new List<double>();
            foreach (var (gene, abundance) in cell)
            {
                if (!profile.TryGetValue(gene, out double median) || !(median > 0)) continue;
                genes.Add(gene);
                x.Add(abundance);
                y.Add(median);
            }
            if (genes.Count < ProfileClassifier.MinSharedGenes) return;

            var rx = Statistics.Ranks(x, RankDefinition.Average);
            var ry = Statistics.Ranks(y, RankDefinition.Average);
            double mx = rx.Average(), my = ry.Average(), sxx = 0, syy = 0;
            for (int i = 0; i < rx.Length; i++)
            {
                sxx += (rx[i] - mx) * (rx[i] - mx);
                syy += (ry[i] - my) * (ry[i] - my);
            }
            double d = Math.Sqrt(sxx * syy);
            if (!(d > 0)) return;
            for (int i = 0; i < rx.Length; i++)
            {
                double term = sign * (rx[i] - mx) * (ry[i] - my) / d;
                shares[genes[i]] = shares.TryGetValue(genes[i], out double s) ? s + term : term;
            }
        }

        /// <summary>A class's prior weight: 1 when not given, and at least 0.01, as the other methods take it.</summary>
        private static double PriorWeight(IReadOnlyDictionary<string, double> weights, string cls)
        {
            foreach (var (name, weight) in weights)
                if (string.Equals(name, cls, StringComparison.OrdinalIgnoreCase)) return Math.Max(weight, 0.01);
            return 1.0;
        }

        private static double Weight(MarkerStrength strength, MarkerEvidenceOptions options) => strength switch
        {
            MarkerStrength.Normal => options.NormalFraction,
            MarkerStrength.Strong => options.StrongFraction,
            _ => 0.0
        };

        /// <summary>
        /// The percentile of each gene's value among the genes, (rank - 1/2) / count, ties sharing their average rank; a
        /// value that is missing, zero, negative or NaN ranks below every value above zero.
        /// </summary>
        internal static double[] Percentiles(IReadOnlyList<string> genes, IReadOnlyDictionary<string, double> values)
        {
            var v = new double[genes.Count];
            for (int i = 0; i < genes.Count; i++)
                v[i] = values.TryGetValue(genes[i], out double x) && x > 0 ? x : 0.0;
            if (v.Length == 0) return v;
            var ranks = Statistics.Ranks(v, RankDefinition.Average);
            for (int i = 0; i < v.Length; i++) v[i] = (ranks[i] - 0.5) / v.Length;
            return v;
        }
    }
}
