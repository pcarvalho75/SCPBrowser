using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Parquet;
using Parquet.Data;

namespace SCPBrowser.Services
{
    /// <summary>
    /// Represents a peptide mapped to a position in a protein sequence.
    /// </summary>
    public class MappedPeptide
    {
        public string Sequence { get; set; } = string.Empty;
        public int StartPosition { get; set; }
        public int EndPosition { get; set; }
        public double SummedIntensity { get; set; }
        public int CellCount { get; set; }
    }

    /// <summary>
    /// Result of a protein coverage analysis.
    /// </summary>
    public class ProteinCoverageResult
    {
        public string Accession { get; set; } = string.Empty;
        public string ProteinSequence { get; set; } = string.Empty;
        public int SequenceLength { get; set; }
        public List<MappedPeptide> MappedPeptides { get; set; } = new();
        public int[] CoveragePerResidue { get; set; } = System.Array.Empty<int>();
        public double[] IntensityPerResidue { get; set; } = System.Array.Empty<double>();
        public double CoveragePercent { get; set; }
        public int UniquePeptideCount { get; set; }
        public int TotalPeptideCount { get; set; }
    }

    /// <summary>
    /// Computes protein sequence coverage from FASTA and parquet files. Nothing is stored in the project. The first
    /// protein reads the reports in full and keeps, in memory, every row the coverage reads, by protein group, and the
    /// offset of every FASTA header; later proteins are read from these two indexes, and the result is the one a full
    /// read gives. An index is used only for the version of the file it was built from: a report is known by its size,
    /// write time and parquet footer, and a FASTA sequence is read only where the header at its offset names the
    /// accession, through the handle that checked it. An index is also built again when other reports are asked for,
    /// when the q-value thresholds change, and after <see cref="ForgetIndexes"/>.
    /// </summary>
    public class ProteinCoverageService
    {
        /// <summary>The rows of one protein group, in the order of the reports, with peptide and run as indices.</summary>
        private sealed class ProteinRows
        {
            public readonly List<string> Peptides = new();
            public readonly Dictionary<string, int> PeptideIds = new(StringComparer.Ordinal);
            public readonly List<(int Peptide, int Run, double Intensity)> Rows = new();
        }

        /// <summary>Every report row the coverage reads, by protein group, for one set of reports and thresholds.</summary>
        private sealed class PeptideIndex
        {
            public string Key = string.Empty;
            public int Generation;
            public readonly List<string> Runs = new();
            public readonly Dictionary<string, ProteinRows> ByProtein = new(StringComparer.Ordinal);
            public int RowCount;
            public int ReportCount;
        }

        /// <summary>The offset of the first header of each accession in one FASTA file.</summary>
        private sealed class FastaIndex
        {
            public string Key = string.Empty;
            public int Generation;
            public Dictionary<string, long> HeaderOffsets = new(StringComparer.OrdinalIgnoreCase);
        }

        private readonly SemaphoreSlim _peptideGate = new(1, 1);
        private readonly SemaphoreSlim _fastaGate = new(1, 1);
        private PeptideIndex? _peptideIndex;
        private FastaIndex? _fastaIndex;
        private int _generation; // advanced by ForgetIndexes; an index of an earlier generation is not used

        // Lets a test act between two reports of one index build, as another thread changing a threshold could. Unset in
        // the app.
        private Func<Task>? _afterReportRead = null;

        /// <summary>
        /// Drops both indexes: the next protein reads the reports and the FASTA in full. The coverage view calls it each
        /// time it is given a project's files, so a reload never serves rows or offsets read before it.
        /// </summary>
        public void ForgetIndexes()
        {
            Interlocked.Increment(ref _generation);
            _peptideIndex = null;
            _fastaIndex = null;
        }

        /// <summary>
        /// Reads the amino acid sequence for a given accession from a FASTA file: the lines after the first header that
        /// names the accession, up to the next header. Null when no header names it.
        /// </summary>
        public async Task<string?> GetProteinSequenceFromFastaAsync(string fastaPath, string accession) =>
            (await SequenceAsync(fastaPath, accession)).Sequence;

