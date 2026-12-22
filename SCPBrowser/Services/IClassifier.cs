using System;
using System.Collections.Generic;
using System.Linq;

namespace SCPBrowser.Services
{
    /// <summary>
    /// A cell-type classifier the app can select between at runtime (<see cref="ClassifierMethods.Create"/>). Every
    /// implementation (Profile, QScore, Standard) returns the SAME wire type (<see cref="CellTypePredictionResult"/>),
    /// which every downstream consumer reads: DataPoint, the scatter builders, the hover tooltip, RunDetails, PLP export,
    /// the confidence-threshold slider.
    /// </summary>
    public interface IClassifier
    {
        /// <summary>
        /// The method's stored name: <see cref="ClassifierMethods.Profile"/>, <see cref="ClassifierMethods.QScore"/> or
        /// <see cref="ClassifierMethods.Standard"/>. Persisted per prediction and used to gate method-specific display.
        /// </summary>
        string MethodName { get; }

        /// <summary>Per-class marker/signature sets, for the diagnostics consumers. May be null.</summary>
        IReadOnlyDictionary<string, HashSet<string>> MarkerSets { get; }

        /// <summary>
        /// The channels its reference gives nothing to work with, each with the reason: they have the same value for every
        /// class in every cell and take no part in a call. Empty when all of them can.
        /// </summary>
        IReadOnlyList<string> SilentChannels => Array.Empty<string>();

        CellTypePredictionResult PredictCellType(
            Dictionary<string, double> abundances,
            Dictionary<string, HashSet<string>> keyMarkers,
            HashSet<string> excludedCellTypes,
            Dictionary<string, double> priorWeights);
    }

    /// <summary>The classifier SCPBrowser has always shipped — a thin, behaviour-identical wrapper over CellTypePredictor.</summary>
    public sealed class StandardClassifier : IClassifier
    {
        private readonly CellTypePredictor _predictor;
        public StandardClassifier(TranscriptomicDatabase database) => _predictor = new CellTypePredictor(database);

        public string MethodName => "Standard";
        public IReadOnlyDictionary<string, HashSet<string>> MarkerSets => _predictor.CellTypeMarkers;
        public IReadOnlyList<string> SilentChannels => _predictor.CellTypeMarkers.Values.Any(markers => markers.Count > 0) ? Array.Empty<string>()
            : new[] { "marker enrichment and marker coverage (no gene is a marker: present in at most two cell types and expressed by enough of their cells)" };

        public CellTypePredictionResult PredictCellType(
            Dictionary<string, double> abundances,
            Dictionary<string, HashSet<string>> keyMarkers,
            HashSet<string> excludedCellTypes,
            Dictionary<string, double> priorWeights)
            => _predictor.PredictCellType(abundances, keyMarkers, excludedCellTypes, priorWeights);
    }

    /// <summary>
    /// The quantitative redesign, adapted to the shared wire type. It runs at EQUAL channel weights — the live
    /// configuration, since production has no calibration step and no labels for unknown cells (weights learned from
    /// labels are one named line of the benchmark). The adapter materialises an ORDERED, best-first Scores dictionary because the
    /// confidence-threshold slider reads Scores.First() as the winning class, and recomputes key-marker evidence
    /// (found/missing + adjustment) so the tooltip's ✓/✗ lines survive. The three shipped-only per-class fields
    /// (specificity / hypergeometric p / coverage) have no redesign analogue and are left at neutral defaults;
    /// display of them is gated to the Standard method so the redesign never shows fake zeros.
    /// </summary>
    public sealed class QuantitativeClassifier : IClassifier
    {
        private readonly QuantitativeCellTypeScorer _scorer;
        public QuantitativeClassifier(TranscriptomicDatabase database) => _scorer = new QuantitativeCellTypeScorer(database);

        public string MethodName => "Quantitative";
        public IReadOnlyDictionary<string, HashSet<string>> MarkerSets => _scorer.Signatures;
        public IReadOnlyList<string> SilentChannels
        {
            get
            {
                var silent = new List<string>();
                if (_scorer.Signatures.Values.All(signature => signature.Count == 0))
                    silent.Add("signature rank and AUROC (no gene is higher in one cell type than in every other)");
                if (!_scorer.HasDetectionEvidence)
                    silent.Add("detection likelihood (no gene is detected in clearly different shares of the cell types' cells)");
                return silent;
            }
        }

