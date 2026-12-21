using System.Runtime.InteropServices;

namespace SCPBrowser.Services
{
    /// <summary>
    /// The protein filters' rule for the protein groups of one import (DIA2PLP's, written for SCPBrowser's data): a reader
    /// records every row that counts in its run under its own protein group, saying whether it also counts toward that
    /// group there (the group is in the protein table only through such rows), then asks which groups the filters remove
    /// (<see cref="ExcludedGroups"/>) or how many each filter removes (<see cref="Summarize"/>), from memory, as often as
    /// the values change. The rule is engine-neutral: the reader names the q-value column it read, gives each row's
    /// stripped sequence, and, for an engine that counts co-eluting fragments, gives each identification's count and the
    /// engine's rule for it.
    /// <list type="bullet">
    /// <item>q-value: a group's lowest q-value over every row and run it has, whether or not the row counts toward the
    /// group; it fails when that is above the cutoff. A
    /// value that is NaN or outside 0 to 1 counts as above every cutoff; a group with no q-value never fails by q.</item>
    /// <item>Peptides: the distinct non-empty stripped sequences of a group over every row and run; it fails below the
    /// minimum. Without a sequence column a group has no list and never fails by peptides.</item>
    /// <item>Fragments: an identification that fails the engine's rule leaves its group's peptides and q-value; a group
    /// left with no identification is removed, and only the fragment filter counts it. A group kept keeps its runs (its
    /// cells are the engine's).</item>
    /// </list>
    /// A group is kept when it passes all three; a reader leaves out every row of a group removed, the rows that never
    /// counted toward it included. The counts of groups are of the groups in the protein table. No file is read here.
    /// </summary>
    public sealed class ProteinGroupFilter
    {
        /// <summary>The bin of a count at or above it in the histograms ("16+").</summary>
        public const int OverflowBin = 16;

        /// <summary>DIA-NN's protein-group q-value columns, the first present taken, whatever its case.</summary>
        private static readonly string[] DiannQColumns = ["Global.PG.Q.Value", "PG.Q.Value", "Protein.Q.Value"];

        private readonly Func<double, int, bool>? _fragmentRule;
        private readonly Dictionary<string, Group> _groups = new(StringComparer.Ordinal);
        private readonly List<string> _groupOrder = [];
        private readonly Dictionary<string, int> _runIds = new(StringComparer.Ordinal);
        private readonly List<string> _runs = [];
        private readonly List<Identification> _ungrouped = [];   // identifications with no protein group, for the fragment counts

        /// <summary>
        /// A rule for one import: <paramref name="qColumn"/> is the q-value column the reader read (null when the input
        /// has none), <paramref name="hasPeptideLists"/> whether it has a stripped-sequence column, and
        /// <paramref name="fragmentRule"/>, for an input that counts co-eluting fragments, whether an identification with
        /// a count passes a minimum (null when the input has no count).
        /// </summary>
        public ProteinGroupFilter(string? qColumn, bool hasPeptideLists, Func<double, int, bool>? fragmentRule = null)
        {
            QColumn = string.IsNullOrEmpty(qColumn) ? null : qColumn;
            HasPeptideLists = hasPeptideLists;
            _fragmentRule = fragmentRule;
        }

        /// <summary>The q-value column the rule reads ("Global.PG.Q.Value", "group_q"), or null when the input has none.</summary>
        public string? QColumn { get; }

        /// <summary>Whether the input names each row's stripped sequence.</summary>
        public bool HasPeptideLists { get; }

        /// <summary>Whether the input counts co-eluting fragments per identification.</summary>
        public bool HasFragmentCounts => _fragmentRule != null;

        /// <summary>The protein groups in the protein table: those with a row that counts toward them.</summary>
        public int TotalGroups { get; private set; }

        /// <summary>
        /// The first of DIA-NN's protein-group q-value columns among <paramref name="columnNames"/>: Global.PG.Q.Value,
        /// then PG.Q.Value, then Protein.Q.Value, matched whatever their case, given as the file spells it; null when none.
        /// </summary>
        public static string? FindDiannQColumn(IEnumerable<string> columnNames)
        {
            var names = columnNames.ToList();
            foreach (string wanted in DiannQColumns)
                if (names.Find(name => wanted.Equals(name, StringComparison.OrdinalIgnoreCase)) is string found)
                    return found;
            return null;
        }

        /// <summary>Registers a run of the input, so that a run with no protein group still has its count (0).</summary>
        public void AddRun(string run) => RunId(run);

