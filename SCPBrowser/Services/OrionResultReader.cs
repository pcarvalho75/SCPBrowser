using System.IO;
using System.Runtime.InteropServices;
using OrionMS.OrnReading;

namespace SCPBrowser.Services
{
    /// <summary>
    /// Reads an Orion result (.orn) into <see cref="ProteomicsData"/>, the shape the DIA-NN reader gives, so the rest of
    /// the program works on either engine's data. Every read goes through Orion's package, OrionMS.OrnReader: it refuses
    /// any result format but the one it reads, decides which rows are identifications and which cells carry a quantity,
    /// and decodes the values. This class only chooses columns and gathers the rows, one row group at a time, asking for
    /// the columns the file has.
    /// </summary>
    public static class OrionResultReader
    {
        /// <summary>The columns read when the file has them, besides each row group's precursor amount column.</summary>
        private static readonly string[] Wanted =
        [
            OrnColumnCatalog.Precursor.Id, OrnColumnCatalog.ProteinGroup.Id, OrnColumnCatalog.CleanedPeptide.Id,
            OrnColumnCatalog.Genes.Id, OrnColumnCatalog.Q.Id, OrnColumnCatalog.GroupQ.Id, OrnColumnCatalog.QuantityState.Id,
            OrnColumnCatalog.ProteinGroupQuantity.Id, OrnColumnCatalog.ProteinGroupQuantityState.Id, OrnColumnCatalog.Provenance.Id,
        ];

        /// <summary>Reads <paramref name="path"/> on the thread pool; see <see cref="Read"/>.</summary>
        public static Task<ProteomicsData> ReadAsync(string path, ImportOptions? options = null, CancellationToken cancellation = default,
            bool keepFilter = false) =>
            Task.Run(() => Read(path, options, cancellation, keepFilter), cancellation);

        /// <summary>
        /// Reads the runs of <paramref name="path"/> and their identifications. Every run the file lists is a run of the
        /// data, one with no identification included. A file the package refuses throws <see cref="InvalidDataException"/>
        /// with the path in front of the package's message. With <paramref name="keepFilter"/> the data keeps the file's
        /// protein groups as the protein filters record them (<see cref="ProteomicsData.ProteinFilter"/>).
        /// </summary>
        public static ProteomicsData Read(string path, ImportOptions? options = null, CancellationToken cancellation = default,
            bool keepFilter = false)
        {
            var gather = new Gathering();
            var rows = ReadCountedRows(path, options, gather.Row, cancellation, keepFilter);
            var data = gather.Data(rows.Runs);
            data.ProteinFilter = rows.ProteinFilter;
            if (rows.FilterRecord != null)
                foreach (string run in data.RawFileNames)
                    data.FilterRecordPerFile[run] = rows.FilterRecord;
            // What the protein values are, in Orion's own words; no label when the file cannot be described by one.
            data.IdentificationFilter = rows.IdentificationFilter;
            if (!string.IsNullOrWhiteSpace(rows.ProteinQuantityLabel))
                data.ProteinQuantityLabel = "Orion protein-group quantity: " + rows.ProteinQuantityLabel;
            if (rows.AddedByParallax != null)
            {
                foreach (string run in data.RawFileNames)
                    data.ParallaxAddedPerFile[run] = rows.AddedByParallax.GetValueOrDefault(run);
                if (options?.ExcludeParallaxAdded == true)
                    data.ParallaxExcludedRuns.UnionWith(data.RawFileNames);
            }
            return data;
        }

        /// <summary>
        /// One row of an Orion result that counts in its run: its run, its protein group (empty when the row names none or
        /// the group does not count in the run), its cleaned peptide and genes (empty when none), and its precursor amount:
        /// the precursor's cell in the run when this row is the first that supplies one, NaN (missing, never zero) otherwise;
        /// and its protein group's cell in the run (Orion's protein_group_quantity) on the first row that supplies one, NaN
        /// otherwise.
        /// </summary>
        public readonly record struct CountedRow(string Run, string ProteinGroup, string Peptide, string Genes, double PrecursorAmount,
            double ProteinAmount);

