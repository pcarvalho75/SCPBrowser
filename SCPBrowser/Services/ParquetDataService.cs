using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Parquet;
using Parquet.Data;
using SCPBrowser.Models;

namespace SCPBrowser.Services
{
    /*
     * DIA-NN Parquet File Column Structure:
     * 
     * Run Information:
     *   - Run.Index, Run, Channel
     * 
     * Precursor/Peptide Information:
     *   - Precursor.Id, Modified.Sequence, Stripped.Sequence, Precursor.Charge
     *   - Precursor.Lib.Index, Decoy, Proteotypic, Precursor.Mz
     * 
     * Protein Information:
     *   - Protein.Ids, Protein.Group, Protein.Names, Genes
     * 
     * Retention Time & Ion Mobility:
     *   - RT, iRT, Predicted.RT, Predicted.iRT
     *   - IM, iIM, Predicted.IM, Predicted.iIM
     * 
     * Quantification:
     *   - Precursor.Quantity, Precursor.Normalised
     *   - Ms1.Area, Ms1.Normalised, Ms1.Apex.Area, Ms1.Apex.Mz.Delta
     *   - Normalisation.Factor
     *   - PG.TopN, PG.MaxLFQ, Genes.TopN, Genes.MaxLFQ, Genes.MaxLFQ.Unique
     * 
     * Quality Metrics:
     *   - Quantity.Quality, Empirical.Quality, Normalisation.Noise
     *   - Ms1.Profile.Corr, Evidence, Mass.Evidence, Channel.Evidence
     *   - Ms1.Total.Signal.Before, Ms1.Total.Signal.After
     *   - PG.MaxLFQ.Quality, Genes.MaxLFQ.Quality, Genes.MaxLFQ.Unique.Quality
     * 
     * Peak Information:
     *   - RT.Start, RT.Stop, FWHM
     * 
     * Statistical Confidence:
     *   - Q.Value, PEP, Global.Q.Value, Lib.Q.Value
     *   - Peptidoform.Q.Value, Global.Peptidoform.Q.Value, Lib.Peptidoform.Q.Value
     *   - Translated.Q.Value, Channel.Q.Value
     *   - PG.Q.Value, PG.PEP, GG.Q.Value, Protein.Q.Value
     *   - Global.PG.Q.Value, Lib.PG.Q.Value
     * 
     * PTM Information:
     *   - PTM.Site.Confidence, Site.Occupancy.Probabilities, Protein.Sites
     *   - Lib.PTM.Site.Confidence
     * 
     * Fragment Information:
     *   - Best.Fr.Mz, Best.Fr.Mz.Delta
     * 
     * For our analysis:
     *   - Raw File Column: "Run"
     *   - Protein Group Column: "Protein.Group"
     *   - Peptide Column: "Modified.Sequence" or "Stripped.Sequence"
     */

    public class ProteomicsData
    {
        public int TotalRawFiles { get; set; }
        public int TotalProteinGroups { get; set; }
        public int TotalPeptides { get; set; }
        public Dictionary<string, int> ProteinCountPerFile { get; set; } = new();
        public Dictionary<string, int> PeptideCountPerFile { get; set; } = new();
        public Dictionary<string, double> TotalIonCurrentPerFile { get; set; } = new();
        public Dictionary<string, double> TargetProteinRatioPerFile { get; set; } = new();
        public Dictionary<string, Dictionary<string, double>> ProteinQuantMatrix { get; set; } = new();

        /// <summary>
        /// For each run whose protein values are not sums of precursor quantities (an Orion result, whose matrix holds
        /// Orion's own protein-group quantity): the summed precursor quantity of each protein group of the run, the unit
        /// of <see cref="TotalIonCurrentPerFile"/>. A run without an entry has that sum in <see cref="ProteinQuantMatrix"/>
        /// itself (a DIA-NN report, a gene matrix). Read it through <see cref="TryGetProteinSignal"/>, wherever a
        /// protein's part of a run's signal is taken.
        /// </summary>
        public Dictionary<string, Dictionary<string, double>> ProteinSignalPerFile { get; set; } = new(StringComparer.Ordinal);

        /// <summary>
        /// The part of <paramref name="run"/>'s signal that comes from <paramref name="protein"/>: its summed precursor
        /// quantity there, whatever quantity the protein matrix holds. False when the run has none.
        /// </summary>
        public bool TryGetProteinSignal(string run, string protein, out double signal)
        {
            if (ProteinSignalPerFile.TryGetValue(run, out var perProtein))
                return perProtein.TryGetValue(protein, out signal);
            signal = 0;
            return ProteinQuantMatrix.TryGetValue(protein, out var perRun) && perRun.TryGetValue(run, out signal);
        }

        /// <summary>
        /// The share of <paramref name="run"/>'s signal that comes from <paramref name="proteins"/>, 0 for a run without
        /// signal. Both parts are summed precursor quantities. For a DIA-NN report the whole is the run's total. For a run
        /// in <see cref="ProteinSignalPerFile"/> it is the signal of the run's protein groups: Orion's total also counts
        /// identifications whose protein group does not count in the run, rows the DIA-NN reader never takes in, and no
        /// protein could ever account for them. Every protein group of a run together gives 1.
        /// </summary>
        public double SignalShare(string run, IReadOnlySet<string> proteins)
        {
            double part = 0, whole = 0;
            if (ProteinSignalPerFile.TryGetValue(run, out var perProtein))
            {
                foreach (var (protein, signal) in perProtein)
                {
                    whole += signal;
                    if (proteins.Contains(protein))
                        part += signal;
                }
            }
            else
            {
                foreach (var (protein, perRun) in ProteinQuantMatrix)
                    if (proteins.Contains(protein) && perRun.TryGetValue(run, out double signal))
                        part += signal;
                whole = TotalIonCurrentPerFile.GetValueOrDefault(run);
            }
            return whole > 0 ? part / whole : 0;
        }

        public Dictionary<string, string> ProteinToGeneMap { get; set; } = new(); // protein group → gene names
        public List<string> RawFileNames { get; set; } = new();

        public Dictionary<string, string> BiologicalConditionPerFile { get; set; } = new();
        public HashSet<string> AllPeptideSequences { get; set; } = new();

        /// <summary>
        /// The distinct protein groups identified in each run (the set behind ProteinCountPerFile). Kept, like
        /// PeptidesPerFile, so a group of runs can report its distinct proteins: summing per-run counts counts a protein
        /// once for every run that saw it. The strings are the pooled ones, so this costs one reference per pair.
        /// </summary>
        public Dictionary<string, string[]> ProteinsPerFile { get; set; } = new();

        /// <summary>
        /// The rule for which protein groups belong to a set of runs, one for the total, a deleted run and every filtered
        /// copy: those with a value in one of <paramref name="runs"/>, and those identified in one of them without a value
        /// (Orion lists such groups, and the reader counts them). Of <paramref name="withoutValue"/>, the groups left with
        /// no value in the runs, this gives the ones that stay, each with an empty row.
        /// </summary>
        public HashSet<string> IdentifiedIn(IEnumerable<string> runs, IEnumerable<string> withoutValue)
        {
            var open = new HashSet<string>(withoutValue, StringComparer.Ordinal);
            var identified = new HashSet<string>(StringComparer.Ordinal);
            foreach (string run in runs)
            {
                if (open.Count == 0)
                    break;
                if (ProteinsPerFile.TryGetValue(run, out var proteins))
                    foreach (string protein in proteins)
                        if (open.Remove(protein))
                            identified.Add(protein);
            }
            return identified;
        }

        /// <summary>
        /// The distinct peptide sequences identified in each run (the set behind PeptideCountPerFile). Empty for a gene
        /// matrix, which has no peptide dimension.
        /// </summary>
        public Dictionary<string, string[]> PeptidesPerFile { get; set; } = new();

        /// <summary>
        /// For each run, the protein groups each peptide sequence was identified under in that run, so that removing a
        /// protein from a run (negative-control background removal) also removes the peptides that run saw only under
        /// it. The report-wide map is one object shared by the report's runs; a sequence the report identifies under
        /// two or more groups is kept per run (see <see cref="RunPeptideGroups"/>). Empty for a gene matrix.
        /// </summary>
        public Dictionary<string, RunPeptideGroups> PeptideProteinGroupsPerFile { get; set; } = new();

        /// <summary>
        /// Distinct protein groups and peptides identified across the given runs, each counted once however many of the
        /// runs saw it. A run missing from this data had no identification pass the filters and adds nothing. A count is
        /// null when this data holds no per-run identities for it (peptides of a gene matrix) or knows none of the runs.
        /// </summary>
        public (int? Proteins, int? Peptides) CountDistinctAcrossRuns(IEnumerable<string> runs)
        {
            var runList = runs as IReadOnlyCollection<string> ?? runs.ToList();
            return (CountDistinct(ProteinsPerFile, runList), CountDistinct(PeptidesPerFile, runList));

            static int? CountDistinct(Dictionary<string, string[]> perFile, IReadOnlyCollection<string> runNames)
            {
                var distinct = new HashSet<string>(StringComparer.Ordinal);
                bool anyKnown = false;
                foreach (var run in runNames)
                {
                    if (!perFile.TryGetValue(run, out var ids))
                        continue;
                    anyKnown = true;
                    distinct.UnionWith(ids);
                }
                return anyKnown ? distinct.Count : null;
            }
        }

        /// <summary>
        /// Protein groups marked as contaminants. Used to exclude from analyses (PCA, UMAP, classification, etc.)
        /// while still allowing contaminant ratio calculations.
        /// </summary>
        public HashSet<string> ContaminantIds { get; set; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// True when this data came from an Excel gene-matrix import (keyed by gene symbol, no peptide dimension —
        /// PeptideCount is substituted with the detected-gene count). Drives honest axis labels in the Explorer.
        /// </summary>
        public bool IsGeneMatrix { get; set; }

        /// <summary>
        /// For an Excel matrix: whether its rows are protein groups (DIA-NN's pg_matrix) with their genes in
        /// <see cref="ProteinToGeneMap"/>, and not genes. False for every other source.
        /// </summary>
        public bool RowsAreProteinGroups { get; set; }

        /// <summary>What the rows of an Excel matrix are, for a label: "protein groups" or "genes".</summary>
        public string MatrixRowsName => RowsAreProteinGroups ? "protein groups" : "genes";

        /// <summary>
        /// The confidence filter the report reader applied to identifications, in words, for texts that state which
        /// identifications a count includes (for example "1% FDR: precursor and protein-group q-values at or below
        /// 0.01"). Empty when no reader recorded one, which is always the case for a gene matrix.
        /// </summary>
        public string IdentificationFilter { get; set; } = string.Empty;

        /// <summary>
        /// What the values of the protein matrix are, when the reader says so: for an Orion result, Orion's own protein-group
        /// quantity with the method the file records ("Orion protein-group quantity: median rollup within this run").
        /// Empty for a DIA-NN report, whose protein values are the sum of its precursor quantities, and for an Orion
        /// result whose method one label cannot describe.
        /// </summary>
        public string ProteinQuantityLabel { get; set; } = string.Empty;

        /// <summary>
        /// For an Orion result that records Parallax provenance: how many identifications Parallax added to each run,
        /// counted whether or not they were left out. Empty when no file of this data records provenance (every DIA-NN
        /// report, an Orion result without Parallax).
        /// </summary>
        public Dictionary<string, int> ParallaxAddedPerFile { get; set; } = new(StringComparer.Ordinal);

        /// <summary>The runs whose identifications added by Parallax were left out of every count (the import's choice).</summary>
        public HashSet<string> ParallaxExcludedRuns { get; set; } = new(StringComparer.Ordinal);

        /// <summary>
        /// The protein groups of the file as its reader recorded them for the protein filters, so the import dialog can count
        /// what each filter value removes without reading the file again (<see cref="ParquetDataService.ReadImportPreviewAsync"/>).
        /// Null for every other read, for data merged from several files and for a gene matrix.
        /// </summary>
        public ProteinGroupFilter? ProteinFilter { get; set; }

        /// <summary>
        /// For each run of an import whose options record the protein filters (off included), the filters it was read with
        /// (<see cref="ImportFilterRecord"/>). No entry for a run of an import that records none, nor for a gene matrix. The
        /// merge of several files and every copy of the data for some runs carry it.
        /// </summary>
        public Dictionary<string, ImportFilterRecord> FilterRecordPerFile { get; set; } = new(StringComparer.Ordinal);

        /// <summary>
        /// The distinct filter records of <paramref name="runs"/> (every run when null), in the order of the runs; empty when
        /// none of them has one.
        /// </summary>
        public IReadOnlyList<ImportFilterRecord> FilterRecords(IEnumerable<string>? runs = null) =>
            (runs ?? RawFileNames).Select(run => FilterRecordPerFile.GetValueOrDefault(run)).Where(record => record != null)
                .Distinct().ToList()!;

        /// <summary>Whether this data records which identifications Parallax added.</summary>
        public bool HasParallaxProvenance => ParallaxAddedPerFile.Count > 0;

        /// <summary>
        /// The identifications Parallax added, in words, for example "17,582 IDs added by Parallax (included)": over every
        /// run, or over <paramref name="runs"/> when given (one import's runs). Empty when none of those runs records
        /// provenance.
        /// </summary>
        public string DescribeParallax(IEnumerable<string>? runs = null)
        {
            var counted = (runs ?? ParallaxAddedPerFile.Keys).Distinct(StringComparer.Ordinal)
                .Where(ParallaxAddedPerFile.ContainsKey).ToList();
            if (counted.Count == 0)
                return string.Empty;
            int added = counted.Sum(run => ParallaxAddedPerFile[run]);
            int excluded = counted.Count(ParallaxExcludedRuns.Contains);
            string choice = excluded == 0 ? "included" : excluded == counted.Count ? "excluded" : "excluded in some runs";
            return $"{added.ToString("N0", CultureInfo.InvariantCulture)} {(added == 1 ? "ID" : "IDs")} added by Parallax ({choice})";
        }

        /// <summary>
        /// Which identifications the counts of this data include, for captions and tooltips: the reader's filter, or
        /// for a gene matrix the values as DIA-NN exported them.
        /// </summary>
        public string DescribeIdentifications()
        {
            string identifications = IsGeneMatrix ? "values as exported in the gene matrix"
                : string.IsNullOrEmpty(IdentificationFilter) ? "no confidence filter recorded"
                : IdentificationFilter;
            return string.IsNullOrEmpty(ProteinQuantityLabel) ? identifications : $"{identifications}; protein values: {ProteinQuantityLabel}";
        }
    }



    public class ColumnMapping
    {
        // ---- Canonical DIA-NN columns -----------------------------------------------------------------------
        // These were previously written as literals at five call sites, and they DISAGREED: the in-memory analysis
        // matrix was built from Ms1.Area/Modified.Sequence while the persisted protein_quant_summary, the import
        // preview, the Plate Browser columns and the parquet-derived REFERENCE all used
        // Precursor.Quantity/Stripped.Sequence. The consequences were not cosmetic - a cell could be scored on one
        // quantity against a reference built from the other, the marker classifier (which reads
        // protein_quant_summary) and the profile classifier (which reads the in-memory matrix) disagreed by
        // construction, and two different quantities were displayed under one "Total Ion Current" label.
        //
        // Precursor.Quantity is DIA-NN's headline precursor quantity and was already what the stored data and the
        // reference used, so it is the single source of truth here.

