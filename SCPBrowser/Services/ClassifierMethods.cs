using System;
using System.Collections.Generic;
using System.Linq;

namespace SCPBrowser.Services
{
    /// <summary>
    /// The classification methods a project can use, under the names stored with its classifications and in its
    /// "classification_method" setting: "Profile" (profile correlation with a second look at the two leading classes),
    /// "Quantitative" (shown as QScore) and "Standard". One place that names them, builds their classifier and says
    /// which displays apply to each, so a new method cannot be half known.
    /// </summary>
    public static class ClassifierMethods
    {
        public const string Profile = "Profile";
        public const string QScore = "Quantitative";
        public const string Standard = "Standard";

        /// <summary>Every method, in the order the selector lists them.</summary>
        public static IReadOnlyList<string> All { get; } = new[] { Profile, QScore, Standard };

        /// <summary>
        /// The stored name of a method written in any case, or <paramref name="fallback"/> when the text names none of
        /// them (including null and empty).
        /// </summary>
        public static string Normalize(string method, string fallback)
        {
            foreach (string known in All)
                if (string.Equals(method?.Trim(), known, StringComparison.OrdinalIgnoreCase)) return known;
            return fallback;
        }

        /// <summary>The name shown to the user for a stored method name.</summary>
        public static string DisplayName(string method) => Normalize(method, null) switch
        {
            Profile => "Profile correlation",
            QScore => "QScore classifier",
            Standard => "Standard (4-metric)",
            _ => method ?? ""
        };

        /// <summary>
        /// The version of a method's calculation, raised with every change that gives the same cell other numbers. It is
        /// stored with each pass, so a call made by an earlier one is kept, recognised and named as such
        /// (<see cref="WhyOtherwise"/>), never replaced on its own. Standard 2: the enrichment p-value is summed over
        /// its tail instead of being lost to rounding, a class without a correlation is not scored, and a call among one class has
        /// no confidence. QScore got the last two rules too but keeps its version: they concern only values that are all equal
        /// and calls among one class, and raising it would mark every stored QScore call as earlier.
        /// </summary>
        public static int CalculationVersion(string method) => Normalize(method, null) == Standard ? 2 : 1;

        /// <summary>True for a stored call its method would now compute otherwise.</summary>
        public static bool IsEarlierCalculation(CellTypePredictionResult result) =>
            result != null && result.CalculationVersion > 0 && result.CalculationVersion < CalculationVersion(result.ScorerMethod);

        /// <summary>
        /// Why a pass would not make a stored call the same way now, as the end of "1 cell type call was made ...": an earlier
        /// calculation of its method, or what its reader found (<see cref="CellTypePredictionResult.MadeOtherwise"/>); null
        /// when nothing says so.
        /// </summary>
        public static string WhyOtherwise(CellTypePredictionResult result)
        {
            if (result?.TopCellType == null) return null;
            string calculation = IsEarlierCalculation(result) ? $"with an earlier calculation of the {Normalize(result.ScorerMethod, "")} method" : null;
            return calculation == null || result.MadeOtherwise == null ? calculation ?? result.MadeOtherwise : $"{calculation}, {result.MadeOtherwise}";
        }

        /// <summary>
        /// What the Explorer's header and the PLP settings file say of the calls shown: how many a pass would not make the
        /// same way now, and why, and how many cells of the project have none (<paramref name="notClassified"/>), each with
        /// what the user can do about it. Empty when every cell has a call made as now.
        /// </summary>
        public static string StoredCallsNote(IEnumerable<CellTypePredictionResult> results, int notClassified = 0)
        {
            var calls = (results ?? Enumerable.Empty<CellTypePredictionResult>()).Where(r => r?.TopCellType != null).ToList();
            string otherwise = MadeOtherwiseSentence(calls);
            bool markers = calls.Count > 0 && string.Equals(calls[0].ScorerMethod, MarkerClassificationService.MarkerScorerMethod, StringComparison.OrdinalIgnoreCase);
            string action = markers ? "Classify cells (Project Browser, Marker Classes)" : "Reclassify All Cells";

            var notes = new List<string>();
            if (otherwise.Length > 0)
                notes.Add($"{otherwise}; {action} updates {(calls.Count(call => WhyOtherwise(call) != null) == 1 ? "it" : "them")}");
            if (notClassified > 0)
                notes.Add(calls.Count == 0 ? $"no cell is classified; {action} classifies them"
                    : $"{Number(notClassified)} cell{(notClassified == 1 ? " is" : "s are")} not classified; {action} classifies {(notClassified == 1 ? "it" : "them")}");
            return string.Join("  |  ", notes);
        }