        /// <summary>
        /// What a reading of an Orion result's rows found besides the rows: the runs the file lists; when the file records
        /// Parallax provenance, how many identifications Parallax added to each run (null without provenance); and what its
        /// protein values are (OrnFile.ProteinQuantityLabel, null when one label cannot describe them).
        /// </summary>
        public sealed record CountedRows(IReadOnlyList<string> Runs, IReadOnlyDictionary<string, int>? AddedByParallax,
            string? ProteinQuantityLabel, string IdentificationFilter)
        {
            /// <summary>The file's protein groups as the protein filters record them, when the reading was asked to keep them.</summary>
            public ProteinGroupFilter? ProteinFilter { get; init; }

            /// <summary>The protein filters the reading applied, when the options record them (off included); null otherwise.</summary>
            public ImportFilterRecord? FilterRecord { get; init; }
        }

        /// <summary>
        /// Calls <paramref name="onRow"/> with every row that counts in its run (<see cref="CountedRow"/>), in the file's
        /// order, one row group at a time, each group read with its own precursor amount column. The rows are those the
        /// package lists for the matrices (<see cref="OrnRowMode.Matrix"/>) whose run q passes the result's own limit; an
        /// identification Parallax added to its run is counted as such, and, when <paramref name="options"/> exclude those
        /// (<see cref="ImportOptions.ExcludeParallaxAdded"/>), left out before anything else sees it. The protein filters the
        /// options record come next (<see cref="ProteinGroupFilter"/>): every row of a protein group they remove is left
        /// out, the rows that count in their run but never toward the group included. The one reading of an Orion result's
        /// rows: the data (<see cref="Read"/>) and the protein coverage take the same rows. With
        /// <paramref name="keepFilter"/> the groups' record is returned (<see cref="CountedRows.ProteinFilter"/>).
        /// </summary>
        public static CountedRows ReadCountedRows(string path, ImportOptions? options, Action<CountedRow> onRow,
            CancellationToken cancellation = default, bool keepFilter = false)
        {
            using var orn = Open(path, cancellation);
            double limit = orn.IdentificationQ
                ?? throw new InvalidDataException($"{path}: the result records no valid identification q limit.");
            var (precursorLimit, proteinLimit) = Limits(limit, options);
            var present = orn.Columns.Select(c => c.Name).ToHashSet(StringComparer.Ordinal);
            string[] wanted = Wanted.Where(present.Contains).ToArray();
            bool excludeAdded = options?.ExcludeParallaxAdded == true;
            var added = present.Contains(OrnColumnCatalog.Provenance.Id) ? new Dictionary<string, int>(StringComparer.Ordinal) : null;

            var pool = new Dictionary<string, string>(StringComparer.Ordinal);
            // The protein filters: a first reading records each group from the rows that count in their runs; the groups the
            // filters remove are then left out of the reading below. With every filter off none of this runs.
            var filters = ProteinFilterValues.From(options);
            ProteinGroupFilter? groups = keepFilter || !filters.IsOff
                ? RecordGroups(orn, present, precursorLimit, proteinLimit, excludeAdded, pool, cancellation)
                : null;
            var excluded = groups?.ExcludedGroups(filters);
            // The fragment minimum acts on each identification listed, when the file counts co-eluting fragments.
            bool fragmentsAct = filters.FiltersFragments && present.Contains(OrnColumnCatalog.EvidenceFragments.Id);
            if (fragmentsAct)
                wanted = [.. wanted, OrnColumnCatalog.EvidenceFragments.Id];
            string? currentRun = null;
            var precursorsWithAmount = new HashSet<string>(StringComparer.Ordinal);   // in the current run
            var groupsWithAmount = new HashSet<string>(StringComparer.Ordinal);       // in the current run
            for (int index = 0; index < orn.RowGroupCount; index++)
            {
                string? amountColumn = orn.GetMatrixPrecursorQuantityColumn(index);
                string[] columns = amountColumn == null || wanted.Contains(amountColumn) ? wanted : [.. wanted, amountColumn];
                var rowGroup = orn.ReadRowGroup(index, columns, OrnRowMode.Matrix, cancellation);
                OrnLeafValues? Column(string? id)
                {
                    int at = id == null ? -1 : Array.IndexOf(columns, id);
                    return at < 0 ? null : rowGroup.Columns[at].Flat;
                }
                var precursor = Column(OrnColumnCatalog.Precursor.Id);
                var protein = Column(OrnColumnCatalog.ProteinGroup.Id);
                var peptide = Column(OrnColumnCatalog.CleanedPeptide.Id);
                var genes = Column(OrnColumnCatalog.Genes.Id);
                var q = Column(OrnColumnCatalog.Q.Id);
                var groupQ = Column(OrnColumnCatalog.GroupQ.Id);
                var state = Column(OrnColumnCatalog.QuantityState.Id);
                var amount = Column(amountColumn);
                var provenance = Column(OrnColumnCatalog.Provenance.Id);
                var groupQuantity = Column(OrnColumnCatalog.ProteinGroupQuantity.Id);
                var groupQuantityState = Column(OrnColumnCatalog.ProteinGroupQuantityState.Id);
                var fragments = fragmentsAct ? Column(OrnColumnCatalog.EvidenceFragments.Id) : null;

                string run = Pooled(rowGroup.Run, pool);
                if (!string.Equals(run, currentRun, StringComparison.Ordinal))
                {
                    currentRun = run;
                    precursorsWithAmount.Clear();
                    groupsWithAmount.Clear();
                }
                for (int i = 0; i < rowGroup.StoredRowOrdinals.Length; i++)
                {
                    double runQ = Number(q, i);
                    if (!CountsInRun(runQ, precursorLimit))
                        continue;
                    if (provenance != null && OrnProvenance.IsAddedByParallax(provenance.Text(i)))
                    {
                        CollectionsMarshal.GetValueRefOrAddDefault(added!, run, out _)++;
                        if (excludeAdded)
                            continue;
                    }
                    string group = Pooled(protein?.Text(i), pool);
                    // A row of a protein group the filters remove adds nothing: no protein, peptide or amount.
                    if (excluded != null && group.Length > 0 && excluded.Contains(group))
                        continue;
                    // An identification the fragment minimum removes leaves the precursor amounts and the peptide lists; the
                    // cell of its protein group in the run stays as Orion computed it.
                    bool removedByFragments = fragmentsAct && !PassesFragmentMinimum(Number(fragments, i), filters.MinimumFragments);
                    bool groupCounts = group.Length > 0 && GroupCounts(runQ, groupQ == null ? null : Number(groupQ, i), proteinLimit);
                    double precursorAmount = removedByFragments ? double.NaN : PrecursorAmount(runQ, Number(amount, i), Number(state, i), precursorLimit);
                    // The first eligible amount of each precursor in a run; a later row of the same precursor adds none.
                    if (double.IsFinite(precursorAmount) && precursor != null && !precursorsWithAmount.Add(precursor.Text(i) ?? ""))
                        precursorAmount = double.NaN;
                    // The group's cell: the first eligible amount of each group in a run.
                    double proteinAmount = groupCounts && !groupsWithAmount.Contains(group)
                        ? ProteinAmount(runQ, groupQ == null ? double.NaN : Number(groupQ, i), Number(groupQuantity, i), groupQuantityState?.Text(i), proteinLimit)
                        : double.NaN;
                    if (double.IsFinite(proteinAmount))
                        groupsWithAmount.Add(group);
                    onRow(new CountedRow(run, groupCounts ? group : "", removedByFragments ? "" : Pooled(peptide?.Text(i), pool),
                        Pooled(genes?.Text(i), pool), precursorAmount, proteinAmount));
                }
            }
            return new CountedRows(orn.Runs.Select(r => r.Name).ToList(), added, orn.ProteinQuantityLabel,
                DescribeFilter(limit, precursorLimit, proteinLimit))
            {
                ProteinFilter = keepFilter ? groups : null,
                FilterRecord = ProteinFilterValues.IsRecordedIn(options)
                    ? new ImportFilterRecord(Path.GetFileName(path), SearchEngines.Orion, filters,
                        present.Contains(OrnColumnCatalog.GroupQ.Id) ? OrnColumnCatalog.GroupQ.Id : null,
                        present.Contains(OrnColumnCatalog.CleanedPeptide.Id), present.Contains(OrnColumnCatalog.EvidenceFragments.Id))
                    : null,
            };
        }