        /// <summary>
        /// Records a row of <paramref name="group"/> that counts in <paramref name="run"/>: its stripped sequence (null when
        /// the input has none), its q-value (ignored when the input has no q-value column), its co-eluting fragment count
        /// (ignored when the input counts none), whether Parallax added it, and whether it counts toward the group in the
        /// run (puts the group in the run's protein table). A row with no group adds nothing to any group; for an input
        /// that counts fragments it still counts as an identification the fragment minimum may remove.
        /// </summary>
        public void Record(string run, string group, string? peptide, double q, double fragments = double.NaN, bool addedByParallax = false,
            bool countsTowardGroup = true)
        {
            int runId = RunId(run);
            if (string.IsNullOrEmpty(group))
            {
                if (HasFragmentCounts)
                    _ungrouped.Add(new Identification(runId, null, double.NaN, fragments, addedByParallax, false));
                return;
            }
            ref var record = ref CollectionsMarshal.GetValueRefOrAddDefault(_groups, group, out bool seen);
            if (!seen)
            {
                record = new Group(HasPeptideLists, HasFragmentCounts);
                _groupOrder.Add(group);
            }
            double value = QColumn == null ? double.NaN : QValue(q);
            string? sequence = HasPeptideLists ? peptide ?? "" : null;
            if (countsTowardGroup && !record!.InTable)
                TotalGroups++;
            record!.Add(runId, sequence, value, countsTowardGroup);
            record.Identifications?.Add(new Identification(runId, sequence, value, fragments, addedByParallax, countsTowardGroup));
        }

        /// <summary>
        /// The protein groups <paramref name="values"/> remove, or null when no filter acts on this input: every filter off,
        /// or on only where the input has nothing to filter by (a q-value cutoff with no q-value column, a peptide minimum
        /// with no sequences, a fragment minimum with no fragment counts). A reader given null reads as before the filters.
        /// </summary>
        public IReadOnlySet<string>? ExcludedGroups(ProteinFilterValues values)
        {
            if (!Acts(values))
                return null;
            var excluded = new HashSet<string>(StringComparer.Ordinal);
            foreach (string name in _groupOrder)
                if (Decide(_groups[name], values).Removed)
                    excluded.Add(name);
            return excluded;
        }

        /// <summary>
        /// What <paramref name="values"/> do to this input, counted from memory: the groups kept and removed, by each
        /// filter and by any, the identifications the fragment minimum removes, the groups of each distinct-peptide count
        /// (kept and removed), the protein groups left in each run, and the runs at or above <paramref name="runMinimum"/>
        /// protein groups before the filters and below it after.
        /// </summary>
        public ProteinFilterSummary Summarize(ProteinFilterValues values, int runMinimum)
        {
            bool acts = Acts(values);
            int byQ = 0, byPeptides = 0, byFragments = 0, removed = 0, identificationsRemoved = 0, rowsByQ = 0, rowsRemoved = 0;
            const int unavailable = OverflowBin + 1;
            var keptBins = new int[unavailable + 1];
            var removedBins = new int[unavailable + 1];
            var before = new int[_runs.Count];
            var after = new int[_runs.Count];
            foreach (string name in _groupOrder)
            {
                var record = _groups[name];
                var decision = acts ? Decide(record, values) : Decision.Keep(record.PeptideCount, record.Runs, record.Rows);
                identificationsRemoved += decision.IdentificationsRemoved;
                rowsRemoved += decision.IdentificationsRemoved + (decision.Removed ? decision.Rows : 0);
                if (decision.Q) rowsByQ += decision.Rows;
                if (!record.InTable)
                    continue;   // its rows go with it, but it is not a group of the protein table
                if (decision.Q) byQ++;
                if (decision.Peptides) byPeptides++;
                if (decision.Fragments) byFragments++;
                if (decision.Removed) removed++;
                int bin = decision.PeptideCount is int count ? Math.Min(count, OverflowBin) : unavailable;
                (decision.Removed ? removedBins : keptBins)[bin]++;
                foreach (int run in record.Runs)
                    before[run]++;
                if (!decision.Removed)
                    foreach (int run in decision.Runs)
                        after[run]++;
            }

            if (FragmentsAct(values))
                foreach (var identification in _ungrouped)
                    if (!_fragmentRule!(identification.Fragments, values.MinimumFragments))
                    {
                        identificationsRemoved++;
                        rowsRemoved++;
                    }

            var bins = new List<PeptideBin>();
            if (keptBins[0] + removedBins[0] > 0)
                bins.Add(new PeptideBin(0, keptBins[0], removedBins[0]));
            for (int i = 1; i <= OverflowBin; i++)
                bins.Add(new PeptideBin(i, keptBins[i], removedBins[i]));
            if (keptBins[unavailable] + removedBins[unavailable] > 0)
                bins.Add(new PeptideBin(null, keptBins[unavailable], removedBins[unavailable]));

            var perRun = new Dictionary<string, int>(StringComparer.Ordinal);
            var below = new List<string>();
            for (int run = 0; run < _runs.Count; run++)
            {
                perRun[_runs[run]] = after[run];
                if (before[run] >= runMinimum && after[run] < runMinimum)
                    below.Add(_runs[run]);
            }
            below.Sort(StringComparer.Ordinal);

            return new ProteinFilterSummary(TotalGroups, TotalGroups - removed, byQ, byPeptides, byFragments, identificationsRemoved,
                removed, QColumn, values.ProteinGroupQ, bins, FragmentBins(values), perRun, below)
            {
                PrecursorsRemovedByQ = rowsByQ,
                PrecursorsRemoved = rowsRemoved,
            };
        }