        /// <summary>
        /// "24 cell type calls were made with other prior weights than the project has now, 3 before ...": the calls a pass
        /// would not make the same way now, by reason, the most frequent first; empty when there are none.
        /// </summary>
        public static string MadeOtherwiseSentence(IEnumerable<CellTypePredictionResult> results) =>
            string.Join(", ", results.GroupBy(WhyOtherwise).Where(g => g.Key != null)
                .OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal)
                .Select((g, i) => Number(g.Count()) + (i > 0 ? "" : g.Count() == 1 ? " cell type call was made" : " cell type calls were made") + " " + g.Key));

        private static string Number(int n) => n.ToString(System.Globalization.CultureInfo.InvariantCulture);

        /// <summary>
        /// Builds the classifier of a method over a reference. Profile and QScore need at least two classes; with fewer
        /// the Standard classifier is built, which tolerates them (its <see cref="IClassifier.MethodName"/> says so).
        /// A name that is none of the three builds Standard.
        /// </summary>
        public static IClassifier Create(string method, TranscriptomicDatabase reference)
        {
            bool twoClasses = (reference?.CellTypeProfiles?.Count ?? 0) >= 2;
            return Normalize(method, Standard) switch
            {
                Profile when twoClasses => new ProfileMethodClassifier(reference),
                QScore when twoClasses => new QuantitativeClassifier(reference),
                _ => new StandardClassifier(reference)
            };
        }

        /// <summary>
        /// What the reference browser and the end of a classification say when a reference gives a method's channels nothing
        /// to work with (<see cref="IClassifier.SilentChannels"/>); empty otherwise.
        /// </summary>
        public static string SilentChannelsNote(string method, TranscriptomicDatabase reference)
        {
            if ((reference?.CellTypeProfiles?.Count ?? 0) == 0) return "";
            var silent = Create(method, reference).SilentChannels;
            return silent.Count == 0 ? ""
                : $"With this reference part of the {DisplayName(method)} method has nothing to work with: {string.Join("; ", silent)}. The calls rest on its other metrics.";
        }

        /// <summary>
        /// True when a result of this method carries the Standard scorer's specificity, hypergeometric p-value and
        /// coverage; every other method leaves them at neutral defaults, which must not be shown as measured.
        /// </summary>
        public static bool HasStandardMetrics(string method) => Normalize(method, null) == Standard;

        /// <summary>
        /// False for the Profile method, true for every other (QScore, Standard and marker results). The confidence
        /// threshold control compares a relative assignment share between 0 and 1, not a calibrated probability; the
        /// Profile method's confidence is its decision margin, a difference of correlations, which that control does
        /// not measure, so it is not applied there.
        /// </summary>
        public static bool ConfidenceThresholdApplies(string method) => Normalize(method, null) != Profile;

        /// <summary>
        /// True when the confidence threshold control applies to this result: for every method whose confidence is an
        /// assignment share (<see cref="ConfidenceThresholdApplies(string)"/>), and for a Profile result read on its reference's
        /// own scale, whose confidence is then the margin percentile of its call, between 0 and 1. A Profile result
        /// without that scale keeps its raw decision margin, which the control does not measure. A call with no
        /// runner-up has no margin, so a percentile stored from the old 0 does not put it on the scale.
        /// </summary>
        public static bool ConfidenceThresholdAppliesTo(CellTypePredictionResult result) =>
            result != null && !HasNoMargin(result) && !HasNoConfidence(result)
            && (ConfidenceThresholdApplies(result.ScorerMethod) || !double.IsNaN(result.MarginPercentile));