        /// <summary>
        /// The sequence of <paramref name="accession"/>, the offset of its header in the file (null when the file was read
        /// from the top), and whether the FASTA index was built for this call.
        /// </summary>
        private async Task<(string? Sequence, long? Offset, bool IndexBuilt)> SequenceAsync(string fastaPath, string accession)
        {
            if (!File.Exists(fastaPath))
                return (null, null, false);

            // While this handle is open the file can be read but not written or replaced, so the index checked or built
            // below and the sequence read after it come from one version of the file.
            using var stream = new FileStream(fastaPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16);
            bool built = false;
            for (int attempt = 0; attempt < 2; attempt++)
            {
                var (index, builtNow) = await FastaIndexAsync(fastaPath, stream, rebuild: attempt > 0);
                built |= builtNow;
                if (index == null)
                {
                    stream.Position = 0;
                    return (await ScanFastaAsync(stream, accession), null, built);
                }

                // The header where the index points must name the accession. An index of another version of the file
                // (replaced at the same size and write time, as a copy or a restore can do) points elsewhere or lacks the
                // accession; it is then built again from this handle, once.
                if (accession != null && index.HeaderOffsets.TryGetValue(accession, out long offset))
                {
                    stream.Seek(offset, SeekOrigin.Begin);
                    using var reader = new StreamReader(stream, new UTF8Encoding(false), detectEncodingFromByteOrderMarks: false,
                        bufferSize: 1 << 16, leaveOpen: true);
                    string? header = await reader.ReadLineAsync();
                    if (header != null && header.StartsWith(">") && HeaderContainsAccession(header, accession))
                        return (await ReadSequenceLinesAsync(reader), offset, built);
                }
                if (builtNow)
                    break; // an index just built from this handle is current: the file has no such header
            }
            return (null, null, built);
        }

        /// <summary>The sequence lines after a header, up to the next header, each trimmed and joined.</summary>
        private static async Task<string> ReadSequenceLinesAsync(StreamReader reader)
        {
            var sequenceBuilder = new StringBuilder();
            string? line;
            while ((line = await reader.ReadLineAsync()) != null)
            {
                if (line.StartsWith(">"))
                    break;
                sequenceBuilder.Append(line.Trim());
            }
            return sequenceBuilder.ToString();
        }

        /// <summary>
        /// Reads the file from the top until the first header that names the accession. Used for a file whose byte order
        /// mark says it is not UTF-8, which the index does not read.
        /// </summary>
        private static async Task<string?> ScanFastaAsync(Stream stream, string? accession)
        {
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 1 << 16,
                leaveOpen: true);
            string? line;
            while ((line = await reader.ReadLineAsync()) != null)
            {
                if (line.StartsWith(">") && HeaderContainsAccession(line, accession))
                    return await ReadSequenceLinesAsync(reader);
            }
            return null;
        }

        /// <summary>
        /// The FASTA index of the file open on <paramref name="stream"/>: the one kept, unless the file's size or write
        /// time changed, the indexes were forgotten, or <paramref name="rebuild"/> asks for a new one, which is read
        /// from <paramref name="stream"/>. Null for a file not in UTF-8.
        /// </summary>
        private async Task<(FastaIndex? Index, bool Built)> FastaIndexAsync(string fastaPath, Stream stream, bool rebuild)
        {
            string key = FileKey(fastaPath);
            int generation = Volatile.Read(ref _generation);
            await _fastaGate.WaitAsync();
            try
            {
                if (!rebuild && _fastaIndex != null && _fastaIndex.Key == key && _fastaIndex.Generation == generation)
                    return (_fastaIndex, false);
                _fastaIndex = null;
                var offsets = await Task.Run(() => IndexFastaHeaders(stream));
                if (offsets == null)
                    return (null, true);
                _fastaIndex = new FastaIndex { Key = key, Generation = generation, HeaderOffsets = offsets };
                return (_fastaIndex, true);
            }
            finally
            {
                _fastaGate.Release();
            }
        }