        /// <summary>
        /// The fragment histogram: every identification recorded, in the bin of its co-eluting fragments (0 for none
        /// measured, 1 to 15, 16 for 16 or more), kept or removed by the fragment minimum of <paramref name="values"/> alone,
        /// and of each those Parallax added. Empty for an input that counts no fragments.
        /// </summary>
        private List<FragmentBin> FragmentBins(ProteinFilterValues values)
        {
            if (!HasFragmentCounts)
                return [];
            var counts = new int[OverflowBin + 1, 4];   // kept, removed, Parallax kept, Parallax removed
            void Count(Identification identification)
            {
                double fragments = identification.Fragments;
                int bin = double.IsNaN(fragments) || fragments <= 0 ? 0 : (int)Math.Min(fragments, OverflowBin);
                int column = _fragmentRule!(fragments, values.MinimumFragments) ? 0 : 1;
                counts[bin, column]++;
                if (identification.AddedByParallax)
                    counts[bin, column + 2]++;
            }
            foreach (string name in _groupOrder)
                foreach (var identification in _groups[name].Identifications!)
                    Count(identification);
            foreach (var identification in _ungrouped)
                Count(identification);
            return Enumerable.Range(0, OverflowBin + 1)
                .Select(bin => new FragmentBin(bin, counts[bin, 0], counts[bin, 1], counts[bin, 2], counts[bin, 3])).ToList();
        }

        /// <summary>Whether any of <paramref name="values"/> has something to filter by in this input.</summary>
        private bool Acts(ProteinFilterValues values) =>
            (values.FiltersQ && QColumn != null && _groupOrder.Count > 0)
            || (values.FiltersPeptides && HasPeptideLists)
            || FragmentsAct(values);

        private bool FragmentsAct(ProteinFilterValues values) => values.FiltersFragments && HasFragmentCounts;

        /// <summary>The filters' verdict on one group.</summary>
        private Decision Decide(Group record, ProteinFilterValues values)
        {
            double minimumQ = record.MinimumQ;
            int? peptides = record.PeptideCount;
            IEnumerable<int> runs = record.Runs;
            int rows = record.Rows, identificationsRemoved = 0;
            if (FragmentsAct(values))
            {
                // Only the identifications that pass the fragment minimum give the group its peptides and its q-value; a group
                // kept keeps its runs, whose cells are the engine's.
                var passing = new Group(HasPeptideLists, identifications: false);
                foreach (var identification in record.Identifications!)
                {
                    if (_fragmentRule!(identification.Fragments, values.MinimumFragments))
                        passing.Add(identification.Run, identification.Peptide, identification.Q, identification.CountsTowardGroup);
                    else
                        identificationsRemoved++;
                }
                if (passing.Rows == 0)
                    return new Decision(false, false, true, HasPeptideLists ? 0 : null, [], 0, identificationsRemoved);
                (minimumQ, peptides, rows) = (passing.MinimumQ, passing.PeptideCount, passing.Rows);
            }
            bool q = values.FiltersQ && !double.IsNaN(minimumQ) && minimumQ > values.ProteinGroupQ;
            bool peptideFailure = values.FiltersPeptides && peptides is int count && count < values.MinimumPeptides;
            return new Decision(q, peptideFailure, false, peptides, runs, rows, identificationsRemoved);
        }

        private int RunId(string run)
        {
            ref int id = ref CollectionsMarshal.GetValueRefOrAddDefault(_runIds, run, out bool seen);
            if (!seen)
            {
                id = _runs.Count;
                _runs.Add(run);
            }
            return id;
        }