        /// <summary>DIA-NN's precursor quantity — the quantity every path must agree on.</summary>
        public const string DefaultQuantityColumn = "Precursor.Quantity";

        /// <summary>Peptide identity column. Stripped (unmodified) sequence, matching the stored data.</summary>
        public const string DefaultPeptideColumn = "Stripped.Sequence";

        public string RawFileColumn { get; set; } = string.Empty;
        public string ProteinGroupColumn { get; set; } = string.Empty;
        public string PeptideColumn { get; set; } = string.Empty;
        public string TotalIonCurrentColumn { get; set; } = string.Empty;

        /// <summary>
        /// The columns of a DIA-NN report that the program reads: Run, Protein.Group, <see cref="DefaultPeptideColumn"/>
        /// and <see cref="DefaultQuantityColumn"/>. The one mapping of the import, its preview, the project load and the
        /// parquet reference; a new object each call.
        /// </summary>
        public static ColumnMapping CreateDiannDefault() => new ColumnMapping
        {
            RawFileColumn = "Run",
            ProteinGroupColumn = "Protein.Group",
            PeptideColumn = DefaultPeptideColumn,
            TotalIonCurrentColumn = DefaultQuantityColumn,
        };
    }

    /// <summary>
    /// Blast-radius numbers for a biological condition: how many rows in each
    /// affected table would be removed by a cascade delete of this condition.
    /// </summary>
    public class ConditionStats
    {
        public string Condition { get; set; } = string.Empty;
        public int RawFileCount { get; set; }
        public int PlateCount { get; set; }
        public List<string> PlateNames { get; set; } = new();
        public int ClassificationCount { get; set; }
        public int ProteinQuantRowCount { get; set; }
        public int ExclusionCount { get; set; }
        public List<int> OrphanImportIdsAfterDelete { get; set; } = new();
        public int OrphanImportCount => OrphanImportIdsAfterDelete?.Count ?? 0;
    }

    /// <summary>
    /// Counts of rows actually deleted by DeleteConditionCascadeAsync.
    /// </summary>
    public class DeleteConditionResult
    {
        public string Condition { get; set; } = string.Empty;
        public int DeletedRawFiles { get; set; }
        public int DeletedClassifications { get; set; }
        public int DeletedProteinQuantRows { get; set; }
        public int DeletedExclusions { get; set; }
        public int DeletedOrphanImports { get; set; }
    }

    /// <summary>
    /// What an import holds in the project, for the question before it is deleted: its runs, their stored quantities, their
    /// cell-type labels and exclusions, the cellenONE cells linked to them, and the conditions no other run has.
    /// </summary>
    public sealed record ImportContents(int ImportId, string FileName, int Runs, int Quantities, int Labels, int Exclusions,
        int LinkedCells, IReadOnlyList<string> ConditionsLeftEmpty);

    /// <summary>
    /// The project no longer matches what the user saw when the file was picked: the import it was to replace is gone,
    /// or another import names the file it is written under (another window on the same project replaced, removed or
    /// imported meanwhile). Nothing is written.
    /// </summary>
    public sealed class ImportPickOutdatedException : InvalidOperationException
    {
        public ImportPickOutdatedException(string message) : base(message) { }
    }

    public class ParquetDataService : DatabaseServiceBase
    {
        // Constructor for database operations
        public ParquetDataService(string projectDbPath) : base(projectDbPath)
        {
        }

        // Parameterless constructor for file parsing only (backwards compatibility)
        public ParquetDataService() : base(null)
        {
        }

        /// <summary>Where the program deletes an import, for the messages that tell the user to.</summary>
        public const string DeleteImportPlace = "Utils ▸ Project Browser ▸ Plate Data, \"Delete import...\" beside it";

        // Lets a test hold a read at its start, on the thread the read runs on, to see which thread that is and whether
        // the caller had its task back by then. Null in the application.
        private Action? _beforeReadForTest;

        // ---- Identification confidence -------------------------------------------------------------------------
        // DIA-NN's q-values were previously ignored entirely, so every identification was accepted no matter how
        // poor. 1% FDR is the field convention and the level published single-cell proteomics numbers are quoted
        // at; set a threshold to 0 to disable that filter and reproduce the unfiltered behaviour.

        /// <summary>The q-value cutoff the reader applies to Q.Value and PG.Q.Value unless told otherwise: 1% FDR.</summary>
        public const double DefaultQValueThreshold = 0.01;

        /// <summary>
        /// Precursor-level q-value cutoff (Q.Value) of a new import, and of a file whose import recorded none. 0 disables.
        /// Default 0.01 = 1% FDR.
        /// </summary>
        public double QValueThreshold { get; set; } = DefaultQValueThreshold;

        /// <summary>
        /// Protein-group q-value cutoff (PG.Q.Value) of a new import, and of a file whose import recorded none. 0 disables.
        /// Default 0.01 = 1% FDR.
        /// </summary>
        public double ProteinQValueThreshold { get; set; } = DefaultQValueThreshold;

        /// <summary>
        /// The two q-value cutoffs a DIA-NN report is read with: those <paramref name="options"/> record, so a project reads
        /// its files as it imported them whatever this program's defaults have become, and the given ones where they record
        /// none (every import made before they were recorded). The reader and the protein coverage both take them from here.
        /// </summary>
        internal static (double Precursor, double ProteinGroup) QCutoffs(ImportOptions options, double precursor, double proteinGroup) =>
            (options?.PrecursorQ ?? precursor, options?.ProteinQ ?? proteinGroup);

        /// <summary>Rows rejected by the q-value filters during the last parse, for honest reporting.</summary>
        public long RowsFilteredByQValue => Interlocked.Read(ref _rowsFilteredByQValue);
        private long _rowsFilteredByQValue; // added to once per report read; reports may be read at the same time

        /// <summary>
        /// The q-value filter applied to a report, in words: the precursor cutoff when the report has a Q.Value column
        /// and the protein-group cutoff when it has a PG.Q.Value column (null for a filter not applied).
        /// </summary>
        public static string DescribeQValueFilter(double? precursorCutoff, double? proteinGroupCutoff)
        {
            static string Number(double v) => v.ToString("0.####", CultureInfo.InvariantCulture);
            static string Percent(double v) => (v * 100).ToString("0.##", CultureInfo.InvariantCulture) + "%";

            if (precursorCutoff is double both && proteinGroupCutoff is double pg && both == pg)
                return $"{Percent(both)} FDR: precursor and protein-group q-values at or below {Number(both)}";
            if (precursorCutoff is double q && proteinGroupCutoff is double g)
                return $"precursor q-value at or below {Number(q)} and protein-group q-value at or below {Number(g)}";
            if (precursorCutoff is double onlyQ)
                return $"{Percent(onlyQ)} FDR: precursor q-value at or below {Number(onlyQ)} (no protein-group q-value in the report)";
            if (proteinGroupCutoff is double onlyG)
                return $"{Percent(onlyG)} FDR: protein-group q-value at or below {Number(onlyG)} (no precursor q-value in the report)";
            return "no q-value filter (the report has no q-value column)";
        }

        /// <summary>
        /// True when the value is present, numeric and at or below the threshold. A missing or unparsable q-value
        /// FAILS: an identification carrying no confidence must not be admitted as though it had passed.
        /// </summary>
        /// <summary>A string column as string[]; any other element type goes through ToString() as before.</summary>
        private static string[] AsStrings(Array column)
        {
            if (column is string[] s) return s;
            var result = new string[column.Length];
            for (int i = 0; i < result.Length; i++) result[i] = column.GetValue(i)?.ToString();
            return result;
        }

        /// <summary>
        /// The quantity column as doubles, with the exact semantics of the original per-row
        /// <c>value != null &amp;&amp; double.TryParse(value.ToString(), out v)</c>: a float becomes the double nearest its
        /// shortest current-culture decimal form (NOT the widened float), which is kept so every intensity, sum and
        /// downstream number stays bit-identical. Formatting and parsing go through a stack buffer, so nothing is
        /// allocated per row.
        /// </summary>
        private static void ToQuantities(Array column, out double[] values, out bool[] parsed)
        {
            int n = column.Length;
            values = new double[n];
            parsed = new bool[n];
            var culture = System.Globalization.CultureInfo.CurrentCulture;
            const System.Globalization.NumberStyles styles =
                System.Globalization.NumberStyles.Float | System.Globalization.NumberStyles.AllowThousands;
            Span<char> buf = stackalloc char[64];

            switch (column)
            {
                case float[] f:
                    for (int i = 0; i < n; i++)
                        parsed[i] = f[i].TryFormat(buf, out int len, default, culture)
                                    && double.TryParse(buf.Slice(0, len), styles, culture, out values[i]);
                    return;
                case double[] d:
                    for (int i = 0; i < n; i++)
                        parsed[i] = d[i].TryFormat(buf, out int len, default, culture)
                                    && double.TryParse(buf.Slice(0, len), styles, culture, out values[i]);
                    return;
                default:
                    // Any other column type; a quantity stored as text is read invariantly (MachineText).
                    for (int i = 0; i < n; i++)
                        parsed[i] = MachineText.TryParseQuantity(column.GetValue(i), out values[i]);
                    return;
            }
        }

        /// <summary>
        /// PassesThreshold for a whole column; floats are widened exactly as Convert.ToDouble does. A null or NaN value
        /// fails. The protein coverage applies the same test to the same columns, so both keep the same rows.
        /// </summary>
        internal static bool[] PassFlags(Array column, double threshold)
        {
            var pass = new bool[column.Length];
            if (column is float[] f)
            {
                for (int i = 0; i < f.Length; i++)
                {
                    double q = f[i];
                    pass[i] = threshold <= 0 || (!double.IsNaN(q) && q <= threshold);
                }
                return pass;
            }
            for (int i = 0; i < pass.Length; i++) pass[i] = PassesThreshold(column.GetValue(i), threshold);
            return pass;
        }

        private static bool PassesThreshold(object value, double threshold)
        {
            if (threshold <= 0) return true;
            if (value == null) return false;
            try
            {
                double q = Convert.ToDouble(value, System.Globalization.CultureInfo.InvariantCulture);
                return !double.IsNaN(q) && q <= threshold;
            }
            catch
            {
                return false;
            }
        }

        // ==================== FILE PARSING METHODS ====================

        public async Task<List<string>> GetColumnNamesAsync(string filePath)
        {
            if (!File.Exists(filePath))
                throw new FileNotFoundException("Parquet file not found", filePath);

            using (Stream fileStream = File.OpenRead(filePath))
            {
                await using (var parquetReader = await ParquetReader.CreateAsync(fileStream))
                {
                    return parquetReader.Schema.GetDataFields()
                        .Select(f => f.Name)
                        .ToList();
                }
            }
        }

        /// <summary>
        /// Gets a mapping from raw file names to raw file IDs
        /// </summary>
        public async Task<Dictionary<string, int>> GetRawFileNameToIdMappingAsync()
        {
            var list = await QueryAsync(
                "SELECT raw_file_id, raw_file_name FROM raw_files",
                reader => (Id: reader.GetInt32(0), Name: reader.GetString(1)));

            // A bare ToDictionary here throws "An item with the same key has already been added",
            // which names nothing and aborts the caller's load pipeline halfway through. Nothing in
            // the schema stops the same run being registered twice, so say exactly which runs are
            // ambiguous - silently picking one of them would attribute counts and classifications
            // to an arbitrary row.
            var duplicates = list.GroupBy(r => r.Name, StringComparer.Ordinal)
                                 .Where(g => g.Count() > 1)
                                 .Select(g => g.Key)
                                 .OrderBy(n => n, StringComparer.Ordinal)
                                 .ToList();

            if (duplicates.Count > 0)
            {
                string named = string.Join(", ", duplicates.Take(10));
                if (duplicates.Count > 10)
                    named += $", ... (+{duplicates.Count - 10} more)";

                throw new InvalidOperationException(
                    $"{duplicates.Count} run name(s) are registered more than once in this project: {named}. " +
                    "This happens when the same search result was imported twice. Delete the duplicate " +
                    $"import before continuing ({DeleteImportPlace}): while it exists, per-run counts and cell-type " +
                    "classifications cannot be attributed to a single run unambiguously.");
            }

            return list.ToDictionary(r => r.Name, r => r.Id);
        }

        /// <summary>
        /// Gets all imported parquet file names
        /// </summary>
        /// <summary>The column mapping each import recorded, by its file name (null where none was recorded).</summary>
        public async Task<Dictionary<string, string?>> GetImportColumnMappingsAsync()
        {
            var rows = await QueryAsync(
                "SELECT file_name, column_mapping FROM parquet_imports",
                reader => (Name: reader.GetString(0), Mapping: reader.IsDBNull(1) ? null : reader.GetString(1)));
            var mappings = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            foreach (var (name, mapping) in rows)
                mappings[name] = mapping;
            return mappings;
        }

        /// <summary>
        /// The file names of the project's imports, oldest first. The project open lists them, so a project made before
        /// the engine was recorded gains the record's engine columns here (<see cref="GetImportRecordsAsync"/>).
        /// </summary>
        public Task<List<string>> GetAllImportedParquetFilesAsync() => WithConnectionAsync(async connection =>
        {
            await ProjectDatabaseService.EnsureImportRecordColumnsAsync(connection);
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT file_name FROM parquet_imports ORDER BY import_timestamp ASC";
            var names = new List<string>();
            using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
                names.Add(reader.GetString(0));
            return names;
        });

        /// <summary>
        /// The project's import records, oldest first: each file with its engine, the engine's version and the options it
        /// was read with. A project made before the engine was recorded gains those columns first, and its imports are
        /// DIA-NN's.
        /// </summary>
        public Task<List<ParquetImportInfo>> GetImportRecordsAsync() => WithConnectionAsync(async connection =>
        {
            await ProjectDatabaseService.EnsureImportRecordColumnsAsync(connection);
            using var command = connection.CreateCommand();
            command.CommandText = @"
                SELECT import_id, plate_id, file_name, file_hash, import_timestamp, protein_count, cell_count, column_mapping,
                       engine, engine_version, import_options
                FROM parquet_imports ORDER BY import_timestamp ASC, import_id ASC";
            var records = new List<ParquetImportInfo>();
            using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
                records.Add(new ParquetImportInfo
                {
                    ImportId = reader.GetInt32(0),
                    PlateId = reader.GetInt32(1),
                    FileName = reader.GetString(2),
                    FileHash = reader.GetString(3),
                    ImportTimestamp = StoredTimestamp(reader.GetString(4)),
                    ProteinCount = reader.GetInt32(5),
                    CellCount = reader.GetInt32(6),
                    ColumnMappingJson = reader.GetString(7),
                    Engine = reader.GetString(8),
                    EngineVersion = reader.IsDBNull(9) ? null : reader.GetString(9),
                    ImportOptionsJson = reader.IsDBNull(10) ? null : reader.GetString(10),
                });
            return records;
        });