        /// <summary>
        /// The protein groups of an Orion result as the protein filters see them (one population, the rows SCPBrowser lists):
        /// every listed row whose run q passes, after the Parallax choice, under its own protein group with its cleaned
        /// peptide and its group q, and whether it counts toward the group in its run (OrnMatrix.IncludesGroupRow).
        /// </summary>
        private static ProteinGroupFilter RecordGroups(OrnFile orn, HashSet<string> present, double precursorLimit, double proteinLimit,
            bool excludeAdded, Dictionary<string, string> pool, CancellationToken cancellation)
        {
            bool hasGroupQ = present.Contains(OrnColumnCatalog.GroupQ.Id), hasPeptides = present.Contains(OrnColumnCatalog.CleanedPeptide.Id);
            bool hasFragments = present.Contains(OrnColumnCatalog.EvidenceFragments.Id);
            var groups = new ProteinGroupFilter(hasGroupQ ? OrnColumnCatalog.GroupQ.Id : null, hasPeptides,
                hasFragments ? PassesFragmentMinimum : null);
            foreach (var run in orn.Runs)
                groups.AddRun(Pooled(run.Name, pool));
            string[] columns = new[] { OrnColumnCatalog.Q.Id, OrnColumnCatalog.GroupQ.Id, OrnColumnCatalog.ProteinGroup.Id,
                OrnColumnCatalog.CleanedPeptide.Id, OrnColumnCatalog.Provenance.Id, OrnColumnCatalog.EvidenceFragments.Id }
                .Where(present.Contains).ToArray();
            for (int index = 0; index < orn.RowGroupCount; index++)
            {
                var rowGroup = orn.ReadRowGroup(index, columns, OrnRowMode.Matrix, cancellation);
                OrnLeafValues? Column(string id)
                {
                    int at = Array.IndexOf(columns, id);
                    return at < 0 ? null : rowGroup.Columns[at].Flat;
                }
                var q = Column(OrnColumnCatalog.Q.Id);
                var groupQ = Column(OrnColumnCatalog.GroupQ.Id);
                var protein = Column(OrnColumnCatalog.ProteinGroup.Id);
                var peptide = Column(OrnColumnCatalog.CleanedPeptide.Id);
                var provenance = Column(OrnColumnCatalog.Provenance.Id);
                var fragments = Column(OrnColumnCatalog.EvidenceFragments.Id);
                string run = Pooled(rowGroup.Run, pool);
                for (int i = 0; i < rowGroup.StoredRowOrdinals.Length; i++)
                {
                    double runQ = Number(q, i);
                    if (!CountsInRun(runQ, precursorLimit))
                        continue;
                    bool added = provenance != null && OrnProvenance.IsAddedByParallax(provenance.Text(i));
                    if (excludeAdded && added)
                        continue;
                    string group = Pooled(protein?.Text(i), pool);
                    double rowGroupQ = groupQ == null ? double.NaN : Number(groupQ, i);
                    groups.Record(run, group, hasPeptides ? Pooled(peptide!.Text(i), pool) : null, rowGroupQ, Number(fragments, i), added,
                        countsTowardGroup: group.Length > 0 && GroupCounts(runQ, groupQ == null ? null : rowGroupQ, proteinLimit));
                }
            }
            return groups;
        }