        /// <summary>
        /// False for the Profile method, which applies no prior weights (a prior adjustment of a Profile result was never
        /// computed and is not shown as zero); true for every other method.
        /// </summary>
        public static bool AppliesPriors(string method) => Normalize(method, null) != Profile;

        /// <summary>
        /// A class's key-marker adjustment as shown after its score: for the Profile method its markers' contribution to
        /// the decision margin, with three decimals; for the others the adjustment as it has always been shown.
        /// </summary>
        public static string DescribeMarkerAdjustment(string method, double adjustment) =>
            AppliesPriors(method)
                ? $" (marker: {adjustment:+0.0;-0.0})"
                : " (markers: " + adjustment.ToString("+0.000;-0.000", System.Globalization.CultureInfo.InvariantCulture) + " on the margin)";

        /// <summary>
        /// A result's confidence as shown to the user: a percentage for the methods whose confidence is a relative
        /// assignment share, as it has always been shown, and "decision margin" with three decimals for the Profile method.
        /// </summary>
        public static string DescribeConfidence(string method, double confidence) =>
            ConfidenceThresholdApplies(method)
                ? $"{confidence:P1} confidence"
                : "decision margin " + confidence.ToString("F3", System.Globalization.CultureInfo.InvariantCulture);

        /// <summary>
        /// A result's confidence as shown to the user, with what it rests on: for the Profile method its raw decision
        /// margin and the two raw correlations it separates, "decision margin 0.013 (0.912 H1975 against 0.899 R67)",
        /// the classifier's call first and its runner-up second, as stored, whatever label the result is shown with;
        /// "runner-up not available" when the runner-up was not stored (a row saved before the per-class values were).
        /// For the other methods the text of <see cref="DescribeConfidence(string, double)"/>, marked when the call was made
        /// with an earlier calculation. A Profile result stored
        /// before the margin had its own field shows its confidence, which then held the margin.
        /// </summary>
        public static string DescribeConfidence(CellTypePredictionResult result)
        {
            if (result == null) return "";
            if (HasNoConfidence(result))
                return "no confidence: only one class could be scored";
            if (ConfidenceThresholdApplies(result.ScorerMethod))
                return DescribeConfidence(result.ScorerMethod, result.Confidence) + (IsEarlierCalculation(result) ? " (earlier calculation)" : "");

            var inv = System.Globalization.CultureInfo.InvariantCulture;
            double margin = double.IsNaN(result.DecisionMargin) ? result.Confidence : result.DecisionMargin;
            string text = HasNoMargin(result) ? "no decision margin" : "decision margin " + margin.ToString("F3", inv);
            var (call, callScore) = Ranked(result, 0);
            // On the reference's own scale the confidence is the margin's percentile: said as such, before the raw margin.
            // A call with no runner-up has no margin, so a percentile stored from the old 0 is not shown.
            if (!HasNoMargin(result) && !double.IsNaN(result.MarginPercentile))
                text = "margin percentile " + result.MarginPercentile.ToString("F3", inv)
                       + (call == null ? "" : " among the reference cells of " + call) + "; " + text;
            if (call == null) return text;
            var (runnerUp, runnerUpScore) = Ranked(result, 1);
            string first = callScore.SpearmanCorrelation.ToString("F3", inv) + " " + call;
            return runnerUp == null
                ? text + " (" + first + "; runner-up not available)"
                : text + " (" + first + " against " + runnerUpScore.SpearmanCorrelation.ToString("F3", inv) + " " + runnerUp + ")";
        }