        /// <summary>
        /// One pass over the bytes of a FASTA file: for each header line, the accessions it names (as
        /// <see cref="HeaderContainsAccession"/> matches them) with the byte offset where the line starts; an accession
        /// named by several headers keeps the first. Lines end at CR, LF or CR LF, as a text reader reads them. Null when
        /// the byte order mark says the file is UTF-16 or UTF-32.
        /// </summary>
        private static Dictionary<string, long>? IndexFastaHeaders(Stream stream)
        {
            var offsets = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            stream.Position = 0;

            var mark = new byte[4];
            int markLength = stream.ReadAtLeast(mark, 4, throwOnEndOfStream: false);
            if ((markLength >= 2 && ((mark[0] == 0xFE && mark[1] == 0xFF) || (mark[0] == 0xFF && mark[1] == 0xFE)))
                || (markLength == 4 && mark[0] == 0 && mark[1] == 0 && mark[2] == 0xFE && mark[3] == 0xFF))
                return null;
            long position = markLength >= 3 && mark[0] == 0xEF && mark[1] == 0xBB && mark[2] == 0xBF ? 3 : 0;
            stream.Position = position;

            var buffer = new byte[1 << 16];
            var line = new byte[256];
            int lineLength = 0;
            long lineStart = position;
            bool atLineStart = true, candidate = false, afterCr = false;

            void EndLine()
            {
                if (!candidate)
                    return;
                string text = Encoding.UTF8.GetString(line, 0, lineLength);
                if (text.StartsWith(">"))
                    foreach (string accession in HeaderAccessions(text))
                        offsets.TryAdd(accession, lineStart);
            }

            int read;
            while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
            {
                for (int i = 0; i < read; i++, position++)
                {
                    byte b = buffer[i];
                    if (afterCr && b == (byte)'\n')
                    {
                        afterCr = false;
                        lineStart = position + 1;
                        continue;
                    }
                    afterCr = false;
                    if (b == (byte)'\r' || b == (byte)'\n')
                    {
                        EndLine();
                        afterCr = b == (byte)'\r';
                        atLineStart = true;
                        candidate = false;
                        lineStart = position + 1;
                        continue;
                    }
                    if (atLineStart)
                    {
                        atLineStart = false;
                        // A sequence line starts with a printable character other than '>'; anything else is decoded
                        // and tested as the text reader's caller tests a line.
                        candidate = !(b >= 0x20 && b <= 0x7E && b != (byte)'>');
                        lineLength = 0;
                    }
                    if (candidate)
                    {
                        if (lineLength == line.Length)
                            Array.Resize(ref line, line.Length * 2);
                        line[lineLength++] = b;
                    }
                }
            }
            EndLine();
            return offsets;
        }

        /// <summary>
        /// The accessions a FASTA header line names: in UniProt format (sp|ACCESSION|...) the second field, and in any
        /// format the first token.
        /// </summary>
        private static IEnumerable<string> HeaderAccessions(string headerLine)
        {
            string header = headerLine.TrimStart('>').Trim();

            // UniProt: sp|P12345|ENTRY_NAME or tr|P12345|ENTRY_NAME
            var parts = header.Split('|');
            if (parts.Length >= 2)
                yield return parts[1].Trim();

            // Generic: first token is the accession
            yield return header.Split(new[] { ' ', '\t' }, 2)[0];
        }

        /// <summary>
        /// Checks whether a FASTA header line contains the given accession.
        /// Handles UniProt format (sp|ACCESSION|...) and generic format (ACCESSION ...).
        /// </summary>
        private static bool HeaderContainsAccession(string headerLine, string? accession) =>
            HeaderAccessions(headerLine).Any(a => string.Equals(a, accession, StringComparison.OrdinalIgnoreCase));

        /// <summary>Identifies a file at its present size and write time.</summary>
        private static string FileKey(string path)
        {
            var file = new FileInfo(path);
            return file.Exists
                ? string.Format(CultureInfo.InvariantCulture, "{0}:{1}:{2}", file.FullName, file.Length, file.LastWriteTimeUtc.Ticks)
                : path + ":missing";
        }

        /// <summary>Identifies a report as it is now (see the overload taking the open stream).</summary>
        private static string ReportKey(string path)
        {
            if (!File.Exists(path))
                return FileKey(path);
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            return ReportKey(path, stream);
        }