        /// <summary>
        /// The confidence filter: the limits the package's rules are given. The search's own identification q limit, read
        /// from the file, holds for precursors and protein groups alike; SCPBrowser's precursor and protein-group q
        /// settings (<see cref="ImportOptions.PrecursorQ"/>, <see cref="ImportOptions.ProteinQ"/>) replace it where they are
        /// tighter. A setting that is absent, zero or looser changes nothing.
        /// </summary>
        public static (double Precursor, double ProteinGroup) Limits(double searchLimit, ImportOptions? options)
        {
            static double Tighter(double limit, double? setting) => setting is double value && value > 0 && value < limit ? value : limit;
            return (Tighter(searchLimit, options?.PrecursorQ), Tighter(searchLimit, options?.ProteinQ));
        }

        /// <summary>
        /// The filter in words, for texts that state which identifications a count includes: "Orion identifications at the
        /// search's 1% FDR; protein-group q at or below 0.01", with the precursor setting when it is tighter than the
        /// search's limit ("..., precursor q at or below 0.005; ...").
        /// </summary>
        public static string DescribeFilter(double searchLimit, double precursorLimit, double proteinGroupLimit)
        {
            static string Number(double v) => v.ToString("0.####", System.Globalization.CultureInfo.InvariantCulture);
            static string Percent(double v) => (v * 100).ToString("0.##", System.Globalization.CultureInfo.InvariantCulture) + "%";
            string precursor = precursorLimit < searchLimit ? $", precursor q at or below {Number(precursorLimit)}" : "";
            return $"Orion identifications at the search's {Percent(searchLimit)} FDR{precursor}; protein-group q at or below {Number(proteinGroupLimit)}";
        }