        /// <summary>A q-value as the rule compares it: the value when it is 0 to 1, otherwise above every cutoff.</summary>
        private static double QValue(double q) => q is >= 0 and <= 1 ? q : double.PositiveInfinity;

        /// <summary>
        /// What a group's rows give the rule: its lowest q-value (NaN with none), its sequences, its rows, the runs where it
        /// is in the protein table and whether it is in the table at all.
        /// </summary>
        private sealed class Group(bool hasPeptideLists, bool identifications)
        {
            public double MinimumQ = double.NaN;
            public readonly HashSet<string>? Peptides = hasPeptideLists ? new HashSet<string>(StringComparer.Ordinal) : null;
            public readonly HashSet<int> Runs = [];
            public readonly List<Identification>? Identifications = identifications ? [] : null;
            public int Rows;
            public bool InTable;

            public int? PeptideCount => Peptides?.Count;

            public void Add(int run, string? peptide, double q, bool countsTowardGroup)
            {
                Rows++;
                if (countsTowardGroup)
                {
                    Runs.Add(run);
                    InTable = true;
                }
                if (!string.IsNullOrEmpty(peptide))
                    Peptides?.Add(peptide);
                if (!double.IsNaN(q) && (double.IsNaN(MinimumQ) || q < MinimumQ))
                    MinimumQ = q;
            }
        }

        /// <summary>One identification of an input that counts fragments, as recorded.</summary>
        private readonly record struct Identification(int Run, string? Peptide, double Q, double Fragments, bool AddedByParallax,
            bool CountsTowardGroup);

        /// <summary>
        /// The verdict on a group: which filters remove it, its distinct peptides after the fragment minimum (null without
        /// a list), the runs it is left in, its rows left after the fragment minimum, and how many of its identifications
        /// the fragment minimum removes.
        /// </summary>
        private readonly record struct Decision(bool Q, bool Peptides, bool Fragments, int? PeptideCount, IEnumerable<int> Runs,
            int Rows, int IdentificationsRemoved)
        {
            public bool Removed => Q || Peptides || Fragments;

            public static Decision Keep(int? peptides, IEnumerable<int> runs, int rows) => new(false, false, false, peptides, runs, rows, 0);
        }
    }

    /// <summary>
    /// What the protein filters do to one import (<see cref="ProteinGroupFilter.Summarize"/>): the protein groups of the
    /// protein table in all and kept; the groups the q-value cutoff, the peptide minimum and the fragment minimum each remove (they can overlap) and
    /// the groups removed by any (the union); the identifications the fragment minimum removes; the q-value column and
    /// cutoff; the histogram bins; the protein groups left in each run; and the runs the filters push below the run minimum.
    /// </summary>
    public sealed record ProteinFilterSummary(
        int TotalGroups,
        int KeptGroups,
        int RemovedByQ,
        int RemovedByPeptides,
        int RemovedByFragments,
        int IdentificationsRemovedByFragments,
        int RemovedAcrossAll,
        string? QColumn,
        double ProteinGroupQ,
        IReadOnlyList<PeptideBin> PeptideBins,
        IReadOnlyList<FragmentBin> FragmentBins,
        IReadOnlyDictionary<string, int> ProteinsPerRun,
        IReadOnlyList<string> RunsBelowMinimum)
    {
        /// <summary>
        /// The precursor rows the q-value cutoff removes: every row of the groups it removes, those of groups never in the
        /// protein table included (their rows counted in their runs, never toward the group).
        /// </summary>
        public int PrecursorsRemovedByQ { get; init; }

        /// <summary>Every precursor row the filters remove: the rows of the groups removed and the identifications the fragment minimum removes.</summary>
        public int PrecursorsRemoved { get; init; }
    }

    /// <summary>
    /// A bar of the peptide histogram: the protein groups with <paramref name="Peptides"/> distinct peptides (16 for 16 or
    /// more; 0 only when groups were emptied by the fragment minimum; null for groups with no peptide list), kept and removed.
    /// </summary>
    public readonly record struct PeptideBin(int? Peptides, int Kept, int Removed)
    {
        /// <summary>Every group of the bar.</summary>
        public int Total => Kept + Removed;
    }

    /// <summary>
    /// A bar of the fragment histogram: the identifications with <paramref name="Fragments"/> co-eluting fragments (0 for
    /// not measured, 16 for 16 or more), kept and removed, and of each, those Parallax added.
    /// </summary>
    public readonly record struct FragmentBin(int Fragments, int Kept, int Removed, int ParallaxKept, int ParallaxRemoved)
    {
        /// <summary>Every identification of the bar.</summary>
        public int Total => Kept + Removed;
    }
}