        /// <summary>
        /// Identifies the report open on <paramref name="stream"/>: its size, its write time and a hash of its parquet
        /// footer (the file's metadata: row groups, column chunk offsets and sizes, statistics), which tells apart two
        /// reports of one size written at one time. A file without a parquet footer is known by size and write time.
        /// Leaves the stream at its start.
        /// </summary>
        private static string ReportKey(string path, Stream stream)
        {
            string key = FileKey(path);
            try
            {
                if (stream.Length < 12)
                    return key;
                var tail = new byte[8];
                stream.Seek(-8, SeekOrigin.End);
                stream.ReadExactly(tail);
                int footerLength = BinaryPrimitives.ReadInt32LittleEndian(tail);
                if (tail[4] != (byte)'P' || tail[5] != (byte)'A' || tail[6] != (byte)'R' || tail[7] != (byte)'1'
                    || footerLength <= 0 || footerLength > stream.Length - 12)
                    return key;
                var footer = new byte[footerLength];
                stream.Seek(-8L - footerLength, SeekOrigin.End);
                stream.ReadExactly(footer);
                return key + ":" + Convert.ToHexString(SHA256.HashData(footer));
            }
            finally
            {
                stream.Position = 0;
            }
        }

        /// <summary>
        /// The project whose files the coverage reads. An Orion result is read with the options its import recorded there
        /// (the Parallax choice and the q settings), as the project's data was; with no project, with this service's q
        /// settings.
        /// </summary>
        public string? ProjectDatabasePath { get; set; }

        /// <summary>Precursor-level q-value cutoff (Q.Value) of the rows read; the report reader's, unless told otherwise.</summary>
        public double QValueThreshold { get; set; } = ParquetDataService.DefaultQValueThreshold;

        /// <summary>Protein-group q-value cutoff (PG.Q.Value) of the rows read; the report reader's, unless told otherwise.</summary>
        public double ProteinQValueThreshold { get; set; } = ParquetDataService.DefaultQValueThreshold;

        /// <summary>
        /// Reads peptides and their intensities from parquet files for a given protein group,
        /// filtered to specific runs. Returns a dictionary: peptide sequence -> (summed intensity, cell count).
        /// A row is read only when it passes the report reader's q-value test (the same columns and thresholds, a null
        /// value failing), so the peptides are those the analyses keep. The cell count is the number of distinct runs
        /// that detect the peptide, never more than the runs read: a run that detects it in several precursors (charge
        /// states, modifications) counts once, while its intensity adds up over all of them.
        /// </summary>
        public async Task<Dictionary<string, (double Intensity, int CellCount)>> GetPeptidesFromParquetAsync(
            List<string> parquetPaths,
            string proteinGroup,
            HashSet<string> selectedRuns) =>
            (await PeptidesAsync(parquetPaths, proteinGroup, selectedRuns)).Peptides;

        /// <summary>
        /// As <see cref="GetPeptidesFromParquetAsync"/>, read from the peptide index, with the index and whether it was
        /// built (the reports read in full) for this call. The index keeps the rows in the order of the reports, so the
        /// intensities add up in the order a full read adds them.
        /// </summary>
        private async Task<(Dictionary<string, (double Intensity, int CellCount)> Peptides, PeptideIndex Index, bool Built)> PeptidesAsync(
            List<string> parquetPaths,
            string proteinGroup,
            HashSet<string> selectedRuns)
        {
            var (index, built) = await PeptideIndexAsync(parquetPaths);
            var peptideRuns = new Dictionary<string, (double Intensity, HashSet<string> Runs)>();

            if (proteinGroup != null && index.ByProtein.TryGetValue(proteinGroup, out var protein))
            {
                foreach (var (peptideId, runId, intensity) in protein.Rows)
                {
                    string run = index.Runs[runId];
                    // Filter by selected runs (null means all runs)
                    if (selectedRuns != null && !selectedRuns.Contains(run))
                        continue;

                    string peptide = protein.Peptides[peptideId];
                    if (peptideRuns.TryGetValue(peptide, out var existing))
                    {
                        existing.Runs.Add(run);
                        peptideRuns[peptide] = (existing.Intensity + intensity, existing.Runs);
                    }
                    else
                    {
                        peptideRuns[peptide] = (intensity, new HashSet<string>(StringComparer.Ordinal) { run });
                    }
                }
            }

            return (peptideRuns.ToDictionary(kv => kv.Key, kv => (kv.Value.Intensity, kv.Value.Runs.Count)), index, built);
        }