        /// <summary>
        /// Whether an identification with <paramref name="fragments"/> co-eluting fragments passes the fragment minimum
        /// (OrnMatrix.PassesFragmentMinimum): Orion's rule, so a change of its meaning is a package update.
        /// </summary>
        private static bool PassesFragmentMinimum(double fragments, int minimum) => OrnMatrix.PassesFragmentMinimum(fragments, minimum);

        /// <summary>A number of a projected column, NaN when the column is absent or the cell is null.</summary>
        private static double Number(OrnLeafValues? column, int row) => column == null || column.IsNull(row) ? double.NaN : column.Number(row);

        // The decisions on a row and its cells, each one call to the rule Orion's package publishes (OrnMatrix), so that
        // a change of the rule is a package update, not code here.

        /// <summary>Whether a listed row counts in its run: its run q passes the limit (OrnMatrix.IncludesGroupRow without a group).</summary>
        private static bool CountsInRun(double runQ, double limit) => OrnMatrix.IncludesGroupRow(runQ, null, limit);

        /// <summary>Whether a row counts toward its protein group in its run: its run q and its group q pass (OrnMatrix.IncludesGroupRow).</summary>
        private static bool GroupCounts(double runQ, double? groupQ, double limit) => OrnMatrix.IncludesGroupRow(runQ, groupQ, limit);

        /// <summary>A row's precursor cell (OrnMatrix.PrecursorCell): the amount when it is positive, finite and reported, NaN for an empty cell.</summary>
        private static double PrecursorAmount(double runQ, double amount, double quantityState, double limit) =>
            OrnMatrix.PrecursorCell(runQ, amount, quantityState, limit) ?? double.NaN;

        /// <summary>
        /// A row's protein group cell (OrnMatrix.ProteinCell): Orion's protein_group_quantity when both run q values pass and
        /// its state is Available, NaN for an empty cell.
        /// </summary>
        private static double ProteinAmount(double runQ, double groupQ, double quantity, string? state, double limit) =>
            OrnMatrix.ProteinCell(runQ, groupQ, (float)quantity, state, limit) ?? double.NaN;

        /// <summary>
        /// What an Orion result says about itself, without reading its rows: the Orion version that wrote it (the
        /// package's OrnFile.OrionVersion), the search's identification q limit, whether it records Parallax provenance,
        /// and its runs.
        /// </summary>
        public sealed record Description(string? OrionVersion, double? IdentificationQ, bool HasProvenance, IReadOnlyList<string> Runs);

        /// <summary>Describes <paramref name="path"/> (see <see cref="Description"/>); a file the package refuses throws as <see cref="Read"/> does.</summary>
        public static Description Describe(string path, CancellationToken cancellation = default)
        {
            using var orn = Open(path, cancellation);
            return new Description(orn.OrionVersion, orn.IdentificationQ,
                orn.Columns.Any(c => c.Name == OrnColumnCatalog.Provenance.Id), orn.Runs.Select(r => r.Name).ToList());
        }

        /// <summary>Opens a result through the package; a refusal keeps the package's message, with the path in front.</summary>
        private static OrnFile Open(string path, CancellationToken cancellation)
        {
            try
            {
                return OrnFile.Open(path, cancellation);
            }
            catch (Exception ex) when (ex is not (IOException or UnauthorizedAccessException or OperationCanceledException))
            {
                throw new InvalidDataException(path + ": " + ex.Message, ex);
            }
        }

        /// <summary>One string per distinct value: run, protein, peptide and gene names repeat on many rows. Null and empty read as empty.</summary>
        private static string Pooled(string? value, Dictionary<string, string> pool)
        {
            if (string.IsNullOrEmpty(value))
                return "";
            ref var shared = ref CollectionsMarshal.GetValueRefOrAddDefault(pool, value, out bool seen);
            if (!seen)
                shared = value;
            return shared!;
        }

        /// <summary>
        /// The identifications of a result gathered into the per-run sets, the protein matrix and the run totals, by the
        /// rules the DIA-NN reader keeps: a row with no protein group adds no protein, a quantity that is NaN or absent is
        /// missing (never zero) and its row still counts, and a sequence identified under two or more groups keeps, for
        /// each run, the groups that run saw it under.
        /// </summary>
        private sealed class Gathering
        {
            private readonly Dictionary<string, HashSet<string>> _proteins = new(StringComparer.Ordinal);
            private readonly Dictionary<string, HashSet<string>> _peptides = new(StringComparer.Ordinal);
            private readonly Dictionary<string, double> _totals = new(StringComparer.Ordinal);
            private readonly HashSet<string> _allPeptides = new(StringComparer.Ordinal);
            private readonly Dictionary<string, Dictionary<string, double>> _matrix = new(StringComparer.Ordinal);
            private readonly Dictionary<string, Dictionary<string, double>> _signals = new(StringComparer.Ordinal);
            private readonly Dictionary<string, string> _genes = new(StringComparer.Ordinal);
            private readonly Dictionary<string, string[]> _peptideGroups = new(StringComparer.Ordinal);
            private readonly Dictionary<string, Dictionary<string, string[]>> _ownPeptideGroups = new(StringComparer.Ordinal);