        /// <summary>The weight of each channel in the pooled score, in channel order.</summary>
        public IReadOnlyList<double> ChannelWeights => _scorer.ChannelWeights;

        /// <summary>Other weights than the live, equal ones: only the benchmark's learned-weights line sets them.</summary>
        internal void SetChannelWeights(IReadOnlyList<double> weights) => _scorer.SetChannelWeights(weights);

        public CellTypePredictionResult PredictCellType(
            Dictionary<string, double> abundances,
            Dictionary<string, HashSet<string>> keyMarkers,
            HashSet<string> excludedCellTypes,
            Dictionary<string, double> priorWeights)
        {
            abundances = GeneNameUtility.ToCellAbundances(abundances);
            var r = _scorer.Score(abundances, keyMarkers, excludedCellTypes, priorWeights);
            var result = new CellTypePredictionResult { ScorerMethod = "Quantitative" };
            if (r.TopClass == null || r.Probabilities.Count == 0) return result;

            double median = abundances.Count > 0
                ? abundances.Values.OrderBy(x => x).ElementAt(abundances.Count / 2) : 0.0;

            // The prior term the scorer applied to each candidate class: ln(normalised weight / uniform), over the
            // classes that were not excluded, a missing weight counting as 1 and every weight at least 0.01.
            var priorAdjustment = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            if (priorWeights != null && priorWeights.Count > 0)
            {
                var clamped = r.Probabilities.Keys.ToDictionary(c => c, c => Math.Max(priorWeights.TryGetValue(c, out var w) ? w : 1.0, 0.01),
                                                                StringComparer.OrdinalIgnoreCase);
                double total = 0;
                foreach (var c in r.Probabilities.Keys) total += clamped[c];
                double uniform = 1.0 / r.Probabilities.Count;
                foreach (var c in r.Probabilities.Keys) priorAdjustment[c] = Math.Log(clamped[c] / total / uniform);
            }

            // Insert best-first so Scores.First() is the winner (matches CellTypePredictor's OrderByDescending pattern).
            // The scorer's own winner goes first: on a tie it was chosen by the profile correlation, not by order.
            foreach (var kv in r.Probabilities.OrderBy(p => string.Equals(p.Key, r.TopClass, StringComparison.Ordinal) ? 0 : 1)
                                              .ThenByDescending(p => p.Value))
            {
                string cls = kv.Key;
                var score = new CellTypeScore
                {
                    CompositeScore = kv.Value,
                    SpearmanCorrelation = r.Channels.TryGetValue(cls, out var ch) ? ch[0] : 0.0,
                    Channels = ch == null ? null : (double[])ch.Clone(),
                    PriorAdjustment = priorAdjustment.TryGetValue(cls, out var prior) ? prior : 0.0,
                    // No redesign analogue — neutral so a stray read is harmless; display gated to Standard anyway.
                    SpecificityScore = 0.0,
                    HypergeometricPValue = 1.0,
                    MarkerCoverage = 0.0
                };

                // Recompute marker evidence so the tooltip's found/missing lines and the adjustment survive.
                if (keyMarkers != null && keyMarkers.TryGetValue(cls, out var markers) && markers.Count > 0)
                {
                    double adj = 0;
                    foreach (var m in markers)
                    {
                        if (abundances.TryGetValue(m, out var ab)) { score.MarkersFound[m] = ab; adj += ab > median ? 0.3 : 0.1; }
                        else { score.MarkersMissing.Add(m); adj -= 0.1; }
                    }
                    score.KeyMarkerAdjustment = adj;
                }

                result.Scores[cls] = score;
            }

            var top = result.Scores.First();
            result.TopCellType = top.Key;
            result.TopScore = top.Value;
            result.Confidence = r.Confidence;
            result.ScorerMethod = "Quantitative";
            return result;
        }
    }
}
