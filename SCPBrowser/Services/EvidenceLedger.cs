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
    /// signs turned toward the call. The second look's terms are signed toward the profile leader; when the key markers
    /// turned the call to the runner-up, every line is negated.
    /// </para>
    /// <para>
    /// The ledger is shown as complete, with its sum, only when its lines add up to the stored decision margin. When they
    /// do not (a result stored before its marker lines were kept, or a second look with a term the result does not keep,
    /// such as the separating genes' share), it says how much of the stored margin is evidence not stored with the result
    /// and prints no sum. Without a stored runner-up (one class scored, or none) it shows the declared markers, each with
    /// why it was not applied, and no profile margin.
    /// </para>
    /// </summary>
    public sealed class EvidenceLedger
    {
        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        /// <summary>How far the sum of the lines may be from the stored decision margin for the ledger to be complete.</summary>
        public const double Tolerance = 1e-9;

        /// <summary>The class called; null for a cell with no call.</summary>
        public string Call { get; private init; }
        /// <summary>The other of the two leading classes; null when no runner-up was stored (one class scored, or none).</summary>
        public string Other { get; private init; }
        /// <summary>
        /// The call's correlation minus the other leading class's: negative when the key markers turned the call. NaN
        /// without a runner-up.
        /// </summary>
        public double ProfileMargin { get; private init; }
        /// <summary>
        /// Each declared key marker with its contribution toward the call (zero unless counted; NaN without a runner-up),
        /// in the pass's order.
        /// </summary>
        public IReadOnlyList<(MarkerTerm Term, double TowardCall)> Markers { get; private init; }
        /// <summary>
        /// The counted markers' contribution toward the call together. NaN without a runner-up, and when the result keeps
        /// no marker lines and its lines do not add up to its stored decision margin (the marker evidence is not known).
        /// </summary>
        public double MarkerEvidence { get; private init; }
        /// <summary>False: the Profile method applies no prior today, so there is no prior line to add.</summary>
        public bool PriorApplied => false;
        /// <summary>
        /// Profile margin plus each marker's contribution, in that order: the sum of the lines, equal to the stored decision
        /// margin when <see cref="IsComplete"/>. NaN without a runner-up.
        /// </summary>
        public double DecisionMargin { get; private init; }
        /// <summary>The decision margin stored with the result (NaN when none was stored).</summary>
        public double StoredDecisionMargin { get; private init; }
        /// <summary>True when the lines add up to the stored decision margin (within <see cref="Tolerance"/>).</summary>
        public bool IsComplete { get; private init; }
        /// <summary>
        /// The part of the stored decision margin the lines do not account for, toward the call: evidence not stored with
        /// the result. Zero when complete; NaN without a runner-up or a stored decision margin.
        /// </summary>
        public double NotStored => Other == null || double.IsNaN(StoredDecisionMargin) ? double.NaN
                                 : IsComplete ? 0.0 : StoredDecisionMargin - DecisionMargin;

        private bool _markerLinesStored;

        /// <summary>
        /// The ledger of a Profile result. Null for the other methods, and for a Profile result with no runner-up stored
        /// and no declared marker (there is nothing to show beyond the call).
        /// </summary>
        public static EvidenceLedger For(CellTypePredictionResult result)
        {
            if (result == null || ClassifierMethods.Normalize(result.ScorerMethod, null) != ClassifierMethods.Profile) return null;
            var stored = (result.Scores ?? new Dictionary<string, CellTypeScore>()).Take(2).ToList();
            var terms = (result.MarkerTerms ?? Array.Empty<MarkerTerm>()).Where(t => t != null).ToList();

            if (stored.Count < 2 || stored[0].Value == null || stored[1].Value == null)
            {
                // No runner-up: no profile margin, no second look to sum; each declared marker with why it did not count.
                if (terms.Count == 0) return null;
                return new EvidenceLedger
                {
                    Call = result.TopCellType,
                    Other = null,
                    ProfileMargin = double.NaN,
                    Markers = terms.Select(t => (t, double.NaN)).ToList(),
                    MarkerEvidence = double.NaN,
                    DecisionMargin = double.NaN,
                    StoredDecisionMargin = result.DecisionMargin,
                    IsComplete = false,
                    _markerLinesStored = result.MarkerTerms != null,
                };
            }

            // The stored order puts the call first and the other leading class second; the profile leader is the one with
            // the higher correlation, ties to the first name in ordinal order, as the profile classifier decides.
            var (call, callScore) = (stored[0].Key, stored[0].Value);
            var (other, otherScore) = (stored[1].Key, stored[1].Value);
            double rCall = callScore.SpearmanCorrelation, rOther = otherScore.SpearmanCorrelation;
            bool callLeads = rCall > rOther || (rCall == rOther && string.CompareOrdinal(call, other) <= 0);

            // The pass: decision = (r(leader) - r(runner-up)) + separating genes + each contribution toward the leader, in
            // order. The result does not keep the separating genes' share; it is zero by default, and when it is not, the
            // lines do not add up to the stored margin and the ledger says so.
            double leaderMargin = callLeads ? rCall - rOther : rOther - rCall;
            double decision = leaderMargin + 0.0;
            var markers = new List<(MarkerTerm, double)>();
            foreach (var term in terms)
            {
                decision += term.Contribution;
                markers.Add((term, callLeads ? term.Contribution : -term.Contribution));
            }
            double towardCall = callLeads ? decision : -decision;
            double markerEvidence = 0.0;
            foreach (var (_, value) in markers) markerEvidence += value;
            double storedMargin = result.DecisionMargin;
            bool complete = !double.IsNaN(storedMargin) && Math.Abs(towardCall - storedMargin) <= Tolerance;

            return new EvidenceLedger
            {
                Call = call,
                Other = other,
                ProfileMargin = callLeads ? leaderMargin : -leaderMargin,
                Markers = markers,
                MarkerEvidence = result.MarkerTerms == null && !complete ? double.NaN : markerEvidence,
                DecisionMargin = towardCall,
                StoredDecisionMargin = storedMargin,
                IsComplete = complete,
                _markerLinesStored = result.MarkerTerms != null,
            };
        }

        /// <summary>The ledger on one line, for the diagnostics export (invariant numbers, six decimals).</summary>
        public string OneLine() => string.Join("; ", Lines("F6"));

        /// <summary>
        /// The ledger's lines: the profile margin (or that no runner-up was stored), one line per declared marker, the
        /// prior, then the decision margin when the lines add up to the stored one, otherwise what is missing.
        /// </summary>
        private List<string> Lines(string format)
        {
            var lines = new List<string>
            {
                Other == null ? "no runner-up stored, so no profile margin"
                              : "profile margin " + Signed(ProfileMargin, format) + " against " + Other
            };
            foreach (var (term, value) in Markers) lines.Add(MarkerLine(term, value, format));
            lines.Add("prior: not applied");
            if (IsComplete) lines.Add("decision margin " + Signed(DecisionMargin, format));
            else if (Other != null && double.IsNaN(StoredDecisionMargin))
                lines.Add("incomplete: no decision margin was stored with this result; reclassify the run to see it");
            else if (Other != null)
                lines.Add("incomplete: the stored decision margin is " + Signed(StoredDecisionMargin, format)
                    + "; evidence not stored with this result accounts for " + Signed(NotStored, format) + " of it"
                    + (_markerLinesStored ? "" : "; a result saved before marker lines were kept shows them once the run is reclassified"));
            return lines;
        }

        /// <summary>
        /// The evidence block shown on hover for a result: empty for every method but Profile and when there is no ledger;
        /// otherwise "Evidence for &lt;call&gt;:" and one indented line per item, four decimals.
        /// </summary>
        public static string Describe(CellTypePredictionResult result)
        {
            var ledger = For(result);
            if (ledger == null) return "";
            var sb = new StringBuilder();
            sb.Append(ledger.Call == null ? "\nEvidence:" : "\nEvidence for " + ledger.Call + ":");
            foreach (string line in ledger.Lines("F4")) sb.Append("\n   ").Append(line);
            return sb.ToString();
        }

        /// <summary>
        /// The diagnostics export's four ledger cells of a result: ProfileMargin, MarkerEvidence, PriorEvidence (blank: no
        /// prior is applied) and Ledger. A number not known is blank; all four are blank for the other methods.
        /// </summary>
        public static string[] ExportCells(CellTypePredictionResult result)
        {
            var ledger = For(result);
            if (ledger == null) return ["", "", "", ""];
            static string Cell(double value) => double.IsNaN(value) ? "" : Number(value);
            return [Cell(ledger.ProfileMargin), Cell(ledger.MarkerEvidence), "", ledger.OneLine()];
        }

        /// <summary>
        /// The hover's line for a cell the not-in-reference rank flags (<see cref="ConfidenceThresholdView.IsMarked"/>),
        /// whether it is shown with its best class or as Unassigned: "Unlike the reference: its correlation with C ranks r
        /// of N among the reference's own C cells", r being 1 plus the number of C's held-out correlations at or below it
        /// and N their number plus 1. Without the rank (no scale) the line names the class only. Empty for any other result.
        /// </summary>
        public static string DescribeNotInReference(CellTypePredictionResult result)
        {
            if (!ConfidenceThresholdView.IsMarked(result)) return "";
            string best = ClassifierMethods.BestClass(result).Class;
            if (best == null) return "\nUnlike the reference";
            return result.UnlikeReferenceOf > 0
                ? $"\nUnlike the reference: its correlation with {best} ranks {result.UnlikeReferenceRank} of {result.UnlikeReferenceOf} among the reference's own {best} cells"
                : $"\nUnlike the reference: its correlation with {best} is at or below the reference's own {best} cells";
        }

        /// <summary>The value written to the export for a number of the ledger: invariant, round-trip.</summary>
        public static string Number(double value) => value.ToString("R", Inv);

        private static string MarkerLine(MarkerTerm term, double towardCall, string format)
        {
            var m = term.Marker;
            string name = $"{m.Gene} for {m.Class}, {m.Strength}, expected {(m.Direction == MarkerDirection.High ? "high" : "low")}";
            if (term.Outcome != MarkerOutcome.Counted) return name + ": " + OutcomeText(term.Outcome);
            return double.IsNaN(towardCall) ? name + ": counted, but no runner-up was stored to sign it toward"
                                            : name + ": " + Signed(towardCall, format);
        }

        private static string OutcomeText(MarkerOutcome outcome) => outcome switch
        {
            MarkerOutcome.Off => "off",
            MarkerOutcome.NotForTheLeadingClasses => "not for the two leading classes",
            MarkerOutcome.NotInReference => "not in the reference",
            MarkerOutcome.ReferenceDisagrees => "the reference disagrees with its direction",
            MarkerOutcome.NotDetected => "not detected in the cell",
            MarkerOutcome.NotAppliedNoRunnerUp => "not applied, fewer than two classes scored",
            MarkerOutcome.Unknown => "stored by a newer version, with an outcome this one does not know",
            _ => outcome.ToString()
        };

        private static string Signed(double value, string format) =>
            (value >= 0 ? "+" : "-") + Math.Abs(value).ToString(format, Inv);
    }
}
