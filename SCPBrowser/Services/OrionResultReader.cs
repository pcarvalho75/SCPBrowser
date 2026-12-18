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
        /// <summary>The columns read when the file has them.</summary>
        private static readonly string[] Wanted =
        [
            OrnColumnCatalog.ProteinGroup.Id, OrnColumnCatalog.CleanedPeptide.Id, OrnColumnCatalog.Genes.Id,
            OrnColumnCatalog.Quantity.Id, OrnColumnCatalog.Provenance.Id,
        ];

        /// <summary>Reads <paramref name="path"/> on the thread pool; see <see cref="Read"/>.</summary>
        public static Task<ProteomicsData> ReadAsync(string path, ImportOptions? options = null, CancellationToken cancellation = default) =>
            Task.Run(() => Read(path, options, cancellation), cancellation);

        /// <summary>
        /// Reads the runs of <paramref name="path"/> and their identifications. Every run the file lists is a run of the
        /// data, one with no identification included. A file the package refuses throws <see cref="InvalidDataException"/>
        /// with the path in front of the package's message.
        /// </summary>
        public static ProteomicsData Read(string path, ImportOptions? options = null, CancellationToken cancellation = default)
        {
            var gather = new Gathering();
            var rows = ReadCountedRows(path, options, gather.Row, cancellation);
            var data = gather.Data(rows.Runs);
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
        /// What a reading of an Orion result's rows found besides the rows: the runs the file lists, and, when the file
        /// records Parallax provenance, how many identifications Parallax added to each run (null without provenance).
        /// </summary>
        public sealed record CountedRows(IReadOnlyList<string> Runs, IReadOnlyDictionary<string, int>? AddedByParallax);

        /// <summary>
        /// Calls <paramref name="onRow"/> with the run, protein group, cleaned peptide, genes (each empty when the row has
        /// none) and precursor amount (NaN when missing) of every row that counts in its run, in the file's order, one row
        /// group at a time. An identification Parallax added to its run is counted as such, and, when
        /// <paramref name="options"/> exclude those (<see cref="ImportOptions.ExcludeParallaxAdded"/>), left out before
        /// anything else sees it. The one reading of an Orion result's rows: the data (<see cref="Read"/>) and the protein
        /// coverage take the same rows.
        /// </summary>
        public static CountedRows ReadCountedRows(string path, ImportOptions? options,
            Action<string, string, string, string, double> onRow, CancellationToken cancellation = default)
        {
            using var orn = Open(path, cancellation);
            var present = orn.Columns.Select(c => c.Name).ToHashSet(StringComparer.Ordinal);
            string[] columns = Wanted.Where(present.Contains).ToArray();
            int Index(string id) => Array.IndexOf(columns, id);
            int proteinAt = Index(OrnColumnCatalog.ProteinGroup.Id), peptideAt = Index(OrnColumnCatalog.CleanedPeptide.Id),
                genesAt = Index(OrnColumnCatalog.Genes.Id), quantityAt = Index(OrnColumnCatalog.Quantity.Id),
                provenanceAt = Index(OrnColumnCatalog.Provenance.Id);
            bool excludeAdded = options?.ExcludeParallaxAdded == true;
            var added = provenanceAt < 0 ? null : new Dictionary<string, int>(StringComparer.Ordinal);

            var pool = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var group in orn.ReadRowGroups(columns, OrnRowMode.Identified, cancellation))
            {
                int count = group.StoredRowOrdinals.Length;
                var protein = proteinAt < 0 ? null : group.Columns[proteinAt].Flat;
                var peptide = peptideAt < 0 ? null : group.Columns[peptideAt].Flat;
                var genes = genesAt < 0 ? null : group.Columns[genesAt].Flat;
                var quantity = quantityAt < 0 ? null : group.Columns[quantityAt].Flat;
                var provenance = provenanceAt < 0 ? null : group.Columns[provenanceAt].Flat;
                string run = Pooled(group.Run, pool);
                for (int i = 0; i < count; i++)
                {
                    if (!CountsInRun(group, i))
                        continue;
                    if (provenance != null && OrnProvenance.IsAddedByParallax(provenance.Text(i)))
                    {
                        CollectionsMarshal.GetValueRefOrAddDefault(added!, run, out _)++;
                        if (excludeAdded)
                            continue;
                    }
                    onRow(run, Pooled(protein?.Text(i), pool), Pooled(peptide?.Text(i), pool), Pooled(genes?.Text(i), pool),
                        PrecursorAmount(quantity, i));
                }
            }
            return new CountedRows(orn.Runs.Select(r => r.Name).ToList(), added);
        }

        // The decisions on a row and its cells, each made in one place, where the package's own rules
        // (OrionMS.OrnReader 3.1.0: the row rule, the precursor cell rule, the protein cell rule) take over.

        /// <summary>Whether an identified row counts in its run: every row the package's Identified mode returns.</summary>
        private static bool CountsInRun(OrnRowGroup group, int row) => true;

        /// <summary>What a row adds to its run's total: its precursor quantity, or NaN (missing, never zero) when it has none.</summary>
        private static double PrecursorAmount(OrnLeafValues? quantity, int row) =>
            quantity == null || quantity.IsNull(row) ? double.NaN : quantity.Number(row);

        /// <summary>A row's share of its protein group's value in its run: its precursor amount, summed as the DIA-NN reader sums.</summary>
        private static void AddToProteinCell(Dictionary<string, double> group, string run, double amount)
        {
            if (double.IsFinite(amount))
                CollectionsMarshal.GetValueRefOrAddDefault(group, run, out _) += amount;
        }

        /// <summary>
        /// What an Orion result says about itself, without reading its rows: the Orion version that wrote it, the
        /// search's identification q limit, whether it records Parallax provenance, and its runs.
        /// </summary>
        public sealed record Description(string? OrionVersion, double? IdentificationQ, bool HasProvenance, IReadOnlyList<string> Runs);

        /// <summary>Describes <paramref name="path"/> (see <see cref="Description"/>); a file the package refuses throws as <see cref="Read"/> does.</summary>
        public static Description Describe(string path, CancellationToken cancellation = default)
        {
            using var orn = Open(path, cancellation);
            return new Description(OrionVersion(orn), orn.IdentificationQ,
                orn.Columns.Any(c => c.Name == OrnColumnCatalog.Provenance.Id), orn.Runs.Select(r => r.Name).ToList());
        }

        /// <summary>
        /// The Orion version that wrote the result, as its run metadata records it (context.build.version), or null when
        /// it records none. The one place the version is read.
        /// </summary>
        private static string? OrionVersion(OrnFile orn)
        {
            string? metadata = orn.GetFooter("orionms.run_metadata");
            if (string.IsNullOrEmpty(metadata))
                return null;
            try
            {
                using var json = System.Text.Json.JsonDocument.Parse(metadata);
                return json.RootElement.TryGetProperty("context", out var context)
                       && context.TryGetProperty("build", out var build)
                       && build.TryGetProperty("version", out var version)
                       && version.ValueKind == System.Text.Json.JsonValueKind.String
                    ? version.GetString()
                    : null;
            }
            catch (System.Text.Json.JsonException)
            {
                return null;
            }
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
            private readonly Dictionary<string, string> _genes = new(StringComparer.Ordinal);
            private readonly Dictionary<string, string[]> _peptideGroups = new(StringComparer.Ordinal);
            private readonly Dictionary<string, Dictionary<string, string[]>> _ownPeptideGroups = new(StringComparer.Ordinal);

            public void Run(string run)
            {
                _proteins.TryAdd(run, new HashSet<string>(StringComparer.Ordinal));
                _peptides.TryAdd(run, new HashSet<string>(StringComparer.Ordinal));
                _totals.TryAdd(run, 0);
            }

            public void Row(string run, string protein, string peptide, string genes, double amount)
            {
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
                    AddToProteinCell(row, run, amount);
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
                    data.PeptideProteinGroupsPerFile[run] = _ownPeptideGroups.TryGetValue(run, out var own)
                        ? new RunPeptideGroups(_peptideGroups, own)
                        : reportGroups;
                }
                return data;
            }
        }
    }
}