        /// <summary>
        /// The search engines of the project's imports in words, for the header of an export: each engine once, in the
        /// order of the imports, with the versions its imports record ("Orion 1.0.0.7", "DIA-NN", "Orion 1.0.0.7 and
        /// 1.0.0.9"; two engines joined by "; "). Empty when the project has no import.
        /// </summary>
        public async Task<string> DescribeSearchEnginesAsync()
        {
            var records = await GetImportRecordsAsync();
            return string.Join("; ", records.GroupBy(r => r.Engine, StringComparer.Ordinal).Select(engine =>
            {
                var versions = engine.Select(r => r.EngineVersion).Where(v => !string.IsNullOrWhiteSpace(v))
                    .Distinct(StringComparer.Ordinal).ToList();
                return versions.Count == 0 ? engine.Key : engine.Key + " " + string.Join(" and ", versions);
            }));
        }

        /// <summary>
        /// What each import of the project holds, one line per import, oldest first, for the Project Browser: its file, the
        /// search engine and its version, its runs, the search's own q limit when recorded, and the identifications Parallax
        /// added to its runs as <paramref name="loaded"/> (the data as loaded) counts them, for example
        /// "cells.orn: Orion 1.0.0.7, 30 runs, q 1%, 17,582 IDs added by Parallax (included)" or "report.parquet: DIA-NN, 113 runs".
        /// </summary>
        public async Task<List<(int ImportId, string Text)>> DescribeImportsAsync(ProteomicsData? loaded)
        {
            var records = await GetImportRecordsAsync();
            var runsOfImport = (await GetRawFilesAsync()).GroupBy(run => run.ImportId)
                .ToDictionary(group => group.Key, group => group.Select(run => run.RawFileName).ToList());
            var lines = new List<(int, string)>();
            foreach (var record in records)
            {
                var runs = runsOfImport.GetValueOrDefault(record.ImportId) ?? [];
                var parts = new List<string>
                {
                    string.IsNullOrWhiteSpace(record.EngineVersion) ? record.Engine : $"{record.Engine} {record.EngineVersion}",
                    $"{runs.Count.ToString("N0", CultureInfo.InvariantCulture)} {(runs.Count == 1 ? "run" : "runs")}",
                };
                var options = ReadImportOptions(record);
                if (options?.SearchQLimit is double q)
                    parts.Add("q " + (q * 100).ToString("0.##", CultureInfo.InvariantCulture) + "%");
                if (loaded?.DescribeParallax(runs) is { Length: > 0 } parallax)
                    parts.Add(parallax);

                var filters = ReadProteinFilters(options);
                if (filters.FiltersQ)
                    parts.Add(FormattableString.Invariant($"protein q {filters.ProteinGroupQ}"));
                if (filters.FiltersPeptides)
                    parts.Add(FormattableString.Invariant($"at least {filters.MinimumPeptides} peptides"));
                if (record.Engine == SearchEngines.Orion && filters.FiltersFragments)
                    parts.Add(FormattableString.Invariant($"at least {filters.MinimumFragments} {(filters.MinimumFragments == 1 ? "fragment" : "fragments")}"));
                lines.Add((record.ImportId, $"{record.FileName}: {string.Join(", ", parts)}"));
            }
            return lines;
        }

        /// <summary>The stored options used in the import description.</summary>
        private static ImportOptions? ReadImportOptions(ParquetImportInfo record)
        {
            try { return ImportOptions.FromJson(record.ImportOptionsJson); }
            catch (System.Text.Json.JsonException) { return null; }
        }

        /// <summary>The stored protein filters used in the import description; out-of-range values read as off rather than failing the list.</summary>
        private static ProteinFilterValues ReadProteinFilters(ImportOptions? options)
        {
            try { return ProteinFilterValues.From(options); }
            catch (ArgumentOutOfRangeException) { return ProteinFilterValues.Off; }
        }

        /// <summary>An import's stored time; text no version of the program wrote reads as no time rather than failing the list.</summary>
        private static DateTime StoredTimestamp(string text) =>
            MachineText.TryParseRoundTripDate(text, out var date) ? date
            : DateTime.TryParse(text, CultureInfo.CurrentCulture, DateTimeStyles.None, out date) ? date
            : default;

        /// <summary>
        /// Loads multiple parquet files and merges them into a single ProteomicsData object
        /// </summary>
        public async Task<ProteomicsData> LoadMultipleParquetFilesAsync(List<string> filePaths, ColumnMapping mapping)
        {
            if (filePaths == null || filePaths.Count == 0)
                return new ProteomicsData();

            // The same path listed twice (two parquet_imports rows pointing at one file on disk) is
            // one dataset, not two: loading it twice would double every per-run count merged below.
            var distinctPaths = filePaths
                .Where(p => !string.IsNullOrEmpty(p))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (distinctPaths.Count == 0)
                return new ProteomicsData();

            // Which file each run was first seen in, so a run claimed by two different files can be
            // named in the error below.
            var runSourceFile = new Dictionary<string, string>(StringComparer.Ordinal);

            // Every file is read at the same time; each is taken up in the order of the list, so the merge, and the
            // first error a file or a collision raises, are what reading them one after another gave.
            var loads = distinctPaths.Select(path => LoadParquetFileAsync(path, mapping)).ToList();
            try
            {
            // Load the first file as the base
            var mergedData = await loads[0];
            // The merged runs as a set, so adding each file's runs is one lookup a run, not a walk of the list.
            var mergedRuns = new HashSet<string>(mergedData.RawFileNames, StringComparer.Ordinal);

            foreach (var rawFile in mergedData.RawFileNames)
                runSourceFile[rawFile] = distinctPaths[0];

            // Merge additional files
            for (int i = 1; i < distinctPaths.Count; i++)
            {
                var additionalData = await loads[i];

                // Per-run protein/peptide counts are distinct-set cardinalities computed within one
                // file, and the quant matrix below is last-write-wins. Accumulating counts for a run
                // that also exists in another file would report roughly double its identifications
                // while the intensities behind them stay single-file - a plausible wrong number that
                // reaches the QC protein cutoff and the Explorer tooltips. Two files claiming the
                // same run is a data-integrity error, so refuse it instead of reconciling it.
                var collisions = additionalData.RawFileNames
                    .Where(rf => runSourceFile.ContainsKey(rf))
                    .ToList();

                if (collisions.Count > 0)
                {
                    string named = string.Join(", ", collisions.Take(10));
                    if (collisions.Count > 10)
                        named += $", ... (+{collisions.Count - 10} more)";

                    throw new InvalidOperationException(
                        $"'{Path.GetFileName(distinctPaths[i])}' and " +
                        $"'{Path.GetFileName(runSourceFile[collisions[0]])}' both contain " +
                        $"{collisions.Count} of the same run(s): {named}. Per-run protein, peptide and " +
                        "TIC counts cannot be merged across files that share a run. Delete one of the " +
                        $"two imports from the project ({DeleteImportPlace}).");
                }

                foreach (var rawFile in additionalData.RawFileNames)
                    runSourceFile[rawFile] = distinctPaths[i];

                // Reports read with different filters: the description names each, so no count claims one filter.
                if (!string.Equals(mergedData.IdentificationFilter, additionalData.IdentificationFilter, StringComparison.Ordinal)
                    && !mergedData.IdentificationFilter.Split("; ").Contains(additionalData.IdentificationFilter))
                    mergedData.IdentificationFilter = $"{mergedData.IdentificationFilter}; {additionalData.IdentificationFilter}";
                if (additionalData.ProteinQuantityLabel.Length > 0
                    && !mergedData.ProteinQuantityLabel.Split("; ").Contains(additionalData.ProteinQuantityLabel))
                    mergedData.ProteinQuantityLabel = mergedData.ProteinQuantityLabel.Length == 0
                        ? additionalData.ProteinQuantityLabel
                        : $"{mergedData.ProteinQuantityLabel}; {additionalData.ProteinQuantityLabel}";

                // Merge RawFileNames
                foreach (var rawFile in additionalData.RawFileNames)
                {
                    if (mergedRuns.Add(rawFile))
                        mergedData.RawFileNames.Add(rawFile);
                }

                // Merge ProteinCountPerFile (the guard above rules out a key collision)
                foreach (var kvp in additionalData.ProteinCountPerFile)
                {
                    if (mergedData.ProteinCountPerFile.ContainsKey(kvp.Key))
                        mergedData.ProteinCountPerFile[kvp.Key] += kvp.Value;
                    else
                        mergedData.ProteinCountPerFile[kvp.Key] = kvp.Value;
                }

                // Merge PeptideCountPerFile (the guard above rules out a key collision)
                foreach (var kvp in additionalData.PeptideCountPerFile)
                {
                    if (mergedData.PeptideCountPerFile.ContainsKey(kvp.Key))
                        mergedData.PeptideCountPerFile[kvp.Key] += kvp.Value;
                    else
                        mergedData.PeptideCountPerFile[kvp.Key] = kvp.Value;
                }

                // Merge ProteinsPerFile and PeptidesPerFile (the guard above rules out a key collision)
                foreach (var kvp in additionalData.ProteinsPerFile)
                    mergedData.ProteinsPerFile[kvp.Key] = kvp.Value;
                foreach (var kvp in additionalData.PeptidesPerFile)
                    mergedData.PeptidesPerFile[kvp.Key] = kvp.Value;
                foreach (var kvp in additionalData.PeptideProteinGroupsPerFile)
                    mergedData.PeptideProteinGroupsPerFile[kvp.Key] = kvp.Value;
                foreach (var kvp in additionalData.ProteinSignalPerFile)
                    mergedData.ProteinSignalPerFile[kvp.Key] = kvp.Value;
                foreach (var kvp in additionalData.ParallaxAddedPerFile)
                    mergedData.ParallaxAddedPerFile[kvp.Key] = kvp.Value;
                foreach (var kvp in additionalData.FilterRecordPerFile)
                    mergedData.FilterRecordPerFile[kvp.Key] = kvp.Value;
                mergedData.ParallaxExcludedRuns.UnionWith(additionalData.ParallaxExcludedRuns);

                // Merge TotalIonCurrentPerFile (the guard above rules out a key collision)
                foreach (var kvp in additionalData.TotalIonCurrentPerFile)
                {
                    if (mergedData.TotalIonCurrentPerFile.ContainsKey(kvp.Key))
                        mergedData.TotalIonCurrentPerFile[kvp.Key] += kvp.Value;
                    else
                        mergedData.TotalIonCurrentPerFile[kvp.Key] = kvp.Value;
                }

                // Merge BiologicalConditionPerFile
                foreach (var kvp in additionalData.BiologicalConditionPerFile)
                {
                    mergedData.BiologicalConditionPerFile[kvp.Key] = kvp.Value;
                }

                // Merge ProteinQuantMatrix
                foreach (var proteinKvp in additionalData.ProteinQuantMatrix)
                {
                    if (!mergedData.ProteinQuantMatrix.ContainsKey(proteinKvp.Key))
                    {
                        mergedData.ProteinQuantMatrix[proteinKvp.Key] = new Dictionary<string, double>();
                    }

                    foreach (var fileKvp in proteinKvp.Value)
                    {
                        mergedData.ProteinQuantMatrix[proteinKvp.Key][fileKvp.Key] = fileKvp.Value;
                    }
                }

                // Merge ProteinToGeneMap
                foreach (var kvp in additionalData.ProteinToGeneMap)
                {
                    mergedData.ProteinToGeneMap[kvp.Key] = kvp.Value;
                }

                // Merge unique peptide sequences
                mergedData.AllPeptideSequences.UnionWith(additionalData.AllPeptideSequences);
            }

            // Recalculate totals
            mergedData.TotalRawFiles = mergedData.RawFileNames.Count;
            mergedData.TotalProteinGroups = mergedData.ProteinQuantMatrix.Count;
            mergedData.TotalPeptides = mergedData.AllPeptideSequences.Count;

            return mergedData;
            }
            finally
            {
                // Files read after the one that stopped the merge: their failures are observed here.
                foreach (var load in loads)
                    load.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            }
        }

        /// <summary>
        /// Gets the most recent import ID
        /// </summary>
        public async Task<int?> GetMostRecentImportIdAsync()
        {
            var result = await ExecuteScalarAsync<int>(
                "SELECT import_id FROM parquet_imports ORDER BY import_timestamp DESC LIMIT 1",
                defaultValue: -1);

            return result == -1 ? null : result;
        }

        /// <summary>
        /// Reads a report into ProteomicsData off the calling thread, so a load started from the UI leaves the UI thread
        /// free (the wait screen keeps moving). The row groups are decoded at the same time, each through its own reader,
        /// and gathered one after another in file order, so every insertion, every sum and every count happens in the
        /// order a row-by-row reading gives: the data is the same to the bit. An Orion result (.orn) is read through
        /// <see cref="OrionResultReader"/> instead, with the options its import recorded (<see cref="ReadOrionResultAsync"/>);
        /// <paramref name="mapping"/> applies to a DIA-NN report only. A DIA-NN report is read with the protein filters its
        /// import recorded and the q-value cutoffs it recorded (<see cref="StoredOptionsAsync"/>, <see cref="QCutoffs"/>);
        /// without filters and at this service's cutoffs when it has no project or the project no DIA-NN import of that name.
        /// </summary>
        public Task<ProteomicsData> LoadParquetFileAsync(string filePath, ColumnMapping mapping) =>
            string.Equals(Path.GetExtension(filePath), SearchResultFormat.OrionExtension, StringComparison.OrdinalIgnoreCase)
                ? ReadOrionResultAsync(filePath)
                : Task.Run(async () =>
                {
                    var options = await StoredOptionsAsync(filePath, SearchEngines.DiaNn);
                    return await ParquetReadLimit.ReportAsync(() => ReadParquetFileAsync(filePath, mapping, options, keepFilter: false));
                });

        /// <summary>
        /// A result read for a reference profile. A file whose contents this project imported, whatever its name or folder
        /// now, is read as that import read it (its protein filters, its q-value cutoffs, its choice about Parallax's
        /// identifications), so that the reference holds what the cells it will classify can have; the import is named in
        /// the answer. Any other file is read as a new one: no filter, this service's cutoffs.
        /// </summary>
        public async Task<(ProteomicsData Data, string ReadAsImport)> LoadForReferenceAsync(string path, string engine)
        {
            ParquetImportInfo import = null;
            if (!string.IsNullOrEmpty(DatabasePath) && File.Exists(DatabasePath))
            {
                string hash = await Task.Run(() => CalculateFileHash(path));
                import = (await GetImportRecordsAsync()).LastOrDefault(record =>
                    record.Engine == engine && string.Equals(record.FileHash, hash, StringComparison.OrdinalIgnoreCase));
            }
            var options = ImportOptions.FromJson(import?.ImportOptionsJson);
            var data = engine == SearchEngines.Orion
                ? await OrionResultReader.ReadAsync(path, options)
                : await Task.Run(() => ParquetReadLimit.ReportAsync(() =>
                    ReadParquetFileAsync(path, ColumnMapping.CreateDiannDefault(), options, keepFilter: false)));
            return (data, import?.FileName);
        }