            public void Run(string run)
            {
                _proteins.TryAdd(run, new HashSet<string>(StringComparer.Ordinal));
                _peptides.TryAdd(run, new HashSet<string>(StringComparer.Ordinal));
                _totals.TryAdd(run, 0);
                _signals.TryAdd(run, new Dictionary<string, double>(StringComparer.Ordinal));
            }

            public void Row(CountedRow counted)
            {
                var (run, protein, peptide, genes, amount) = (counted.Run, counted.ProteinGroup, counted.Peptide, counted.Genes, counted.PrecursorAmount);
                Run(run);
                var runPeptides = _peptides[run];
                bool hasAmount = double.IsFinite(amount);
                if (protein.Length > 0)
                {
                    _proteins[run].Add(protein);
                    if (genes.Length > 0)
                        _genes.TryAdd(protein, genes);
                    if (!_matrix.TryGetValue(protein, out var row))
                        _matrix[protein] = row = new Dictionary<string, double>(StringComparer.Ordinal);
                    if (double.IsFinite(counted.ProteinAmount))
                        row.TryAdd(run, counted.ProteinAmount);
                    // The group's part of the run's signal, in the unit of the run's total.
                    if (hasAmount)
                        CollectionsMarshal.GetValueRefOrAddDefault(_signals[run], protein, out _) += amount;
                }
                if (peptide.Length > 0)
                {
                    _allPeptides.Add(peptide);
                    bool newInRun = runPeptides.Add(peptide);
                    if (protein.Length > 0)
                    {
                        ref var groups = ref CollectionsMarshal.GetValueRefOrAddDefault(_peptideGroups, peptide, out bool seen);
                        if (!seen)
                            groups = [protein];
                        else if (Array.IndexOf(groups!, protein) < 0)
                        {
                            // A second group: the runs that had the sequence so far had it under the first one only.
                            if (groups!.Length == 1)
                                foreach (var (other, seenInRun) in _peptides)
                                    if (ReferenceEquals(seenInRun, runPeptides) ? !newInRun : seenInRun.Contains(peptide))
                                        RunPeptideGroups.AddOwn(_ownPeptideGroups, other, peptide, groups[0]);
                            groups = [.. groups, protein];
                        }
                        if (groups!.Length > 1)
                            RunPeptideGroups.AddOwn(_ownPeptideGroups, run, peptide, protein);
                    }
                }
                if (hasAmount)
                    _totals[run] += amount;
            }

            public ProteomicsData Data(IEnumerable<string> runs)
            {
                var data = new ProteomicsData
                {
                    RawFileNames = runs.Distinct(StringComparer.Ordinal).OrderBy(run => run).ToList(),   // the DIA-NN reader's order
                    ProteinQuantMatrix = _matrix,
                    ProteinToGeneMap = _genes,
                    AllPeptideSequences = _allPeptides,
                };
                data.TotalRawFiles = data.RawFileNames.Count;
                data.TotalProteinGroups = _matrix.Count;
                data.TotalPeptides = _allPeptides.Count;
                var reportGroups = new RunPeptideGroups(_peptideGroups);
                foreach (string run in data.RawFileNames)
                {
                    Run(run);
                    data.ProteinCountPerFile[run] = _proteins[run].Count;
                    data.PeptideCountPerFile[run] = _peptides[run].Count;
                    data.ProteinsPerFile[run] = _proteins[run].ToArray();
                    data.PeptidesPerFile[run] = _peptides[run].ToArray();
                    data.TotalIonCurrentPerFile[run] = _totals[run];
                    data.ProteinSignalPerFile[run] = _signals[run];
                    data.PeptideProteinGroupsPerFile[run] = _ownPeptideGroups.TryGetValue(run, out var own)
                        ? new RunPeptideGroups(_peptideGroups, own)
                        : reportGroups;
                }
                return data;
            }
        }
    }
}