        /// <summary>The peptide index of these reports, built when it is missing or out of date.</summary>
        private async Task<(PeptideIndex Index, bool Built)> PeptideIndexAsync(List<string> parquetPaths)
        {
            // The thresholds are read once: the key and every report of a build use these values, whatever the
            // properties are set to meanwhile.
            double qValueThreshold = QValueThreshold, proteinQValueThreshold = ProteinQValueThreshold;
            string? project = ProjectDatabasePath;
            string thresholds = string.Format(CultureInfo.InvariantCulture, "|q={0:R}|pgq={1:R}|project={2}", qValueThreshold, proteinQValueThreshold, project);
            int generation = Volatile.Read(ref _generation);
            await _peptideGate.WaitAsync();
            try
            {
                var orionOptions = new Dictionary<string, ImportOptions>(StringComparer.OrdinalIgnoreCase);
                var reportFilters = new Dictionary<string, ImportOptions>(StringComparer.OrdinalIgnoreCase);
                foreach (string path in parquetPaths)
                {
                    if (IsOrionResult(path) && File.Exists(path) && !orionOptions.ContainsKey(path))
                        orionOptions[path] = await OrionOptionsAsync(path, qValueThreshold, proteinQValueThreshold, project);
                    else if (!IsOrionResult(path) && File.Exists(path) && !reportFilters.ContainsKey(path)
                             && await ReportFiltersAsync(path, project) is { } filters)
                        reportFilters[path] = filters;
                }
                // A report's key holds the cutoffs and the protein filters its import recorded, so the index of a report
                // read with others is read again; a report recorded with none keeps the key it always had.
                string CurrentKey(string path) =>
                    orionOptions.TryGetValue(path, out var options) ? ReportKey(path) + ":opts=" + options.ToJson()
                    : reportFilters.TryGetValue(path, out var filters) ? ReportKey(path) + ":opts=" + filters.ToJson()
                    : ReportKey(path);
                if (_peptideIndex != null && _peptideIndex.Generation == generation
                    && _peptideIndex.Key == string.Join("|", parquetPaths.Select(CurrentKey)) + thresholds)
                    return (_peptideIndex, false);
                _peptideIndex = null; // the old index goes before the new one is read

                // The key is made of what the build itself read: each report as it was while its rows were read.
                var index = new PeptideIndex { Generation = generation };
                var reportKeys = new List<string>();
                var runIds = new Dictionary<string, int>(StringComparer.Ordinal);
                void AddRow(string run, string proteinGroup, string peptide, double intensity)
                {
                    if (!runIds.TryGetValue(run, out int runId))
                    {
                        runId = index.Runs.Count;
                        runIds[run] = runId;
                        index.Runs.Add(run);
                    }
                    if (!index.ByProtein.TryGetValue(proteinGroup, out var protein))
                        index.ByProtein[proteinGroup] = protein = new ProteinRows();
                    if (!protein.PeptideIds.TryGetValue(peptide, out int peptideId))
                    {
                        peptideId = protein.Peptides.Count;
                        protein.PeptideIds[peptide] = peptideId;
                        protein.Peptides.Add(peptide);
                    }
                    protein.Rows.Add((peptideId, runId, intensity));
                    index.RowCount++;
                }
                foreach (var parquetPath in parquetPaths)
                {
                    if (!File.Exists(parquetPath))
                    {
                        reportKeys.Add(FileKey(parquetPath));
                        continue;
                    }

                    index.ReportCount++;
                    reportKeys.Add(IsOrionResult(parquetPath)
                        ? await ReadOrionRowsAsync(parquetPath,
                            orionOptions.TryGetValue(parquetPath, out var options)
                                ? options
                                : await OrionOptionsAsync(parquetPath, qValueThreshold, proteinQValueThreshold, project),
                            AddRow)
                        : await ReadRowsAsync(parquetPath, qValueThreshold, proteinQValueThreshold, AddRow,
                            reportFilters.TryGetValue(parquetPath, out var filters) ? filters : null));
                    if (_afterReportRead != null)
                        await _afterReportRead();
                }

                index.Key = string.Join("|", reportKeys) + thresholds;
                _peptideIndex = index;
                return (index, true);
            }
            finally
            {
                _peptideGate.Release();
            }
        }

