using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace SCPBrowser.Services
{
    /// <summary>
    /// The evidence behind one Profile call, as lines that add up to its decision margin: the profile margin of the call
    /// over the other leading class (the difference of their two correlations), each declared key marker's contribution
    /// toward the call (with its outcome when it did not count), and the prior (the Profile method applies none today).
    /// Everything is read from the result as it is stored, so the ledger of a reopened project is the one of the pass.
    /// <para>
    /// The lines are summed in the order and with the operations of the pass (<see cref="MarkerEvidence"/>), with the
    /// signs turned toward the call, so their sum equals the stored decision margin exactly. The second look's terms are
    /// signed toward the profile leader; when the key markers turned the call to the runner-up, every line is negated.
    /// </para>
    /// </summary>
    public sealed class EvidenceLedger
    {
        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        /// <summary>The class called.</summary>
        public string Call { get; private init; }
        /// <summary>The other of the two leading classes.</summary>
        public string Other { get; private init; }
        /// <summary>The call's correlation minus the other leading class's: negative when the key markers turned the call.</summary>
        public double ProfileMargin { get; private init; }
        /// <summary>Each declared key marker with its contribution toward the call (zero unless counted), in the pass's order.</summary>
        public IReadOnlyList<(MarkerTerm Term, double TowardCall)> Markers { get; private init; }
        /// <summary>The counted markers' contribution toward the call together.</summary>
        public double MarkerEvidence { get; private init; }
        /// <summary>False: the Profile method applies no prior today, so there is no prior line to add.</summary>
        public bool PriorApplied => false;
        /// <summary>Profile margin plus each marker's contribution, in that order: the decision margin.</summary>
        public double DecisionMargin { get; private init; }

        /// <summary>
        /// The ledger of a Profile result with its two leading classes stored; null for the other methods, for a cell
        /// with fewer than two scored classes and for a row stored without its runner-up.
        /// </summary>
        public static EvidenceLedger For(CellTypePredictionResult result)
        {
            if (result == null || ClassifierMethods.Normalize(result.ScorerMethod, null) != ClassifierMethods.Profile) return null;
            var stored = (result.Scores ?? new Dictionary<string, CellTypeScore>()).Take(2).ToList();
            if (stored.Count < 2 || stored[0].Value == null || stored[1].Value == null) return null;

            // The stored order puts the call first and the other leading class second; the profile leader is the one with
            // the higher correlation, ties to the first name in ordinal order, as the profile classifier decides.
            var (call, callScore) = (stored[0].Key, stored[0].Value);
            var (other, otherScore) = (stored[1].Key, stored[1].Value);
            double rCall = callScore.SpearmanCorrelation, rOther = otherScore.SpearmanCorrelation;
            bool callLeads = rCall > rOther || (rCall == rOther && string.CompareOrdinal(call, other) <= 0);
            string leader = callLeads ? call : other;

            // The pass: decision = (r(leader) - r(runner-up)) + 0 + each contribution toward the leader, in order.
            double leaderMargin = callLeads ? rCall - rOther : rOther - rCall;
            double decision = leaderMargin + 0.0;
            var markers = new List<(MarkerTerm, double)>();
            foreach (var term in result.MarkerTerms ?? Array.Empty<MarkerTerm>())
            {
                if (term == null) continue;
                decision += term.Contribution;
                markers.Add((term, callLeads ? term.Contribution : -term.Contribution));
            }
            double towardCall = callLeads ? decision : -decision;
            double markerEvidence = 0.0;
            foreach (var (_, value) in markers) markerEvidence += value;

            return new EvidenceLedger
            {
                Call = call,
                Other = other,
                ProfileMargin = callLeads ? leaderMargin : -leaderMargin,
                Markers = markers,
                MarkerEvidence = markerEvidence,
                DecisionMargin = towardCall,
            };
        }

        /// <summary>The ledger on one line, for the diagnostics export (invariant numbers, six decimals).</summary>
        public string OneLine()
        {
            var parts = new List<string> { "profile margin " + Signed(ProfileMargin, "F6") + " against " + Other };
            foreach (var (term, value) in Markers) parts.Add(MarkerLine(term, value, "F6"));
            parts.Add("prior: not applied");
            parts.Add("decision margin " + Signed(DecisionMargin, "F6"));
            return string.Join("; ", parts);
        }

        /// <summary>
        /// The evidence block shown on hover for a result: empty for every method but Profile and when the ledger cannot
        /// be read; otherwise "Evidence for &lt;call&gt;:" and one indented line per item, four decimals.
        /// </summary>
        public static string Describe(CellTypePredictionResult result)
        {
            var ledger = For(result);
            if (ledger == null) return "";
            var sb = new StringBuilder();
            sb.Append("\nEvidence for ").Append(ledger.Call).Append(':');
            sb.Append("\n   profile margin ").Append(Signed(ledger.ProfileMargin, "F4")).Append(" against ").Append(ledger.Other);
            foreach (var (term, value) in ledger.Markers) sb.Append("\n   ").Append(MarkerLine(term, value, "F4"));
            sb.Append("\n   prior: not applied");
            sb.Append("\n   decision margin ").Append(Signed(ledger.DecisionMargin, "F4"));
            return sb.ToString();
        }

        /// <summary>The value written to the export for a number of the ledger: invariant, round-trip.</summary>
        public static string Number(double value) => value.ToString("R", Inv);

        private static string MarkerLine(MarkerTerm term, double towardCall, string format)
        {
            var m = term.Marker;
            string name = $"{m.Gene} for {m.Class}, {m.Strength}, expected {(m.Direction == MarkerDirection.High ? "high" : "low")}";
            return term.Outcome == MarkerOutcome.Counted
                ? name + ": " + Signed(towardCall, format)
                : name + ": " + OutcomeText(term.Outcome);
        }

        private static string OutcomeText(MarkerOutcome outcome) => outcome switch
        {
            MarkerOutcome.Off => "off",
            MarkerOutcome.NotForTheLeadingClasses => "not for the two leading classes",
            MarkerOutcome.NotInReference => "not in the reference",
            MarkerOutcome.ReferenceDisagrees => "the reference disagrees with its direction",
            MarkerOutcome.NotDetected => "not detected in the cell",
            MarkerOutcome.NotAppliedNoRunnerUp => "not applied, fewer than two classes scored",
            _ => outcome.ToString()
        };

        private static string Signed(double value, string format) =>
            (value >= 0 ? "+" : "-") + Math.Abs(value).ToString(format, Inv);
    }
}