        /// <summary>
        /// True for a Profile call with no runner-up (fewer than two classes could be scored): it has no decision margin.
        /// The classifier stores none (NaN); a project classified before that stored 0, and a row saved before the margin
        /// had its own field kept it in the confidence. Every reader shows such a margin blank, never as 0.
        /// </summary>
        public static bool HasNoMargin(CellTypePredictionResult result)
        {
            if (result == null || ConfidenceThresholdApplies(result.ScorerMethod)) return false;
            double margin = double.IsNaN(result.DecisionMargin) ? result.Confidence : result.DecisionMargin;
            return (result.Scores?.Count ?? 0) < 2 && (double.IsNaN(margin) || margin == 0);
        }

        /// <summary>
        /// True for a call whose confidence is a share among the classes when only one class could be scored: its share is
        /// always 1, so the classifier stores none (NaN).
        /// </summary>
        public static bool HasNoConfidence(CellTypePredictionResult result) =>
            result?.TopCellType != null && ConfidenceThresholdApplies(result.ScorerMethod) && double.IsNaN(result.Confidence);

        /// <summary>
        /// The classifier a pass uses with the user's marker strengths and directions (by cell type and gene, as the
        /// project stores them): for the Profile method one bound to them; every other classifier, and a Profile
        /// classifier given no options, is returned as it is.
        /// </summary>
        public static IClassifier WithMarkerOptions(IClassifier classifier,
            IReadOnlyDictionary<string, Dictionary<string, MarkerDeclaration>> markerOptions) =>
            classifier is ProfileMethodClassifier profile && markerOptions != null && markerOptions.Count > 0
                ? profile.WithMarkerOptions(markerOptions)
                : classifier;

        /// <summary>
        /// The runner-up of a result: the second class of the classifier's stored order, in which its call comes first,
        /// with its scores; null when no second class was scored or stored. It does not depend on the label the result
        /// is shown with (under the confidence threshold a result shown as Undetermined keeps its order). For the Profile
        /// method it is the other of the two leading classes, also when the key markers turned the call.
        /// </summary>
        public static (string Class, CellTypeScore Score) RunnerUp(CellTypePredictionResult result) => Ranked(result, 1);

        /// <summary>
        /// The class the classifier called, first in its stored order, with its scores; null when none was stored. It is
        /// named apart from the label shown, which can be an outcome (Unassigned, Undetermined).
        /// </summary>
        public static (string Class, CellTypeScore Score) BestClass(CellTypePredictionResult result) => Ranked(result, 0);