        /// <summary>
        /// Reads a picked file for the import dialog, as the import will read it: an Orion result or a DIA-NN report (as
        /// <paramref name="engine"/> says) with <paramref name="options"/>, the protein filters included, whatever this
        /// service's project records. The data carries the file's protein groups as recorded for the filters
        /// (<see cref="ProteomicsData.ProteinFilter"/>), so the dialog counts what other filter values would remove without
        /// reading the file again.
        /// </summary>
        public Task<ProteomicsData> ReadImportPreviewAsync(string path, string engine, ImportOptions? options) =>
            engine == SearchEngines.Orion
                ? OrionResultReader.ReadAsync(path, options, keepFilter: true)
                : Task.Run(() => ParquetReadLimit.ReportAsync(() =>
                    ReadParquetFileAsync(path, ColumnMapping.CreateDiannDefault(), options, keepFilter: true)));

        /// <summary>
        /// An Orion result read as its import read it: with the options the project's record of that file holds (the
        /// import file's name is unique in a project), or the reader's defaults when this service has no project or the
        /// project has no Orion import of that name (a file being previewed).
        /// </summary>
        private async Task<ProteomicsData> ReadOrionResultAsync(string path) =>
            await OrionResultReader.ReadAsync(path, await StoredOrionOptionsAsync(path));

        /// <summary>
        /// The options the project's Orion import of <paramref name="path"/> recorded, found by the file's name (unique in a
        /// project); null when this service has no project or the project has no Orion import of that name.
        /// </summary>
        public Task<ImportOptions?> StoredOrionOptionsAsync(string path) => StoredOptionsAsync(path, SearchEngines.Orion);

        /// <summary>
        /// The options the project's import of <paramref name="path"/> by <paramref name="engine"/> recorded, found by the
        /// file's name (unique in a project); null when this service has no project, the project has no such import, or the
        /// import recorded none (every DIA-NN import made before the protein filters).
        /// </summary>
        public async Task<ImportOptions?> StoredOptionsAsync(string path, string engine)
        {
            if (string.IsNullOrEmpty(DatabasePath) || !File.Exists(DatabasePath))
                return null;
            string name = Path.GetFileName(path);
            var record = (await GetImportRecordsAsync()).LastOrDefault(r =>
                r.Engine == engine && string.Equals(r.FileName, name, StringComparison.OrdinalIgnoreCase));
            return ImportOptions.FromJson(record?.ImportOptionsJson);
        }

        // The columns of one row group as the gathering loop reads them, converted once.
        private sealed class DecodedRowGroup
        {
            public string[] RawFiles, Proteins, Peptides, Genes;
            public double[] Quantities;
            public bool[] QuantityParsed, QPass, PgQPass;
        }

        // Row group index decoded through a reader of its own, so several are decoded at once. The fields are found again
        // by name in this reader's schema; text values go through the shared, thread-safe pool. A null name is a column
        // not read.
        private static async Task<DecodedRowGroup> DecodeRowGroupAsync(string filePath, int index, string[] columnNames,
            double qThreshold, double pgQThreshold, StringPool pool)
        {
            using Stream stream = File.OpenRead(filePath);
            await using var reader = await ParquetReader.CreateAsync(stream);
            var fields = reader.Schema.GetDataFields();
            Parquet.Schema.DataField Field(string name) => fields.First(f => f.Name.Equals(name, StringComparison.Ordinal));
            using var group = reader.OpenRowGroupReader(index);
            async Task<Array> Read(string name) => name == null ? null : await ParquetColumnReader.ReadAsync(group, Field(name), pool);

            // The same reads, in the same order, as the row-by-row reading made on its one reader.
            var rawFileColumn = await Read(columnNames[0]);
            var proteinColumn = await Read(columnNames[1]);
            var peptideColumn = await Read(columnNames[2]);
            var ticColumn = await Read(columnNames[3]);
            var genesColumn = await Read(columnNames[4]);
            var qColumn = await Read(columnNames[5]);
            var pgQColumn = await Read(columnNames[6]);

            ToQuantities(ticColumn, out double[] quantities, out bool[] parsed);
            return new DecodedRowGroup
            {
                RawFiles = AsStrings(rawFileColumn),
                Proteins = AsStrings(proteinColumn),
                Peptides = AsStrings(peptideColumn),
                Genes = genesColumn != null ? AsStrings(genesColumn) : null,
                Quantities = quantities,
                QuantityParsed = parsed,
                QPass = qColumn != null ? PassFlags(qColumn, qThreshold) : null,
                PgQPass = pgQColumn != null ? PassFlags(pgQColumn, pgQThreshold) : null,
            };
        }

        /// <summary>
        /// The protein groups of a report as the filters see them: every row that passes the per-row q-value cuts and names
        /// a run and a protein group, with its sequence and its protein-group q-value from <paramref name="groupQColumn"/>
        /// (none when null); every run of the report is registered, a run with no passing row too. The row groups are
        /// decoded at the same time, each through its own reader, under the shared read limit. <paramref name="columnNames"/>
        /// are the run, protein, peptide, Q.Value, PG.Q.Value and group q-value columns (null for one not read).
        /// </summary>
        private static async Task<ProteinGroupFilter> RecordProteinGroupsAsync(string filePath, int groupCount, string[] columnNames,
            string groupQColumn, double qThreshold, double pgQThreshold, StringPool pool)
        {
            var groups = new ProteinGroupFilter(groupQColumn, hasPeptideLists: true);
            int window = Math.Max(2, Environment.ProcessorCount);
            var decoding = new Task<GroupRecordColumns>[groupCount];
            int started = 0;
            void StartNext()
            {
                int index = started++;
                decoding[index] = Task.Run(() => ParquetReadLimit.RowGroupAsync(
                    () => DecodeGroupRecordColumnsAsync(filePath, index, columnNames, qThreshold, pgQThreshold, pool)));
            }
            while (started < Math.Min(groupCount, window))
                StartNext();
            try
            {
                for (int i = 0; i < groupCount; i++)
                {
                    var decoded = await decoding[i];
                    decoding[i] = null;
                    if (started < groupCount)
                        StartNext();
                    for (int row = 0; row < decoded.Runs.Length; row++)
                    {
                        string run = decoded.Runs[row];
                        if (string.IsNullOrEmpty(run))
                            continue;
                        if ((decoded.QPass == null || decoded.QPass[row]) && (decoded.PgQPass == null || decoded.PgQPass[row]))
                            groups.Record(run, decoded.Proteins[row], decoded.Peptides[row], decoded.GroupQ == null ? double.NaN : decoded.GroupQ[row]);
                        else
                            groups.AddRun(run);
                    }
                }
            }
            finally
            {
                // Groups still decoding when the recording stopped early: their failures are observed here.
                foreach (var pending in decoding)
                    pending?.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            }
            return groups;
        }

        /// <summary>
        /// The protein groups <paramref name="filters"/> remove from the DIA-NN report at <paramref name="path"/>, read as
        /// the report reader reads it (its default columns and per-row cuts at the thresholds given), or null when no filter
        /// acts: what the protein coverage leaves out so that it shows the groups the data holds.
        /// </summary>
        internal static async Task<IReadOnlySet<string>> ExcludedGroupsAsync(string path, ProteinFilterValues filters, double qThreshold,
            double pgQThreshold)
        {
            if (filters.IsOff)
                return null;
            var mapping = ColumnMapping.CreateDiannDefault();
            int groupCount;
            List<string> names;
            using (Stream stream = File.OpenRead(path))
            {
                await using var reader = await ParquetReader.CreateAsync(stream);
                groupCount = reader.RowGroupCount;
                names = reader.Schema.GetDataFields().Select(f => f.Name).ToList();
            }
            string Present(string name) => names.Contains(name, StringComparer.Ordinal) ? name : null;
            if (Present(mapping.RawFileColumn) == null || Present(mapping.ProteinGroupColumn) == null || Present(mapping.PeptideColumn) == null)
                return null;
            string groupQColumn = ProteinGroupFilter.FindDiannQColumn(names);
            var groups = await RecordProteinGroupsAsync(path, groupCount,
                [mapping.RawFileColumn, mapping.ProteinGroupColumn, mapping.PeptideColumn,
                 qThreshold > 0 ? Present("Q.Value") : null, pgQThreshold > 0 ? Present("PG.Q.Value") : null, groupQColumn],
                groupQColumn, qThreshold, pgQThreshold, new StringPool());
            return groups.ExcludedGroups(filters);
        }

        // The columns of one row group the protein filters' recording reads.
        private sealed record GroupRecordColumns(string[] Runs, string[] Proteins, string[] Peptides, bool[] QPass, bool[] PgQPass,
            double[] GroupQ);

        // Row group index of the recording, decoded through a reader of its own, as DecodeRowGroupAsync does for the reading.
        private static async Task<GroupRecordColumns> DecodeGroupRecordColumnsAsync(string filePath, int index, string[] columnNames,
            double qThreshold, double pgQThreshold, StringPool pool)
        {
            using Stream stream = File.OpenRead(filePath);
            await using var reader = await ParquetReader.CreateAsync(stream);
            var fields = reader.Schema.GetDataFields();
            using var group = reader.OpenRowGroupReader(index);
            async Task<Array> Read(string name) =>
                name == null ? null : await ParquetColumnReader.ReadAsync(group, fields.First(f => f.Name.Equals(name, StringComparison.Ordinal)), pool);
            var runs = AsStrings(await Read(columnNames[0]));
            var proteins = AsStrings(await Read(columnNames[1]));
            var peptides = AsStrings(await Read(columnNames[2]));
            var q = await Read(columnNames[3]);
            var pgQ = await Read(columnNames[4]);
            var groupQ = await Read(columnNames[5]);
            return new GroupRecordColumns(runs, proteins, peptides,
                q != null ? PassFlags(q, qThreshold) : null,
                pgQ != null ? PassFlags(pgQ, pgQThreshold) : null,
                groupQ != null ? Numbers(groupQ) : null);
        }

        /// <summary>
        /// A numeric column as doubles: floats widened exactly (as the per-row cuts compare them), text read invariantly,
        /// and a null or unreadable value NaN.
        /// </summary>
        private static double[] Numbers(Array column)
        {
            var values = new double[column.Length];
            switch (column)
            {
                case float[] f:
                    for (int i = 0; i < f.Length; i++) values[i] = f[i];
                    break;
                case double[] d:
                    d.CopyTo(values, 0);
                    break;
                default:
                    for (int i = 0; i < values.Length; i++)
                    {
                        object value = column.GetValue(i);
                        try
                        {
                            values[i] = value == null ? double.NaN : Convert.ToDouble(value, CultureInfo.InvariantCulture);
                        }
                        catch (Exception ex) when (ex is FormatException or InvalidCastException or OverflowException)
                        {
                            values[i] = double.NaN;
                        }
                    }
                    break;
            }
            return values;
        }