        private static bool IsOrionResult(string path) =>
            string.Equals(Path.GetExtension(path), SearchResultFormat.OrionExtension, StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// The options the project's DIA-NN import of <paramref name="path"/> recorded, its q-value cutoffs and its protein
        /// filters; null with no project, no such import, or one that recorded none (every import made before they were).
        /// </summary>
        private static async Task<ImportOptions?> ReportFiltersAsync(string path, string? project) =>
            string.IsNullOrEmpty(project) ? null : await new ParquetDataService(project).StoredOptionsAsync(path, SearchEngines.DiaNn);

        private static async Task<ImportOptions> OrionOptionsAsync(string path, double qValueThreshold, double proteinQValueThreshold,
            string? project) =>
            (string.IsNullOrEmpty(project) ? null : await new ParquetDataService(project).StoredOrionOptionsAsync(path))
            ?? new ImportOptions { PrecursorQ = qValueThreshold, ProteinQ = proteinQValueThreshold };

        /// <summary>
        /// As <see cref="ReadRowsAsync"/> for an Orion result: the rows its reader counts (<see cref="OrionResultReader.ReadCountedRows"/>,
        /// with these options), those that name a run, a protein group and a peptide, with the precursor amount as the
        /// intensity (0 when missing, as an unreadable DIA-NN quantity is). Returns the file's key and options, read before its rows.
        /// </summary>
        private static async Task<string> ReadOrionRowsAsync(string path, ImportOptions options,
            Action<string, string, string, double> onRow)
        {
            string key = ReportKey(path) + ":opts=" + options.ToJson();
            await Task.Run(() => OrionResultReader.ReadCountedRows(path, options, row =>
            {
                if (row.Run.Length > 0 && row.ProteinGroup.Length > 0 && row.Peptide.Length > 0)
                    onRow(row.Run, row.ProteinGroup, row.Peptide, double.IsFinite(row.PrecursorAmount) ? row.PrecursorAmount : 0);
            }));
            return key;
        }

        /// <summary>
        /// Calls <paramref name="onRow"/> with the run, protein group, peptide and precursor quantity of each row of the
        /// report, in file order, that passes the report reader's q-value test at the cutoffs <paramref name="filters"/>
        /// record (the thresholds given where they record none, <see cref="ParquetDataService.QCutoffs"/>) and names a run, a
        /// protein group and a peptide, leaving out the rows of the groups the protein filters of <paramref name="filters"/>
        /// remove (as the report reader does). Returns the report's key (<see cref="ReportKey(string, Stream)"/>) as read
        /// through the same handle, which no one can write while the rows are read, with the filters' options when given.
        /// </summary>
        private static async Task<string> ReadRowsAsync(string parquetPath, double qValueThreshold, double proteinQValueThreshold,
            Action<string, string, string, double> onRow, ImportOptions? filters = null)
        {
            (qValueThreshold, proteinQValueThreshold) = ParquetDataService.QCutoffs(filters, qValueThreshold, proteinQValueThreshold);
            var excluded = filters == null ? null
                : await ParquetDataService.ExcludedGroupsAsync(parquetPath, ProteinFilterValues.From(filters), qValueThreshold, proteinQValueThreshold);
            using (Stream fileStream = File.OpenRead(parquetPath))
            {
                string key = ReportKey(parquetPath, fileStream) + (filters == null ? "" : ":opts=" + filters.ToJson());
                await using (var parquetReader = await ParquetReader.CreateAsync(fileStream))
                {
                    var dataFields = parquetReader.Schema.GetDataFields();

                    var runField = dataFields.FirstOrDefault(f => f.Name == "Run");
                    var proteinGroupField = dataFields.FirstOrDefault(f => f.Name == "Protein.Group");
                    var strippedSeqField = dataFields.FirstOrDefault(f => f.Name == "Stripped.Sequence");
                    var quantField = dataFields.FirstOrDefault(f => f.Name == "Precursor.Quantity");
                    var qValueField = dataFields.FirstOrDefault(f => f.Name == "Q.Value");
                    var pgQValueField = dataFields.FirstOrDefault(f => f.Name == "PG.Q.Value");

                    if (runField == null || proteinGroupField == null || strippedSeqField == null)
                        return key;

                    var stringPool = new StringPool();   // one string per distinct text value in this file
                    for (int i = 0; i < parquetReader.RowGroupCount; i++)
                    {
                        using (var groupReader = parquetReader.OpenRowGroupReader(i))
                        {
                            var runData = await ParquetColumnReader.ReadAsync(groupReader, runField, stringPool);
                            var proteinData = await ParquetColumnReader.ReadAsync(groupReader, proteinGroupField, stringPool);
                            var seqData = await ParquetColumnReader.ReadAsync(groupReader, strippedSeqField, stringPool);
                            Array? quantData = quantField != null
                                ? await ParquetColumnReader.ReadAsync(groupReader, quantField, stringPool)
                                : null;

                            // The report reader's row test: identifications above its q-value thresholds are dropped.
                            bool[]? qPass = qValueField != null && qValueThreshold > 0
                                ? ParquetDataService.PassFlags(await ParquetColumnReader.ReadAsync(groupReader, qValueField, stringPool), qValueThreshold)
                                : null;
                            bool[]? pgQPass = pgQValueField != null && proteinQValueThreshold > 0
                                ? ParquetDataService.PassFlags(await ParquetColumnReader.ReadAsync(groupReader, pgQValueField, stringPool), proteinQValueThreshold)
                                : null;

                            for (int row = 0; row < runData.Length; row++)
                            {
                                if ((qPass != null && !qPass[row]) || (pgQPass != null && !pgQPass[row]))
                                    continue;

                                var run = runData.GetValue(row)?.ToString();
                                var protein = proteinData.GetValue(row)?.ToString();
                                var peptide = seqData.GetValue(row)?.ToString();

                                if (string.IsNullOrEmpty(run) || string.IsNullOrEmpty(protein) || string.IsNullOrEmpty(peptide))
                                    continue;
                                if (excluded != null && excluded.Contains(protein))
                                    continue;

                                double intensity = 0;
                                if (quantData != null)
                                {
                                    // A quantity stored as text is read invariantly, as the report reader reads it.
                                    if (!MachineText.TryParseQuantity(quantData.GetValue(row), out intensity))
                                        intensity = 0;
                                }

                                onRow(run, protein, peptide, intensity);
                            }
                        }
                    }
                }
                return key;
            }
        }

        /// <summary>
        /// Maps peptide sequences onto a protein sequence, finding all occurrence positions.
        /// </summary>
        public List<MappedPeptide> MapPeptidesToProtein(
            string proteinSequence,
            Dictionary<string, (double Intensity, int CellCount)> peptideData)
        {
            var mapped = new List<MappedPeptide>();

            foreach (var kvp in peptideData)
            {
                string peptide = kvp.Key;
                double intensity = kvp.Value.Intensity;
                int cellCount = kvp.Value.CellCount;

                // Find all occurrences of this peptide in the protein sequence
                int searchStart = 0;
                while (searchStart < proteinSequence.Length)
                {
                    int pos = proteinSequence.IndexOf(peptide, searchStart, StringComparison.OrdinalIgnoreCase);
                    if (pos < 0)
                        break;

                    mapped.Add(new MappedPeptide
                    {
                        Sequence = peptide,
                        StartPosition = pos,
                        EndPosition = pos + peptide.Length - 1,
                        SummedIntensity = intensity,
                        CellCount = cellCount
                    });

                    searchStart = pos + 1;
                }
            }

            return mapped.OrderBy(p => p.StartPosition).ThenBy(p => p.EndPosition).ToList();
        }

        /// <summary>
        /// Computes the full coverage result for a protein from parquet + FASTA data. The timing log gets one "coverage"
        /// line per protein, saying whether the reports and the FASTA were read in full or from their indexes.
        /// </summary>
        public async Task<ProteinCoverageResult> ComputeCoverageAsync(
            string fastaPath,
            List<string> parquetPaths,
            string proteinGroup,
            string accession,
            HashSet<string> selectedRuns)
        {
            using var perf = PerfLog.Stage("coverage");

            // Get protein sequence from FASTA
            var (proteinSequence, fastaOffset, fastaIndexBuilt) = await SequenceAsync(fastaPath, accession);
            string fastaNote = fastaOffset == null ? "FASTA read from the top"
                : (fastaIndexBuilt ? "FASTA indexed, " : "FASTA index, ") + $"sequence at byte {fastaOffset.Value.ToString(CultureInfo.InvariantCulture)}";
            if (string.IsNullOrEmpty(proteinSequence))
            {
                perf.Detail = $"{proteinGroup}: {accession} not in the FASTA ({fastaNote})";
                return null;
            }

            // Get peptides from parquet
            var (peptideData, index, scanned) = await PeptidesAsync(parquetPaths, proteinGroup, selectedRuns);
            perf.Detail = string.Format(CultureInfo.InvariantCulture, "{0}: {1}; {2}; {3} peptides", proteinGroup,
                scanned ? $"full scan of {index.ReportCount} report(s), {index.RowCount} rows indexed for {index.ByProtein.Count} protein groups"
                        : "peptides from the index, no scan",
                fastaNote, peptideData.Count);
            if (peptideData.Count == 0)
            {
                return new ProteinCoverageResult
                {
                    Accession = accession,
                    ProteinSequence = proteinSequence,
                    SequenceLength = proteinSequence.Length,
                    CoveragePerResidue = new int[proteinSequence.Length],
                    IntensityPerResidue = new double[proteinSequence.Length],
                    CoveragePercent = 0,
                    UniquePeptideCount = 0,
                    TotalPeptideCount = 0
                };
            }

            // Map peptides to protein positions
            var mappedPeptides = MapPeptidesToProtein(proteinSequence, peptideData);

            // Build per-residue arrays
            int length = proteinSequence.Length;
            var coverageArray = new int[length];
            var intensityArray = new double[length];

            foreach (var mp in mappedPeptides)
            {
                for (int i = mp.StartPosition; i <= mp.EndPosition; i++)
                {
                    coverageArray[i]++;
                    intensityArray[i] += mp.SummedIntensity;
                }
            }

            int coveredResidues = coverageArray.Count(c => c > 0);

            return new ProteinCoverageResult
            {
                Accession = accession,
                ProteinSequence = proteinSequence,
                SequenceLength = length,
                MappedPeptides = mappedPeptides,
                CoveragePerResidue = coverageArray,
                IntensityPerResidue = intensityArray,
                CoveragePercent = length > 0 ? (double)coveredResidues / length * 100.0 : 0,
                UniquePeptideCount = peptideData.Count,
                TotalPeptideCount = peptideData.Values.Sum(v => v.CellCount)
            };
        }

        /// <summary>
        /// Extracts the first accession from a protein group string (semicolon-separated).
        /// Prioritizes SwissProt entries if annotations are available.
        /// </summary>
        public string GetBestAccession(string proteinGroup, Dictionary<string, FastaParserService.ProteinAnnotation> annotations = null)
        {
            if (string.IsNullOrEmpty(proteinGroup))
                return null;

            var accessions = proteinGroup.Split(';').Select(a => a.Trim()).Where(a => !string.IsNullOrEmpty(a)).ToArray();

            if (annotations != null)
            {
                // Prefer SwissProt
                foreach (var acc in accessions)
                {
                    if (annotations.TryGetValue(acc, out var ann) &&
                        string.Equals(ann.Source, "sp", StringComparison.OrdinalIgnoreCase))
                        return acc;
                }
            }

            return accessions.FirstOrDefault();
        }
    }
}