        /// <summary>The class at <paramref name="rank"/> of a result's stored order (0 is the classifier's call), or nulls.</summary>
        private static (string Class, CellTypeScore Score) Ranked(CellTypePredictionResult result, int rank)
        {
            if (result?.Scores == null) return (null, null);
            int i = 0;
            foreach (var (cls, score) in result.Scores)
                if (i++ == rank) return (cls, score);
            return (null, null);
        }
    }

    /// <summary>
    /// The Profile method on the shared wire type: <see cref="ProfileClassifier"/> scores the cell against every class
    /// that is not excluded, and <see cref="MarkerEvidence"/> takes its second look at the two leading classes with the
    /// user's key markers, each with the strength and direction the user set (<see cref="WithMarkerOptions"/>; Normal and
    /// expected high when none is set), and its line kept in <see cref="CellTypePredictionResult.MarkerTerms"/>; without
    /// markers the call is the profile's. <see cref="CellTypePredictionResult.Scores"/>
    /// holds the scored classes, the call first and then by correlation, with the correlation as both the composite
    /// score and the Spearman value; a class that could not be scored is left out rather than shown with a made-up
    /// value. <see cref="CellTypePredictionResult.DecisionMargin"/>, and for now <see cref="CellTypePredictionResult.Confidence"/>,
    /// is the raw decision margin: how far the decision value is from turning the call over (the profile margin plus the
    /// second look), none (NaN) when only one class could be scored, as there is no runner-up to measure it against.
    /// Prior weights are not applied to this method.
    /// </summary>
    public sealed class ProfileMethodClassifier : IClassifier
    {
        private readonly ProfileClassifier _classifier;
        private readonly MarkerEvidenceOptions _secondLook;
        private readonly IReadOnlyDictionary<string, Dictionary<string, MarkerDeclaration>> _markerOptions;

        /// <param name="reference">A reference with at least two class profiles.</param>
        /// <param name="secondLook">Settings of the second look; the defaults when null.</param>
        public ProfileMethodClassifier(TranscriptomicDatabase reference, MarkerEvidenceOptions secondLook = null)
        {
            _classifier = new ProfileClassifier(reference);
            _secondLook = secondLook ?? MarkerEvidenceOptions.Default;
        }

        private ProfileMethodClassifier(ProfileClassifier classifier, MarkerEvidenceOptions secondLook,
            IReadOnlyDictionary<string, Dictionary<string, MarkerDeclaration>> markerOptions)
        {
            _classifier = classifier;
            _secondLook = secondLook;
            _markerOptions = markerOptions;
        }

        /// <summary>
        /// The same classifier, its key markers taking the strengths and directions given (by cell type and gene). The
        /// options are copied, so a later change to them cannot reach a pass already bound to this classifier.
        /// </summary>
        public ProfileMethodClassifier WithMarkerOptions(IReadOnlyDictionary<string, Dictionary<string, MarkerDeclaration>> markerOptions) =>
            new(_classifier, _secondLook, Copy(markerOptions));

        private static Dictionary<string, Dictionary<string, MarkerDeclaration>> Copy(
            IReadOnlyDictionary<string, Dictionary<string, MarkerDeclaration>> options)
        {
            if (options == null) return null;
            var copy = new Dictionary<string, Dictionary<string, MarkerDeclaration>>(StringComparer.OrdinalIgnoreCase);
            foreach (var (cellType, genes) in options)
            {
                if (cellType == null || genes == null) continue;
                if (!copy.TryGetValue(cellType, out var target)) copy[cellType] = target = new Dictionary<string, MarkerDeclaration>(GeneNameUtility.Comparer);
                foreach (var (gene, declared) in genes)
                    if (gene != null && declared != null) target[gene] = declared;
            }
            return copy;
        }

        /// <summary>Settings of the second look this classifier uses.</summary>
        public MarkerEvidenceOptions SecondLook => _secondLook;

        /// <summary>
        /// A key marker's strength and direction: those set for its cell type and gene (names matched without case), or
        /// Normal and expected high.
        /// </summary>
        public MarkerDeclaration Declaration(string cellType, string gene)
        {
            if (_markerOptions != null)
                foreach (var (type, genes) in _markerOptions)
                    if (string.Equals(type, cellType, StringComparison.OrdinalIgnoreCase) && genes != null)
                        foreach (var (name, declared) in genes)
                            if (declared != null && GeneNameUtility.Comparer.Equals(name, gene))
                                return new MarkerDeclaration(gene, cellType, declared.Direction, declared.Strength);
            return new MarkerDeclaration(gene, cellType);
        }

        public string MethodName => ClassifierMethods.Profile;

        /// <summary>The Profile method keeps no marker sets of its own.</summary>
        public IReadOnlyDictionary<string, HashSet<string>> MarkerSets => null;

        public CellTypePredictionResult PredictCellType(
            Dictionary<string, double> abundances,
            Dictionary<string, HashSet<string>> keyMarkers,
            HashSet<string> excludedCellTypes,
            Dictionary<string, double> priorWeights)
        {
            var result = new CellTypePredictionResult { ScorerMethod = ClassifierMethods.Profile };
            var markers = (keyMarkers ?? new Dictionary<string, HashSet<string>>())
                .OrderBy(kv => kv.Key, StringComparer.Ordinal)
                .SelectMany(kv => (kv.Value ?? new HashSet<string>()).OrderBy(g => g, StringComparer.Ordinal)
                                                                     .Select(g => Declaration(kv.Key, g)))
                .ToList();
            var look = Call(result, GeneNameUtility.ToCellAbundances(abundances), keyMarkers, excludedCellTypes, markers);

            // The declared markers are recorded here and only here, whatever the cell gave: the second look's lines when
            // it had one, otherwise each declared marker as not applied (no gene detected, no class scored, or one).
            result.MarkerTerms = look != null && markers.Count > 0 ? look.Markers : NotApplied(markers);
            return result;
        }

        /// <summary>
        /// Scores the cell into <paramref name="result"/> (the call, the scored classes and the decision margin) and returns
        /// its second look, or null when it has none: no gene detected, no class scored, or only one. Leaves the marker
        /// lines to the caller.
        /// </summary>
        private SecondLook Call(CellTypePredictionResult result, Dictionary<string, double> abundances,
            Dictionary<string, HashSet<string>> keyMarkers, HashSet<string> excludedCellTypes, List<MarkerDeclaration> markers)
        {
            if (abundances == null || abundances.Count == 0) return null;
            var profile = _classifier.Score(abundances, excludedCellTypes);
            if (profile.TopClass == null) return null;

            var look = MarkerEvidence.Evaluate(_classifier, profile, abundances, markers, _secondLook);

            string call = look?.Call ?? profile.TopClass;
            var scored = profile.Classes.Where(c => c.IsScored).ToList();
            double median = abundances.Values.OrderBy(x => x).ElementAt(abundances.Count / 2);
            foreach (var c in scored.OrderBy(c => string.Equals(c.Class, call, StringComparison.Ordinal) ? 0 : 1))
            {
                var score = new CellTypeScore
                {
                    CompositeScore = c.Correlation,
                    SpearmanCorrelation = c.Correlation,
                    SpecificityScore = 0.0,
                    HypergeometricPValue = 1.0,
                    MarkerCoverage = 0.0,
                    KeyMarkerAdjustment = look == null ? 0.0 : MarkerShare(look, c.Class)
                };
                if (keyMarkers != null && keyMarkers.TryGetValue(c.Class, out var declared) && declared != null)
                    foreach (string gene in declared)
                    {
                        if (abundances.TryGetValue(gene, out double value)) score.MarkersFound[gene] = value;
                        else score.MarkersMissing.Add(gene);
                    }
                result.Scores[c.Class] = score;
            }

            result.TopCellType = call;
            result.TopScore = result.Scores[call];
            result.DecisionMargin = look == null ? double.NaN : Math.Abs(look.DecisionValue);
            result.Confidence = result.DecisionMargin;
            return look;
        }

        /// <summary>
        /// Each declared marker (a repeated gene and class pair once) with the outcome of a cell that has no second look,
        /// because fewer than two classes could be scored (none when the cell detects no gene): not applied (or off), no
        /// share computed, nothing contributed. Null when no marker was declared.
        /// </summary>
        private static IReadOnlyList<MarkerTerm> NotApplied(List<MarkerDeclaration> markers)
        {
            if (markers.Count == 0) return null;
            var seen = new HashSet<(string, string)>();
            var terms = new List<MarkerTerm>();
            foreach (var marker in markers)
            {
                if (marker?.Gene == null || marker.Class == null) continue;
                if (!seen.Add((marker.Gene.ToUpperInvariant(), marker.Class.ToUpperInvariant()))) continue;
                var outcome = marker.Strength == MarkerStrength.Off ? MarkerOutcome.Off : MarkerOutcome.NotAppliedNoRunnerUp;
                terms.Add(new MarkerTerm(marker, outcome, double.NaN, double.NaN, double.NaN, double.NaN, 0.0));
            }
            return terms;
        }

        /// <summary>What a class's own markers added in its favour (the second look's terms are signed toward the leader).</summary>
        private static double MarkerShare(SecondLook look, string cls)
        {
            double sum = 0.0;
            foreach (var term in look.Markers)
                if (string.Equals(term.Marker.Class, cls, StringComparison.OrdinalIgnoreCase)) sum += term.Contribution;
            return string.Equals(cls, look.Leader, StringComparison.OrdinalIgnoreCase) ? sum
                 : string.Equals(cls, look.RunnerUp, StringComparison.OrdinalIgnoreCase) ? -sum
                 : 0.0;
        }
    }
}