        /// <summary>
        /// Reads a DIA-NN report with the protein filters <paramref name="options"/> record: the rows the per-row q-value
        /// cuts keep give each protein group's record (<see cref="ProteinGroupFilter"/>, the peptides being the mapping's
        /// sequence column, the report's stripped sequence), and every row of a group the filters remove is left out, so it
        /// adds no protein, peptide or signal to any count. With every filter off, and no record asked for
        /// (<paramref name="keepFilter"/>), the report is read as before the filters. When the options record the filters
        /// (off included), every run carries them (<see cref="ProteomicsData.FilterRecordPerFile"/>).
        /// </summary>
        private async Task<ProteomicsData> ReadParquetFileAsync(string filePath, ColumnMapping mapping, ImportOptions options,
            bool keepFilter)
        {
            var filters = ProteinFilterValues.From(options);
            var (qThreshold, pgQThreshold) = QCutoffs(options, QValueThreshold, ProteinQValueThreshold);
            _beforeReadForTest?.Invoke();
            if (!File.Exists(filePath))
                throw new FileNotFoundException("Parquet file not found", filePath);

            if (string.IsNullOrEmpty(mapping.RawFileColumn))
                throw new ArgumentException("Raw file column must be specified");
            if (string.IsNullOrEmpty(mapping.ProteinGroupColumn))
                throw new ArgumentException("Protein group column must be specified");
            if (string.IsNullOrEmpty(mapping.PeptideColumn))
                throw new ArgumentException("Peptide column must be specified");
            if (string.IsNullOrEmpty(mapping.TotalIonCurrentColumn))
                throw new ArgumentException("Total ion current column must be specified");

            var data = new ProteomicsData();
            ImportFilterRecord filterRecord = null;
            var rawFiles = new HashSet<string>();
            var peptides = new HashSet<string>();
            var proteinsByFile = new Dictionary<string, HashSet<string>>();
            var peptidesByFile = new Dictionary<string, HashSet<string>>();
            var ticByFile = new Dictionary<string, double>();
            var proteinQuantMatrix = new Dictionary<string, Dictionary<string, double>>();
            var peptideProteinGroups = new Dictionary<string, string[]>(StringComparer.Ordinal);
            // Per run, its own groups of the sequences the report identifies under two or more groups.
            var ownPeptideGroups = new Dictionary<string, Dictionary<string, string[]>>(StringComparer.Ordinal);
            long rowsFiltered = 0;

            using (Stream fileStream = File.OpenRead(filePath))
            {
                await using (var parquetReader = await ParquetReader.CreateAsync(fileStream))
                {
                    var dataFields = parquetReader.Schema.GetDataFields();

                    var rawFileField = dataFields.FirstOrDefault(f =>
                        f.Name.Equals(mapping.RawFileColumn, StringComparison.Ordinal));
                    var proteinField = dataFields.FirstOrDefault(f =>
                        f.Name.Equals(mapping.ProteinGroupColumn, StringComparison.Ordinal));
                    var peptideField = dataFields.FirstOrDefault(f =>
                        f.Name.Equals(mapping.PeptideColumn, StringComparison.Ordinal));
                    var ticField = dataFields.FirstOrDefault(f =>
                        f.Name.Equals(mapping.TotalIonCurrentColumn, StringComparison.Ordinal));
                    var genesField = dataFields.FirstOrDefault(f =>
                        f.Name.Equals("Genes", StringComparison.Ordinal));

                    // Confidence columns. DIA-NN emits per-precursor Q.Value and per-protein-group PG.Q.Value, but
                    // nothing here ever read them: every identification was accepted regardless of its FDR, so the
                    // per-cell protein counts included identifications no published SCP pipeline would keep, and
                    // were therefore not comparable to numbers reported elsewhere. Filtering is applied only when
                    // the columns exist, so gene-matrix and older inputs are unaffected.
                    var qValueField = dataFields.FirstOrDefault(f =>
                        f.Name.Equals("Q.Value", StringComparison.Ordinal));
                    var pgQValueField = dataFields.FirstOrDefault(f =>
                        f.Name.Equals("PG.Q.Value", StringComparison.Ordinal));

                    if (rawFileField == null)
                        throw new InvalidOperationException($"Column '{mapping.RawFileColumn}' not found");
                    if (proteinField == null)
                        throw new InvalidOperationException($"Column '{mapping.ProteinGroupColumn}' not found");
                    if (peptideField == null)
                        throw new InvalidOperationException($"Column '{mapping.PeptideColumn}' not found");
                    if (ticField == null)
                        throw new InvalidOperationException($"Column '{mapping.TotalIonCurrentColumn}' not found");

                    data.IdentificationFilter = DescribeQValueFilter(
                        qValueField != null && qThreshold > 0 ? qThreshold : null,
                        pgQValueField != null && pgQThreshold > 0 ? pgQThreshold : null);

                    var stringPool = new StringPool();   // one string per distinct text value in this file
                    string[] columnNames =
                    [
                        rawFileField.Name, proteinField.Name, peptideField.Name, ticField.Name, genesField?.Name,
                        qValueField != null && qThreshold > 0 ? qValueField.Name : null,
                        pgQValueField != null && pgQThreshold > 0 ? pgQValueField.Name : null,
                    ];

                    // The protein filters: a first reading of the rows the cuts keep records each group; the groups the
                    // filters remove are then left out of the reading below. With every filter off none of this runs.
                    IReadOnlySet<string> excluded = null;
                    string groupQColumn = ProteinGroupFilter.FindDiannQColumn(dataFields.Select(f => f.Name));
                    if (ProteinFilterValues.IsRecordedIn(options))
                        filterRecord = new ImportFilterRecord(Path.GetFileName(filePath), SearchEngines.DiaNn, filters, groupQColumn,
                            HasPeptideLists: true, HasFragmentCounts: false);
                    if (keepFilter || !filters.IsOff)
                    {
                        var groups = await RecordProteinGroupsAsync(filePath, parquetReader.RowGroupCount,
                            [columnNames[0], columnNames[1], columnNames[2], columnNames[5], columnNames[6], groupQColumn],
                            groupQColumn, qThreshold, pgQThreshold, stringPool);
                        excluded = groups.ExcludedGroups(filters);
                        if (keepFilter)
                            data.ProteinFilter = groups;
                    }

                    // Row groups are decoded ahead, as many at a time as there are processors, and gathered strictly in
                    // order below; a decoded group waits for its turn, so at most a window of them is held at once. Every
                    // decode, of this report and of every other read at the same time, also waits for a slot of the one
                    // shared limit (ParquetReadLimit), so many reports do not multiply the readers open.
                    int groupCount = parquetReader.RowGroupCount;
                    int window = Math.Max(2, Environment.ProcessorCount);
                    var decoding = new Task<DecodedRowGroup>[groupCount];
                    int started = 0;
                    void StartNext()
                    {
                        int index = started++;
                        decoding[index] = Task.Run(() => ParquetReadLimit.RowGroupAsync(
                            () => DecodeRowGroupAsync(filePath, index, columnNames, qThreshold, pgQThreshold, stringPool)));
                    }
                    while (started < Math.Min(groupCount, window))
                        StartNext();

                    try
                    {
                    for (int i = 0; i < groupCount; i++)
                    {
                        var decoded = await decoding[i];
                        decoding[i] = null;
                        if (started < groupCount)
                            StartNext();
                        {
                            // Columns as typed arrays, converted once per row group when it was decoded; the loop body
                            // keeps the original order of every insertion and sum.
                            var rawFileData = decoded.RawFiles;
                            var proteinData = decoded.Proteins;
                            var peptideData = decoded.Peptides;
                            var genesStrings = decoded.Genes;
                            double[] ticValues = decoded.Quantities;
                            bool[] ticParsed = decoded.QuantityParsed;
                            bool[] qPass = decoded.QPass;
                            bool[] pgQPass = decoded.PgQPass;

                            string lastRawFile = null;
                            HashSet<string> fileProteins = null, filePeptides = null;
                            // The current run's TIC, added to here row by row and written back when the run changes: the
                            // same additions in the same order as adding to the dictionary on every row.
                            double lastRunTic = 0;

                            for (int row = 0; row < rawFileData.Length; row++)
                            {
                                // Identifications above the FDR thresholds are dropped before anything counts them. A
                                // null q-value is treated as failing: an identification with no confidence attached
                                // should not silently enter the analysis as though it had passed.
                                bool passes = (qPass == null || qPass[row]) && (pgQPass == null || pgQPass[row]);
                                if (!passes)
                                    rowsFiltered++;

                                var rawFile = rawFileData[row];
                                if (string.IsNullOrEmpty(rawFile))
                                    continue;

                                // Reports are written run by run, so the per-run containers are looked up only when
                                // the run changes. The run is registered there, from any of its rows, passing or not
                                // (its first row always changes the run): a run with no passing identification (an
                                // empty well, a failed injection) is still a run of the report, with no protein, no
                                // peptide and no signal, and it must stay visible in QC and count among the blanks when
                                // its condition is a negative control.
                                if (!string.Equals(rawFile, lastRawFile, StringComparison.Ordinal))
                                {
                                    if (lastRawFile != null)
                                        ticByFile[lastRawFile] = lastRunTic;
                                    rawFiles.Add(rawFile);
                                    if (!proteinsByFile.TryGetValue(rawFile, out fileProteins))
                                        proteinsByFile[rawFile] = fileProteins = new HashSet<string>();
                                    if (!peptidesByFile.TryGetValue(rawFile, out filePeptides))
                                        peptidesByFile[rawFile] = filePeptides = new HashSet<string>();
                                    ticByFile.TryAdd(rawFile, 0);
                                    lastRunTic = ticByFile[rawFile];
                                    lastRawFile = rawFile;
                                }

                                if (!passes)
                                    continue;

                                var protein = proteinData[row];
                                // A row of a protein group the filters remove adds nothing: no protein, peptide or signal.
                                if (excluded != null && !string.IsNullOrEmpty(protein) && excluded.Contains(protein))
                                    continue;
                                var peptide = peptideData[row];
                                var genes = genesStrings?[row];

                                if (!string.IsNullOrEmpty(protein))
                                {
                                    fileProteins.Add(protein);

                                    // Store protein-to-gene mapping
                                    if (!string.IsNullOrEmpty(genes))
                                        data.ProteinToGeneMap.TryAdd(protein, genes);

                                    if (!proteinQuantMatrix.TryGetValue(protein, out var proteinRow))
                                        proteinQuantMatrix[protein] = proteinRow = new Dictionary<string, double>();

                                    if (ticParsed[row])
                                        System.Runtime.InteropServices.CollectionsMarshal
                                            .GetValueRefOrAddDefault(proteinRow, rawFile, out _) += ticValues[row];
                                }

                                if (!string.IsNullOrEmpty(peptide))
                                {
                                    peptides.Add(peptide);
                                    bool newInRun = filePeptides.Add(peptide);

                                    if (!string.IsNullOrEmpty(protein))
                                    {
                                        ref var groups = ref System.Runtime.InteropServices.CollectionsMarshal
                                            .GetValueRefOrAddDefault(peptideProteinGroups, peptide, out bool seen);
                                        if (!seen)
                                            groups = new[] { protein };
                                        else if (Array.IndexOf(groups, protein) < 0)
                                        {
                                            // A second group: the runs that had the sequence so far had it under the
                                            // first one only (this run too, when it had it before this row).
                                            if (groups.Length == 1)
                                                foreach (var (run, seenInRun) in peptidesByFile)
                                                    if (ReferenceEquals(seenInRun, filePeptides) ? !newInRun : seenInRun.Contains(peptide))
                                                        RunPeptideGroups.AddOwn(ownPeptideGroups, run, peptide, groups[0]);
                                            groups = [.. groups, protein];
                                        }
                                        if (groups.Length > 1)
                                            RunPeptideGroups.AddOwn(ownPeptideGroups, rawFile, peptide, protein);
                                    }
                                }

                                if (ticParsed[row])
                                {
                                    lastRunTic += ticValues[row];
                                }
                            }
                            if (lastRawFile != null)
                                ticByFile[lastRawFile] = lastRunTic;
                        }
                    }
                    }
                    finally
                    {
                        // Groups still decoding when the gathering stopped early: their failures are observed here.
                        foreach (var pending in decoding)
                            pending?.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                    }
                }
            }
            Interlocked.Add(ref _rowsFilteredByQValue, rowsFiltered);

            data.TotalRawFiles = rawFiles.Count;
            // Every non-empty protein group of a passing row has its row in the quant matrix, so this is their count.
            data.TotalProteinGroups = proteinQuantMatrix.Count;
            data.AllPeptideSequences = peptides;
            data.TotalPeptides = peptides.Count;
            data.RawFileNames = rawFiles.OrderBy(rf => rf).ToList();
            data.ProteinQuantMatrix = proteinQuantMatrix;

            var reportGroups = new RunPeptideGroups(peptideProteinGroups);
            foreach (var rawFile in rawFiles)
            {
                data.ProteinCountPerFile[rawFile] = proteinsByFile[rawFile].Count;
                data.PeptideCountPerFile[rawFile] = peptidesByFile[rawFile].Count;
                data.ProteinsPerFile[rawFile] = proteinsByFile[rawFile].ToArray();
                data.PeptidesPerFile[rawFile] = peptidesByFile[rawFile].ToArray();
                data.TotalIonCurrentPerFile[rawFile] = ticByFile[rawFile];
                data.PeptideProteinGroupsPerFile[rawFile] = ownPeptideGroups.TryGetValue(rawFile, out var own)
                    ? new RunPeptideGroups(peptideProteinGroups, own)
                    : reportGroups;
                if (filterRecord != null)
                    data.FilterRecordPerFile[rawFile] = filterRecord;
            }

            return data;
        }

        // ==================== DATABASE OPERATIONS ====================

        /// <summary>
        /// Inserts a parquet import record and returns the new import_id
        /// </summary>
        public async Task<int> InsertParquetImportAsync(ParquetImportInfo importInfo)
        {
            return await WithConnectionAsync(async connection =>
            {
                await ProjectDatabaseService.EnsureImportRecordColumnsAsync(connection);
                return await InsertParquetImportRowAsync(connection, null, importInfo);
            });
        }

        /// <summary>
        /// Inserts an import record on <paramref name="connection"/>, in <paramref name="transaction"/> if one is open; the
        /// record's engine columns must exist (<see cref="ProjectDatabaseService.EnsureImportRecordColumnsAsync"/>).
        /// </summary>
        private static async Task<int> InsertParquetImportRowAsync(SqliteConnection connection, SqliteTransaction transaction,
            ParquetImportInfo importInfo)
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "SELECT dflt_value FROM pragma_table_info('parquet_imports') WHERE name = 'row_count'";
            object? rowCountDefault = await command.ExecuteScalarAsync();
            bool hasRowCountDefault = rowCountDefault != null && rowCountDefault != DBNull.Value;
            string rowCountColumn = hasRowCountDefault ? "" : ", row_count";
            string rowCountValue = hasRowCountDefault ? "" : ", 0";
            // Older projects declare row_count NOT NULL without a default. Write 0 only there; newer projects use the default.
            command.CommandText = $@"
                INSERT INTO parquet_imports
                (plate_id, file_name, file_hash, import_timestamp{rowCountColumn}, protein_count, cell_count, column_mapping,
                 engine, engine_version, import_options)
                VALUES
                (@plateId, @fileName, @fileHash, @timestamp{rowCountValue}, @proteinCount, @cellCount, @mapping,
                 @engine, @engineVersion, @importOptions);
                SELECT last_insert_rowid();";
            command.Parameters.AddWithValue("@plateId", importInfo.PlateId);
            command.Parameters.AddWithValue("@fileName", importInfo.FileName);
            command.Parameters.AddWithValue("@fileHash", importInfo.FileHash);
            command.Parameters.AddWithValue("@timestamp", importInfo.ImportTimestamp.ToString("o"));
            command.Parameters.AddWithValue("@proteinCount", importInfo.ProteinCount);
            command.Parameters.AddWithValue("@cellCount", importInfo.CellCount);
            command.Parameters.AddWithValue("@mapping", importInfo.ColumnMappingJson);
            command.Parameters.AddWithValue("@engine", importInfo.Engine);
            command.Parameters.AddWithValue("@engineVersion", (object?)importInfo.EngineVersion ?? DBNull.Value);
            command.Parameters.AddWithValue("@importOptions", (object?)importInfo.ImportOptionsJson ?? DBNull.Value);
            return Convert.ToInt32(await command.ExecuteScalarAsync());
        }

        /// <summary>
        /// Bulk inserts raw file records associated with an import
        /// Returns the raw files with their assigned raw_file_id values
        /// </summary>
        public async Task<List<RawFileInfo>> InsertRawFilesAsync(int importId, List<RawFileInfo> rawFiles)
        {
            return await WithConnectionAsync(async connection =>
            {
                using (var transaction = connection.BeginTransaction())
                {
                    try
                    {
                        var insertedFiles = await InsertRawFileRowsAsync(connection, transaction, importId, rawFiles);
                        await transaction.CommitAsync();
                        return insertedFiles;
                    }
                    catch
                    {
                        await transaction.RollbackAsync();
                        throw;
                    }
                }
            });
        }

        /// <summary>Inserts the runs of an import on <paramref name="connection"/>, in <paramref name="transaction"/>.</summary>
        private static async Task<List<RawFileInfo>> InsertRawFileRowsAsync(SqliteConnection connection, SqliteTransaction transaction,
            int importId, List<RawFileInfo> rawFiles)
        {
            var insertedFiles = new List<RawFileInfo>();
            foreach (var rawFile in rawFiles)
            {
                using (var command = connection.CreateCommand())
                {
                    command.Transaction = transaction;
                    command.CommandText = @"
                        INSERT INTO raw_files
                        (import_id, raw_file_name, biological_condition, plate_id, protein_count, peptide_count, total_ion_current)
                        VALUES
                        (@importId, @rawFileName, @condition, @plateId, @proteinCount, @peptideCount, @tic);
                        SELECT last_insert_rowid();";

                    command.Parameters.AddWithValue("@importId", importId);
                    command.Parameters.AddWithValue("@rawFileName", rawFile.RawFileName);
                    command.Parameters.AddWithValue("@condition", rawFile.BiologicalCondition ?? (object)DBNull.Value);
                    command.Parameters.AddWithValue("@plateId", rawFile.PlateId.HasValue ? rawFile.PlateId.Value : DBNull.Value);
                    command.Parameters.AddWithValue("@proteinCount", rawFile.ProteinCount);
                    command.Parameters.AddWithValue("@peptideCount", rawFile.PeptideCount);
                    command.Parameters.AddWithValue("@tic", rawFile.TotalIonCurrent);

                    var result = await command.ExecuteScalarAsync();
                    rawFile.RawFileId = result != null && int.TryParse(result.ToString(), out int parsedId) ? parsedId : 0;
                    insertedFiles.Add(rawFile);
                }
            }
            return insertedFiles;
        }

        /// <summary>
        /// Writes an import in one transaction: a DIA-NN report's, or an Orion result's when <paramref name="importInfo"/>
        /// names Orion as its engine (see <see cref="ReadImportFileAsync"/>). The import it replaces, if any, goes first, so that runs
        /// which keep their names do not clash with its runs (run names are unique in nearly every project); then the
        /// import record, its runs and their protein quantities, read from <paramref name="parquetPath"/>, are written,
        /// and <paramref name="beforeCommit"/> runs last (the importer puts the new file in place there). If any of it
        /// fails, nothing is committed and the project keeps the replaced import as it was. When the transaction begins,
        /// the replaced import must still be in the project and no other import may name the new import's file; else
        /// nothing is written and <see cref="ImportPickOutdatedException"/> is thrown before <paramref name="beforeCommit"/>
        /// could put the file in place. The runs given must be exactly the report's runs, each once: their quantities
        /// are read from this report by run name, so a run list taken from another report is refused with
        /// <see cref="InvalidDataException"/> before anything is written. Returns the new import's id.
        /// </summary>
        /// <remarks>
        /// The whole write (reading the report, building the rows, every insert) runs on the thread pool, so the caller's
        /// thread, the screen's when a dialog calls it, stays free; <paramref name="beforeCommit"/> runs back on the
        /// caller's context, as it always has, and <paramref name="progress"/> reports through its own.
        /// </remarks>
        public Task<int> WriteImportAsync(ParquetImportInfo importInfo, List<RawFileInfo> rawFiles, string parquetPath,
            int? replacedImportId, Func<Task> beforeCommit = null, IProgress<string> progress = null)
        {
            var caller = SynchronizationContext.Current;
            Func<Task> commitOnCaller = beforeCommit == null ? null : () => OnContextAsync(caller, beforeCommit);
            var importRuns = SnapshotImportRuns(rawFiles);
            return Task.Run(() => WriteImportCoreAsync(importInfo, importRuns, parquetPath, replacedImportId, commitOnCaller, progress));
        }

        /// <summary>Runs <paramref name="action"/> on <paramref name="context"/> (inline without one) and completes when it has.</summary>
        private static Task OnContextAsync(SynchronizationContext context, Func<Task> action)
        {
            if (context == null)
                return action();
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            context.Post(async _ =>
            {
                try
                {
                    await action();
                    done.SetResult();
                }
                catch (Exception ex)
                {
                    done.SetException(ex);
                }
            }, null);
            return done.Task;
        }

        // Lets a test see where the quantity rows of an import are written, just before they are.
        private static Action _beforeQuantityRowsForTest;

        /// <summary>
        /// The file of an import, read as its engine reads it: a DIA-NN report through the DIA-NN reader, an Orion result
        /// through <see cref="OrionResultReader"/> with the import's options. A DIA-NN import's record gets the q-value
        /// cutoffs it is read with, so that every reopen reads it with the same. An Orion import's record gets the Orion
        /// version the file records and, when it holds no options, the defaults: Orion's protein-group quantity, the
        /// reader's q settings, Parallax's identifications kept, and the search's own q limit.
        /// </summary>
        private async Task<ProteomicsData> ReadImportFileAsync(ParquetImportInfo importInfo, string path, IProgress<string> progress)
        {
            if (importInfo.Engine != SearchEngines.Orion)
            {
                progress?.Report("Loading parquet file...");
                var options = ImportOptions.FromJson(importInfo.ImportOptionsJson) ?? new ImportOptions();
                var (precursorQ, proteinQ) = QCutoffs(options, QValueThreshold, ProteinQValueThreshold);
                options = options with { PrecursorQ = precursorQ, ProteinQ = proteinQ };
                importInfo.ImportOptionsJson = options.ToJson();
                return await ParquetReadLimit.ReportAsync(() =>
                    ReadParquetFileAsync(path, ColumnMapping.CreateDiannDefault(), options, keepFilter: false));
            }
            progress?.Report("Reading the Orion result...");
            var description = await Task.Run(() => OrionResultReader.Describe(path));
            importInfo.EngineVersion ??= description.OrionVersion;
            importInfo.ImportOptionsJson ??= new ImportOptions
            {
                ProteinQuantity = ImportOptions.ProteinGroupQuantity,
                PrecursorQ = QValueThreshold,
                ProteinQ = ProteinQValueThreshold,
                SearchQLimit = description.IdentificationQ,
            }.ToJson();
            return await OrionResultReader.ReadAsync(path, ImportOptions.FromJson(importInfo.ImportOptionsJson));
        }

        private async Task<int> WriteImportCoreAsync(ParquetImportInfo importInfo, List<RawFileInfo> rawFiles, string parquetPath,
            int? replacedImportId, Func<Task> beforeCommit, IProgress<string> progress)
        {
            var data = await ReadImportFileAsync(importInfo, parquetPath, progress);
            CheckRunsAreTheReports(rawFiles, data, parquetPath);
            // The import stores what its own read counts, with the protein filters its record holds: each run's protein
            // groups, peptides and signal, and the file's protein groups, whatever the caller counted before.
            foreach (var run in rawFiles)
            {
                run.ProteinCount = data.ProteinCountPerFile.GetValueOrDefault(run.RawFileName);
                run.PeptideCount = data.PeptideCountPerFile.GetValueOrDefault(run.RawFileName);
                run.TotalIonCurrent = data.TotalIonCurrentPerFile.GetValueOrDefault(run.RawFileName);
            }
            importInfo.ProteinCount = data.TotalProteinGroups;

            return await WithConnectionAsync(async connection =>
            {
                await ProjectDatabaseService.EnsureImportRecordColumnsAsync(connection);
                using (var transaction = connection.BeginTransaction())
                {
                    try
                    {
                        // What the user confirmed at the pick must still hold: another window may have replaced or
                        // removed the import to replace, or imported a file of this name, since. The transaction holds
                        // the write lock from its start, so what is checked here is what the rest of the write sees.
                        // Import ids are never reused (AUTOINCREMENT): an id that is gone stays gone.
                        if (replacedImportId.HasValue && !await ImportExistsAsync(connection, transaction, replacedImportId.Value))
                            throw new ImportPickOutdatedException(
                                "The import this file was to replace is no longer in the project: it was replaced or " +
                                "removed, in another window, after this file was picked.");
                        if (await AnotherImportNamesFileAsync(connection, transaction, importInfo.FileName, replacedImportId))
                            throw new ImportPickOutdatedException(
                                $"Another import in the project names the file '{importInfo.FileName}' (another window " +
                                "may have imported it after this file was picked).");

                        if (replacedImportId.HasValue)
                        {
                            progress?.Report("Removing the earlier import...");
                            await DeleteImportRowsAsync(connection, transaction, replacedImportId.Value);
                        }

                        progress?.Report("Creating import record...");
                        int importId = await InsertParquetImportRowAsync(connection, transaction, importInfo);

                        progress?.Report("Saving raw file information...");
                        var insertedRawFiles = await InsertRawFileRowsAsync(connection, transaction, importId, rawFiles);

                        progress?.Report("Storing protein quantification records...");
                        _beforeQuantityRowsForTest?.Invoke();
                        await InsertProteinQuantRowsAsync(connection, transaction,
                            QuantityRows(data, insertedRawFiles, preserveReportRunOrder: true));

                        if (beforeCommit != null)
                            await beforeCommit();
                        await transaction.CommitAsync();
                        return importId;
                    }
                    catch
                    {
                        // Closing the connection rolls back whatever a failed rollback leaves; the first error is the one to report.
                        try { await transaction.RollbackAsync(); } catch { }
                        throw;
                    }
                }
            });
        }

        /// <summary>
        /// Throws <see cref="InvalidDataException"/> unless <paramref name="rawFiles"/> are exactly the runs of the parsed
        /// report <paramref name="data"/>, each once.
        /// </summary>
        private static void CheckRunsAreTheReports(List<RawFileInfo> rawFiles, ProteomicsData data, string parquetPath)
        {
            var reportRuns = new HashSet<string>(data.RawFileNames, StringComparer.Ordinal);
            var submitted = rawFiles.Select(rf => rf.RawFileName).ToList();
            var submittedSet = new HashSet<string>(submitted, StringComparer.Ordinal);
            var notInReport = submitted.Where(run => !reportRuns.Contains(run)).ToList();
            var notSubmitted = data.RawFileNames.Where(run => !submittedSet.Contains(run)).ToList();
            if (notInReport.Count == 0 && notSubmitted.Count == 0 && submitted.Count == submittedSet.Count)
                return;
            string first(List<string> runs) => runs.Count == 0 ? "" : $" (first: '{runs[0]}')";
            throw new InvalidDataException(
                $"The runs to import do not match the report {Path.GetFileName(parquetPath)}: " +
                $"{notInReport.Count} are not in it{first(notInReport)}, {notSubmitted.Count} of its runs are missing" +
                $"{first(notSubmitted)}, {submitted.Count - submittedSet.Count} are listed twice. Nothing was written.");
        }

        /// <summary>
        /// Writes an Excel gene-matrix import in one transaction: the plate it makes when <paramref name="newPlate"/> is
        /// given (otherwise the runs go to the plate of <paramref name="importInfo"/>), the import record, its runs and
        /// their quantities from <paramref name="data"/>. No other import may name the import's file. If any of it fails,
        /// nothing is committed: no plate, import record, run or quantity of it is left, and no other import is touched.
        /// Returns the new import's id.
        /// </summary>
        /// <remarks>The write runs on the thread pool, so the caller's thread stays free.</remarks>
        public Task<int> WriteGeneMatrixImportAsync(ParquetImportInfo importInfo, List<RawFileInfo> rawFiles,
            ProteomicsData data, PlateInfo? newPlate)
        {
            var importRuns = SnapshotImportRuns(rawFiles);
            return Task.Run(() => WriteGeneMatrixImportCoreAsync(importInfo, importRuns, data, newPlate));
        }

        // The Excel importer calls this from its worker after copying the workbook and snapshotting its run rows.
        internal async Task<int> WriteGeneMatrixImportCoreAsync(ParquetImportInfo importInfo, List<RawFileInfo> rawFiles,
            ProteomicsData data, PlateInfo? newPlate)
        {
            return await WithConnectionAsync(async connection =>
            {
                await ProjectDatabaseService.EnsureImportRecordColumnsAsync(connection);
                using (var transaction = connection.BeginTransaction())
                {
                    try
                    {
                        if (await AnotherImportNamesFileAsync(connection, transaction, importInfo.FileName, null))
                            throw new InvalidOperationException(
                                $"Another import in the project names the file '{importInfo.FileName}'.");
                        await RefuseRunsAlreadyInProjectAsync(connection, transaction, rawFiles);

                        if (newPlate != null)
                            importInfo.PlateId = await PlateService.InsertPlateRowAsync(connection, transaction, newPlate);
                        foreach (var rawFile in rawFiles)
                            rawFile.PlateId = importInfo.PlateId;

                        int importId = await InsertParquetImportRowAsync(connection, transaction, importInfo);
                        var insertedRawFiles = await InsertRawFileRowsAsync(connection, transaction, importId, rawFiles);
                        _beforeQuantityRowsForTest?.Invoke();
                        await InsertProteinQuantRowsAsync(connection, transaction, QuantityRows(data, insertedRawFiles));

                        await transaction.CommitAsync();
                        return importId;
                    }
                    catch
                    {
                        // Closing the connection rolls back whatever a failed rollback leaves; the first error is the one to report.
                        try { await transaction.RollbackAsync(); } catch { }
                        throw;
                    }
                }
            });
        }

        /// <summary>
        /// What the user is told when <paramref name="runs"/> of a file are in the project already: how many, the first of
        /// them, the import the first one is in, and what to do.
        /// </summary>
        public static string RunsAlreadyInProjectMessage(IReadOnlyList<string> runs, string? import, int shown = 1) =>
            $"{runs.Count} run(s) in this file are already in this project (e.g. {string.Join(", ", runs.Take(shown))}" +
            $"{(import == null ? "" : $", in {import}")}). Delete that import first: {DeleteImportPlace}.";

        /// <summary>
        /// Throws, naming them, when runs to be written are registered in the project: the database allows a run once, and its
        /// own message about it names neither the run nor what to do.
        /// </summary>
        private static async Task RefuseRunsAlreadyInProjectAsync(SqliteConnection connection, SqliteTransaction transaction,
            IEnumerable<RawFileInfo> rawFiles)
        {
            var importOfRun = new Dictionary<string, string>(StringComparer.Ordinal);
            using (var command = connection.CreateCommand())
            {
                command.Transaction = transaction;
                command.CommandText = @"SELECT rf.raw_file_name, pi.file_name FROM raw_files rf
                                        JOIN parquet_imports pi ON pi.import_id = rf.import_id";
                using var reader = await command.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                    importOfRun[reader.GetString(0)] = reader.GetString(1);
            }
            var taken = rawFiles.Select(run => run.RawFileName).Where(importOfRun.ContainsKey).ToList();
            if (taken.Count > 0)
                throw new InvalidOperationException(RunsAlreadyInProjectMessage(taken, importOfRun[taken[0]], shown: 10));
        }

        /// <summary>
        /// The imports that deleting <paramref name="condition"/> leaves without a run: every run of such an import has
        /// that condition. The one query the delete and its preview of what it removes share.
        /// </summary>
        private static async Task<List<int>> OrphanImportIdsAsync(SqliteConnection connection, SqliteTransaction transaction, string condition)
        {
            var ids = new List<int>();
            using var cmd = connection.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandText = @"
                SELECT import_id FROM (
                    SELECT import_id,
                           SUM(CASE WHEN biological_condition = @condition THEN 1 ELSE 0 END) AS doomed,
                           COUNT(*) AS total
                    FROM raw_files
                    GROUP BY import_id
                ) WHERE doomed = total AND doomed > 0";
            cmd.Parameters.AddWithValue("@condition", condition);
            using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
                ids.Add(reader.GetInt32(0));
            return ids;
        }

        /// <summary>
        /// Gets all raw files, optionally filtered by plate or condition
        /// </summary>
        public async Task<List<RawFileInfo>> GetRawFilesAsync(int? plateId = null, string biologicalCondition = null)
        {
            var whereClauses = new List<string>();
            if (plateId.HasValue)
                whereClauses.Add("rf.plate_id = @plateId");
            if (!string.IsNullOrEmpty(biologicalCondition))
                whereClauses.Add("rf.biological_condition = @condition");

            var whereClause = whereClauses.Count > 0 ? "WHERE " + string.Join(" AND ", whereClauses) : "";

            return await QueryAsync($@"
                SELECT rf.raw_file_id, rf.import_id, rf.raw_file_name, 
                       rf.biological_condition, rf.plate_id, p.plate_name,
                       rf.protein_count, rf.peptide_count, rf.total_ion_current
                FROM raw_files rf
                LEFT JOIN plates p ON rf.plate_id = p.plate_id
                {whereClause}
                ORDER BY rf.raw_file_name",
                reader => new RawFileInfo
                {
                    RawFileId = reader.GetInt32(0),
                    ImportId = reader.GetInt32(1),
                    RawFileName = reader.GetString(2),
                    BiologicalCondition = reader.IsDBNull(3) ? "" : reader.GetString(3),
                    PlateId = reader.IsDBNull(4) ? null : reader.GetInt32(4),
                    PlateName = reader.IsDBNull(5) ? "" : reader.GetString(5),
                    ProteinCount = reader.IsDBNull(6) ? 0 : reader.GetInt32(6),
                    PeptideCount = reader.IsDBNull(7) ? 0 : reader.GetInt32(7),
                    TotalIonCurrent = reader.IsDBNull(8) ? 0.0 : reader.GetDouble(8)
                },
                cmd =>
                {
                    if (plateId.HasValue)
                        cmd.Parameters.AddWithValue("@plateId", plateId.Value);
                    if (!string.IsNullOrEmpty(biologicalCondition))
                        cmd.Parameters.AddWithValue("@condition", biologicalCondition);
                });
        }

        /// <summary>
        /// Gets all distinct biological conditions from the database
        /// </summary>
        public async Task<List<string>> GetBiologicalConditionsAsync()
        {
            return await QueryAsync(@"
                SELECT DISTINCT biological_condition 
                FROM raw_files 
                WHERE biological_condition IS NOT NULL 
                  AND biological_condition != ''
                ORDER BY biological_condition",
                reader => reader.GetString(0));
        }

        /// <summary>
        /// The imports registered under <paramref name="fileName"/>, oldest first, each with the name it recorded. Names are
        /// compared as Windows compares files, whatever their case: "Report.parquet" and "report.parquet" are one file in
        /// the imports folder, so they are one name here too. Every search for an import by its file name goes through this.
        /// </summary>
        private static async Task<List<(int ImportId, string FileName)>> ImportsNamedAsync(SqliteConnection connection,
            SqliteTransaction transaction, string fileName)
        {
            var named = new List<(int, string)>();
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "SELECT import_id, file_name FROM parquet_imports ORDER BY import_id";
            using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                string name = reader.GetString(1);
                if (string.Equals(name, fileName, StringComparison.OrdinalIgnoreCase))
                    named.Add((reader.GetInt32(0), name));
            }
            return named;
        }

        /// <summary>The name an import of this file name recorded (it may differ by case), or null when the project has none.</summary>
        public Task<string> GetImportedFileNameAsync(string fileName) => WithConnectionAsync(async connection =>
            (await ImportsNamedAsync(connection, null, fileName)).Select(import => import.FileName).FirstOrDefault());

        /// <summary>
        /// Returns the file name a previous import registered for this content hash, or null when the
        /// content is not in the project yet. Content is the only stable identity for an import: the
        /// display name can differ between the file the user picks and the row that was written, so a
        /// name-only check lets the same report in twice.
        /// </summary>
        public async Task<string> GetImportedFileNameByHashAsync(string fileHash)
        {
            return await GetImportedFileNameByHashAsync(fileHash, exceptImportId: null);
        }

        /// <summary>
        /// As <see cref="GetImportedFileNameByHashAsync(string)"/>, leaving out the import <paramref name="exceptImportId"/>
        /// (the one an importer is about to replace with the same content).
        /// </summary>
        public async Task<string> GetImportedFileNameByHashAsync(string fileHash, int? exceptImportId)
        {
            if (string.IsNullOrEmpty(fileHash))
                return null;

            return await ExecuteScalarAsync<string>(
                "SELECT file_name FROM parquet_imports WHERE file_hash = @fileHash AND import_id != @except LIMIT 1",
                cmd =>
                {
                    cmd.Parameters.AddWithValue("@fileHash", fileHash);
                    cmd.Parameters.AddWithValue("@except", exceptImportId ?? -1);
                });
        }

        /// <summary>
        /// The id of the import of this content, or, when no import has this hash, of an import of this file name
        /// (rows written before hashes were recorded). Null when neither is in the project. The same order as the
        /// importer's own check, so the import found is the one the user was asked about.
        /// </summary>
        public async Task<int?> FindImportIdAsync(string fileHash, string fileName)
        {
            if (!string.IsNullOrEmpty(fileHash))
            {
                var byHash = await QueryAsync(
                    "SELECT import_id FROM parquet_imports WHERE file_hash = @fileHash LIMIT 1",
                    reader => reader.GetInt32(0),
                    cmd => cmd.Parameters.AddWithValue("@fileHash", fileHash));
                if (byHash.Count > 0)
                    return byHash[0];
            }
            if (string.IsNullOrEmpty(fileName))
                return null;
            var byName = await WithConnectionAsync(connection => ImportsNamedAsync(connection, null, fileName));
            return byName.Count > 0 ? byName[0].ImportId : null;
        }

        /// <summary>The run names one import registered in raw_files.</summary>
        public async Task<HashSet<string>> GetRawFileNamesOfImportAsync(int importId)
        {
            var list = await QueryAsync(
                "SELECT raw_file_name FROM raw_files WHERE import_id = @importId",
                reader => reader.GetString(0),
                cmd => cmd.Parameters.AddWithValue("@importId", importId));
            return new HashSet<string>(list, StringComparer.Ordinal);
        }

        /// <summary>
        /// Every run name currently registered in raw_files. The table has no uniqueness constraint on
        /// raw_file_name, so an importer has to check for a clash before it writes.
        /// </summary>
        public async Task<HashSet<string>> GetAllRawFileNamesAsync()
        {
            var list = await QueryAsync(
                "SELECT raw_file_name FROM raw_files",
                reader => reader.GetString(0));

            return new HashSet<string>(list, StringComparer.Ordinal);
        }

        /// <summary>Every run name registered in raw_files by imports other than <paramref name="exceptImportId"/>.</summary>
        public async Task<HashSet<string>> GetAllRawFileNamesAsync(int exceptImportId)
        {
            var list = await QueryAsync(
                "SELECT raw_file_name FROM raw_files WHERE import_id != @importId",
                reader => reader.GetString(0),
                cmd => cmd.Parameters.AddWithValue("@importId", exceptImportId));

            return new HashSet<string>(list, StringComparer.Ordinal);
        }

        /// <summary>The import that registered <paramref name="run"/>, by its file name; null when none did.</summary>
        public Task<string> GetImportOfRunAsync(string run) => ExecuteScalarAsync<string>(
            "SELECT i.file_name FROM raw_files rf JOIN parquet_imports i ON i.import_id = rf.import_id WHERE rf.raw_file_name = @run LIMIT 1",
            cmd => cmd.Parameters.AddWithValue("@run", run));

        /// <summary>What the import holds in the project (<see cref="ImportContents"/>), or null when the project has no such import.</summary>
        public Task<ImportContents> GetImportContentsAsync(int importId) => WithConnectionAsync(async connection =>
        {
            const string Runs = "(SELECT raw_file_id FROM raw_files WHERE import_id = @importId)";
            async Task<object> Scalar(string sql)
            {
                using var command = connection.CreateCommand();
                command.CommandText = sql;
                command.Parameters.AddWithValue("@importId", importId);
                return await command.ExecuteScalarAsync();
            }
            async Task<int> Count(string table) => await TableExistsAsync(connection, null, table)
                ? Convert.ToInt32(await Scalar($"SELECT COUNT(*) FROM {table} WHERE raw_file_id IN {Runs}"))
                : 0;

            if (await Scalar("SELECT file_name FROM parquet_imports WHERE import_id = @importId") is not string file)
                return null;
            var emptied = new List<string>();
            using (var command = connection.CreateCommand())
            {
                command.CommandText = @"SELECT biological_condition FROM raw_files WHERE biological_condition <> ''
                                        GROUP BY biological_condition HAVING SUM(import_id <> @importId) = 0 ORDER BY biological_condition";
                command.Parameters.AddWithValue("@importId", importId);
                using var reader = await command.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                    emptied.Add(reader.GetString(0));
            }
            return new ImportContents(importId, file, await Count("raw_files"), await Count("protein_quant_summary"),
                await Count("raw_file_cell_type_classifications"), await Count("excluded_runs"), await Count("isolated_cells"), emptied);
        });

        /// <summary>
        /// Deletes an import: its record, its runs and every row stored for them (quantities, labels with their scores and
        /// marker terms, exclusions, k-means labels), in one transaction, and its file in <paramref name="importsFolder"/>
        /// (null: no file is touched). cellenONE cells linked to its runs stay, unlinked; the plates stay. The file is set
        /// aside before the commit and put back when anything fails, so the project ends either without the import or as it
        /// was; a file another import also names stays. Returns false when the file was taken out of the project but could
        /// not be erased. Throws when the project no longer has the import.
        /// </summary>
        public async Task<bool> DeleteImportAsync(int importId, string importsFolder = null)
        {
            string file = null, setAside = null;
            try
            {
                await WithConnectionAsync(async connection =>
                {
                    using var transaction = connection.BeginTransaction();
                    try
                    {
                        string name;
                        using (var command = connection.CreateCommand())
                        {
                            command.Transaction = transaction;
                            command.CommandText = "SELECT file_name FROM parquet_imports WHERE import_id = @importId";
                            command.Parameters.AddWithValue("@importId", importId);
                            name = await command.ExecuteScalarAsync() as string
                                ?? throw new InvalidOperationException("The import is no longer in the project.");
                        }
                        bool shared = (await ImportsNamedAsync(connection, transaction, name)).Any(import => import.ImportId != importId);

                        await DeleteImportRowsAsync(connection, transaction, importId);

                        // Only the name of the record is used, so no stored path can point outside the folder.
                        if (importsFolder != null && !shared && Path.GetFileName(name) is { Length: > 0 } safeName)
                        {
                            file = Path.Combine(importsFolder, safeName);
                            if (File.Exists(file))
                            {
                                string aside = SearchResultFormat.FreeSiblingPath(file, ".deleted");
                                File.Move(file, aside);
                                setAside = aside;
                            }
                        }
                        await transaction.CommitAsync();
                    }
                    catch
                    {
                        try { await transaction.RollbackAsync(); } catch { }
                        throw;
                    }
                });
            }
            catch
            {
                if (setAside != null)
                    File.Move(setAside, file);
                throw;
            }
            if (setAside == null)
                return true;
            try
            {
                File.Delete(setAside);
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }

        private static async Task<bool> ImportExistsAsync(SqliteConnection connection, SqliteTransaction transaction, int importId)
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "SELECT 1 FROM parquet_imports WHERE import_id = @importId";
            command.Parameters.AddWithValue("@importId", importId);
            return await command.ExecuteScalarAsync() != null;
        }

        /// <summary>Whether an import other than <paramref name="replacedImportId"/> is registered under the file name.</summary>
        private static async Task<bool> AnotherImportNamesFileAsync(SqliteConnection connection, SqliteTransaction transaction,
            string fileName, int? replacedImportId)
        {
            return (await ImportsNamedAsync(connection, transaction, fileName)).Any(import => import.ImportId != replacedImportId);
        }

        /// <summary>
        /// Deletes an import's record, its runs and the rows that reference them, on <paramref name="connection"/> in its
        /// open <paramref name="transaction"/>.
        /// </summary>
        private static async Task DeleteImportRowsAsync(SqliteConnection connection, SqliteTransaction transaction, int importId)
        {
            // Clean child rows that reference raw_files of this import first. A reference left behind
            // either fails the delete (where its table declares a foreign key, which these connections
            // enforce) or stays pointing at a run that is gone.
            const string doomedRawFilesSubquery =
                "SELECT raw_file_id FROM raw_files WHERE import_id = @importId";

            using (var command = connection.CreateCommand())
            {
                command.CommandText = $"DELETE FROM protein_quant_summary WHERE raw_file_id IN ({doomedRawFilesSubquery})";
                command.Parameters.AddWithValue("@importId", importId);
                await command.ExecuteNonQueryAsync();
            }

            using (var command = connection.CreateCommand())
            {
                command.CommandText = $"DELETE FROM raw_file_cell_type_classifications WHERE raw_file_id IN ({doomedRawFilesSubquery})";
                command.Parameters.AddWithValue("@importId", importId);
                await command.ExecuteNonQueryAsync();
            }

            using (var command = connection.CreateCommand())
            {
                command.CommandText = $"DELETE FROM excluded_runs WHERE raw_file_id IN ({doomedRawFilesSubquery})";
                command.Parameters.AddWithValue("@importId", importId);
                await command.ExecuteNonQueryAsync();
            }

            await ClearRunReferencesAsync(connection, transaction, doomedRawFilesSubquery,
                cmd => cmd.Parameters.AddWithValue("@importId", importId));

            using (var command = connection.CreateCommand())
            {
                command.CommandText = "DELETE FROM raw_files WHERE import_id = @importId";
                command.Parameters.AddWithValue("@importId", importId);
                await command.ExecuteNonQueryAsync();
            }

            await SweepDanglingRunReferencesAsync(connection, transaction);

            using (var command = connection.CreateCommand())
            {
                command.CommandText = "DELETE FROM parquet_imports WHERE import_id = @importId";
                command.Parameters.AddWithValue("@importId", importId);
                await command.ExecuteNonQueryAsync();
            }
        }

        /// <summary>
        /// Calculates SHA256 hash of a file
        /// </summary>
        public string CalculateFileHash(string filePath)
        {
            using (var sha256 = SHA256.Create())
            {
                using (var stream = File.OpenRead(filePath))
                {
                    var hash = sha256.ComputeHash(stream);
                    return BitConverter.ToString(hash).Replace("-", "").ToLowerInvariant();
                }
            }
        }

        /// <summary>Copies the inputs the writer needs before leaving the caller's context.</summary>
        internal static List<RawFileInfo> SnapshotImportRuns(List<RawFileInfo> rawFiles) =>
            rawFiles.Select(row => new RawFileInfo
            {
                RawFileName = row.RawFileName,
                BiologicalCondition = row.BiologicalCondition,
                PlateId = row.PlateId,
                ProteinCount = row.ProteinCount,
                PeptideCount = row.PeptideCount,
                TotalIonCurrent = row.TotalIonCurrent,
            }).ToList();

        /// <summary>
        /// The protein quantification rows of an import, from its parsed data: one per protein group (or gene, for an Excel
        /// matrix) and imported run with a value above 0, its value stored as both median and mean with a detection count
        /// of 1. Only the values the matrix holds are visited. Report order is restored one protein at a time and each
        /// row is yielded to the insert.
        /// </summary>
        private static IEnumerable<(string Protein, int RawFileId, double Value)> QuantityRows(ProteomicsData data,
            List<RawFileInfo> rawFiles, bool preserveReportRunOrder = false)
        {
            var rawFileIds = rawFiles.ToDictionary(rf => rf.RawFileName, rf => rf.RawFileId);
            // The original report writer walked the parsed run list for each protein. Excel walked the matrix entries.
            var runOrder = preserveReportRunOrder
                ? data.RawFileNames.Select((run, index) => (run, index)).ToDictionary(pair => pair.run, pair => pair.index)
                : null;
            foreach (var (protein, perRun) in data.ProteinQuantMatrix)
            {
                var positiveValues = perRun.Where(pair => pair.Value > 0);
                if (runOrder != null)
                    positiveValues = positiveValues.OrderBy(pair => runOrder.GetValueOrDefault(pair.Key, int.MaxValue));
                foreach (var (run, value) in positiveValues)
                    if (rawFileIds.TryGetValue(run, out int rawFileId))
                        yield return (protein, rawFileId, value);
            }
        }

        /// <summary>
        /// Loads biological conditions from the database and populates them into ProteomicsData
        /// </summary>
        public async Task PopulateBiologicalConditionsAsync(ProteomicsData data)
        {
            if (string.IsNullOrEmpty(_projectDbPath))
            {

                return;
            }

            var rows = await QueryAsync(
                "SELECT raw_file_name, biological_condition FROM raw_files",
                reader => (Name: reader.GetString(0), Condition: reader.IsDBNull(1) ? null : reader.GetString(1)));

            var runs = new HashSet<string>(data.RawFileNames, StringComparer.Ordinal);
            foreach (var (name, condition) in rows)
            {
                if (runs.Contains(name))
                    data.BiologicalConditionPerFile[name] = condition;
            }


        }

        /// <summary>
        /// Inserts protein quantification rows (each value as median and mean, detection count 1) on
        /// <paramref name="connection"/>, in <paramref name="transaction"/>, through one prepared command, as
        /// <paramref name="rows"/> produces them.
        /// </summary>
        private static async Task InsertProteinQuantRowsAsync(SqliteConnection connection, SqliteTransaction transaction,
            IEnumerable<(string Protein, int RawFileId, double Value)> rows)
        {
            using (var command = connection.CreateCommand())
            {
                command.Transaction = transaction;
                command.CommandText = @"
                    INSERT INTO protein_quant_summary
                    (protein_id, raw_file_id, median_intensity, mean_intensity, detection_count)
                    VALUES
                    (@proteinId, @rawFileId, @median, @mean, @count)";

                var proteinIdParam = command.Parameters.Add("@proteinId", SqliteType.Integer);
                var rawFileIdParam = command.Parameters.Add("@rawFileId", SqliteType.Integer);
                var medianParam = command.Parameters.Add("@median", SqliteType.Real);
                var meanParam = command.Parameters.Add("@mean", SqliteType.Real);
                var countParam = command.Parameters.Add("@count", SqliteType.Integer);

                command.Prepare();

                countParam.Value = 1;
                foreach (var (protein, rawFileId, value) in rows)
                {
                    proteinIdParam.Value = protein;
                    rawFileIdParam.Value = rawFileId;
                    medianParam.Value = value;
                    meanParam.Value = value;

                    await command.ExecuteNonQueryAsync();
                }
            }
        }

        // ==================== RUN EXCLUSION METHODS ====================

        /// <summary>
        /// Gets all excluded run IDs for the current import
        /// </summary>
        public async Task<HashSet<int>> GetExcludedRunIdsAsync()
        {
            var list = await QueryAsync(
                "SELECT raw_file_id FROM excluded_runs",
                reader => reader.GetInt32(0));
            return new HashSet<int>(list);
        }

        /// <summary>
        /// Gets excluded run IDs as raw file names for easier filtering
        /// </summary>
        public async Task<HashSet<string>> GetExcludedRunNamesAsync()
        {
            var list = await QueryAsync(@"
                SELECT rf.raw_file_name 
                FROM excluded_runs er
                INNER JOIN raw_files rf ON er.raw_file_id = rf.raw_file_id",
                reader => reader.GetString(0));
            return new HashSet<string>(list);
        }

        /// <summary>
        /// Excludes every run of <paramref name="rawFileIds"/> with <paramref name="reason"/>, in one transaction: all of
        /// them, or none when any write fails. A run already excluded keeps the reason it has
        /// (<see cref="ProjectDatabaseService.KeepFirstExclusionReason"/>).
        /// </summary>
        /// <param name="reason">
        /// Why the runs are excluded ("cellenONE QC: discarded"), recorded so that an exclusion by image QC can later be told
        /// from one made by hand; without it the reason a cell is absent from a figure cannot be reconstructed.
        /// </param>
        public async Task ExcludeRunsAsync(IReadOnlyCollection<int> rawFileIds, string reason)
        {
            await WithConnectionAsync(async connection =>
            {
                using var transaction = connection.BeginTransaction();
                try
                {
                    using var command = connection.CreateCommand();
                    command.Transaction = transaction;
                    command.CommandText = @"
                        INSERT INTO excluded_runs (raw_file_id, excluded_at, exclusion_reason)
                        VALUES (@rawFileId, @excludedAt, @reason)" + ProjectDatabaseService.KeepFirstExclusionReason;
                    var id = command.Parameters.Add("@rawFileId", SqliteType.Integer);
                    command.Parameters.AddWithValue("@excludedAt", DateTime.Now.ToString("o"));
                    command.Parameters.AddWithValue("@reason", (object)reason ?? DBNull.Value);
                    foreach (int rawFileId in rawFileIds)
                    {
                        id.Value = rawFileId;
                        await command.ExecuteNonQueryAsync();
                    }
                    await transaction.CommitAsync();
                }
                catch
                {
                    try { await transaction.RollbackAsync(); } catch { }
                    throw;
                }
            });
        }

        /// <summary>
        /// Returns the blast-radius numbers for a biological condition: how many
        /// raw files, plates, classifications, protein quant rows, exclusions, and
        /// parquet imports would be removed by a cascade delete. Read-only.
        /// </summary>
        public async Task<ConditionStats> GetConditionStatsAsync(string condition)
        {
            var stats = new ConditionStats { Condition = condition ?? string.Empty };

            if (string.IsNullOrWhiteSpace(condition))
                return stats;

            return await WithConnectionAsync(async connection =>
            {
                // 1. Raw file count
                using (var cmd = connection.CreateCommand())
                {
                    cmd.CommandText = "SELECT COUNT(*) FROM raw_files WHERE biological_condition = @condition";
                    cmd.Parameters.AddWithValue("@condition", condition);
                    stats.RawFileCount = Convert.ToInt32(await cmd.ExecuteScalarAsync() ?? 0);
                }

                if (stats.RawFileCount == 0)
                    return stats;

                // 2. Distinct plate names touched
                using (var cmd = connection.CreateCommand())
                {
                    cmd.CommandText = @"
                        SELECT DISTINCT p.plate_name
                        FROM raw_files rf
                        INNER JOIN plates p ON rf.plate_id = p.plate_id
                        WHERE rf.biological_condition = @condition
                        ORDER BY p.plate_name";
                    cmd.Parameters.AddWithValue("@condition", condition);
                    using (var reader = await cmd.ExecuteReaderAsync())
                    {
                        while (await reader.ReadAsync())
                            stats.PlateNames.Add(reader.GetString(0));
                    }
                }
                stats.PlateCount = stats.PlateNames.Count;

                // 3. Protein quant rows
                using (var cmd = connection.CreateCommand())
                {
                    cmd.CommandText = @"
                        SELECT COUNT(*) FROM protein_quant_summary
                        WHERE raw_file_id IN (SELECT raw_file_id FROM raw_files WHERE biological_condition = @condition)";
                    cmd.Parameters.AddWithValue("@condition", condition);
                    stats.ProteinQuantRowCount = Convert.ToInt32(await cmd.ExecuteScalarAsync() ?? 0);
                }

                // 4. Cell type classifications
                using (var cmd = connection.CreateCommand())
                {
                    cmd.CommandText = @"
                        SELECT COUNT(*) FROM raw_file_cell_type_classifications
                        WHERE raw_file_id IN (SELECT raw_file_id FROM raw_files WHERE biological_condition = @condition)";
                    cmd.Parameters.AddWithValue("@condition", condition);
                    stats.ClassificationCount = Convert.ToInt32(await cmd.ExecuteScalarAsync() ?? 0);
                }

                // 5. Run exclusions
                using (var cmd = connection.CreateCommand())
                {
                    cmd.CommandText = @"
                        SELECT COUNT(*) FROM excluded_runs
                        WHERE raw_file_id IN (SELECT raw_file_id FROM raw_files WHERE biological_condition = @condition)";
                    cmd.Parameters.AddWithValue("@condition", condition);
                    stats.ExclusionCount = Convert.ToInt32(await cmd.ExecuteScalarAsync() ?? 0);
                }

                // 6. parquet_imports rows that would become orphan after the delete
                stats.OrphanImportIdsAfterDelete.AddRange(await OrphanImportIdsAsync(connection, null, condition));

                return stats;
            });
        }

        /// <summary>
        /// Cascade-deletes a biological condition and all data attached to its raw files.
        /// Order: protein_quant_summary, raw_file_cell_type_classifications, excluded_runs,
        /// raw_files, then any parquet_imports that became orphan as a result.
        /// All deletes run inside a single transaction; on any failure everything rolls back.
        /// Disk parquet files in the imports folder are NOT touched.
        /// </summary>
        public async Task<DeleteConditionResult> DeleteConditionCascadeAsync(string condition)
        {
            var result = new DeleteConditionResult { Condition = condition ?? string.Empty };

            if (string.IsNullOrWhiteSpace(condition))
                return result;

            await WithConnectionAsync(async connection =>
            {
                using (var transaction = connection.BeginTransaction())
                {
                    try
                    {
                        // 1. Capture orphan import IDs BEFORE any raw_files are deleted.
                        var orphanImportIds = await OrphanImportIdsAsync(connection, transaction, condition);

                        // 2. Delete child rows that reference doomed raw_files.
                        const string doomedIdsSubquery =
                            "SELECT raw_file_id FROM raw_files WHERE biological_condition = @condition";

                        result.DeletedProteinQuantRows = await ExecuteInTxAsync(connection, transaction,
                            $"DELETE FROM protein_quant_summary WHERE raw_file_id IN ({doomedIdsSubquery})",
                            cmd => cmd.Parameters.AddWithValue("@condition", condition));

                        result.DeletedClassifications = await ExecuteInTxAsync(connection, transaction,
                            $"DELETE FROM raw_file_cell_type_classifications WHERE raw_file_id IN ({doomedIdsSubquery})",
                            cmd => cmd.Parameters.AddWithValue("@condition", condition));

                        result.DeletedExclusions = await ExecuteInTxAsync(connection, transaction,
                            $"DELETE FROM excluded_runs WHERE raw_file_id IN ({doomedIdsSubquery})",
                            cmd => cmd.Parameters.AddWithValue("@condition", condition));

                        await ClearRunReferencesAsync(connection, transaction, doomedIdsSubquery,
                            cmd => cmd.Parameters.AddWithValue("@condition", condition));

                        // 3. Delete the raw_files themselves.
                        result.DeletedRawFiles = await ExecuteInTxAsync(connection, transaction,
                            "DELETE FROM raw_files WHERE biological_condition = @condition",
                            cmd => cmd.Parameters.AddWithValue("@condition", condition));

                        await SweepDanglingRunReferencesAsync(connection, transaction);

                        // 4. Delete the now-orphan parquet_imports rows.
                        if (orphanImportIds.Count > 0)
                        {
                            var paramNames = new List<string>(orphanImportIds.Count);
                            for (int i = 0; i < orphanImportIds.Count; i++)
                                paramNames.Add("@p" + i);

                            string sql = "DELETE FROM parquet_imports WHERE import_id IN ("
                                + string.Join(",", paramNames) + ")";

                            result.DeletedOrphanImports = await ExecuteInTxAsync(connection, transaction, sql,
                                cmd =>
                                {
                                    for (int i = 0; i < orphanImportIds.Count; i++)
                                        cmd.Parameters.AddWithValue(paramNames[i], orphanImportIds[i]);
                                });
                        }

                        await transaction.CommitAsync();
                    }
                    catch
                    {
                        await transaction.RollbackAsync();
                        throw;
                    }
                }
            });

            return result;
        }

        /// <summary>
        /// Inside a delete's transaction, before the doomed raw_files rows go: the cellenONE cells linked to them lose
        /// their link (they stay, unlinked, as the reconcile dialog leaves a cell it unlinks), and the saved k-means
        /// labels of those runs are removed. A label stays only when an older run of the same name stays: the label was
        /// fitted on that run, as when a newer import of the same run names is taken away again (two runs of one name
        /// stand side by side only in an older project without unique run names). A re-import removes the runs it
        /// replaces before it writes theirs under the same names, so their labels go with them and the replacement does
        /// not keep a label fitted on other data. Either table may be absent from an older project; it is then skipped.
        /// <paramref name="doomedRawFilesSubquery"/> selects the raw_file_id of the doomed runs, with its parameters set
        /// by <paramref name="setParameters"/>.
        /// </summary>
        private static async Task ClearRunReferencesAsync(SqliteConnection connection, SqliteTransaction transaction,
            string doomedRawFilesSubquery, Action<SqliteCommand> setParameters)
        {
            if (await TableExistsAsync(connection, transaction, "isolated_cells"))
                await ExecuteInTxAsync(connection, transaction,
                    "UPDATE isolated_cells SET raw_file_id = NULL, link_method = NULL, link_confidence = NULL " +
                    $"WHERE raw_file_id IN ({doomedRawFilesSubquery})",
                    setParameters);

            if (await TableExistsAsync(connection, transaction, "kmeans_clusters"))
                await ExecuteInTxAsync(connection, transaction,
                    "DELETE FROM kmeans_clusters WHERE run_name IN (" +
                    $"SELECT d.raw_file_name FROM raw_files d WHERE d.raw_file_id IN ({doomedRawFilesSubquery}) " +
                    "AND NOT EXISTS (SELECT 1 FROM raw_files s WHERE s.raw_file_name = d.raw_file_name " +
                    $"AND s.raw_file_id NOT IN ({doomedRawFilesSubquery}) AND s.raw_file_id < d.raw_file_id))",
                    setParameters);
        }

        /// <summary>
        /// Inside a delete's transaction, after the raw_files rows went: no k-means label and no cellenONE cell link is
        /// left pointing at a run the project does not have, also one an earlier version of the program left behind.
        /// </summary>
        private static async Task SweepDanglingRunReferencesAsync(SqliteConnection connection, SqliteTransaction transaction)
        {
            if (await TableExistsAsync(connection, transaction, "kmeans_clusters"))
                await ExecuteInTxAsync(connection, transaction,
                    "DELETE FROM kmeans_clusters WHERE run_name NOT IN (SELECT raw_file_name FROM raw_files)", _ => { });
            if (await TableExistsAsync(connection, transaction, "isolated_cells"))
                await ExecuteInTxAsync(connection, transaction,
                    "UPDATE isolated_cells SET raw_file_id = NULL, link_method = NULL, link_confidence = NULL " +
                    "WHERE raw_file_id IS NOT NULL AND raw_file_id NOT IN (SELECT raw_file_id FROM raw_files)", _ => { });
        }

        private static async Task<bool> TableExistsAsync(SqliteConnection connection, SqliteTransaction transaction, string table)
        {
            using var cmd = connection.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandText = "SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = @table";
            cmd.Parameters.AddWithValue("@table", table);
            return await cmd.ExecuteScalarAsync() != null;
        }

        /// <summary>
        /// Helper: run a non-query command on a specific connection and transaction.
        /// </summary>
        private static async Task<int> ExecuteInTxAsync(SqliteConnection connection, SqliteTransaction transaction,
            string sql, Action<SqliteCommand> paramSetup)
        {
            using (var cmd = connection.CreateCommand())
            {
                cmd.Transaction = transaction;
                cmd.CommandText = sql;
                paramSetup(cmd);
                return await cmd.ExecuteNonQueryAsync();
            }
        }
    }
}
