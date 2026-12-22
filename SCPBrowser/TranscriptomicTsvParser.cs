using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace SCPBrowser
{
    /// <summary>
    /// Builds a reference from a count table (one row per gene, one column per cell) and its cell metadata. The table is
    /// read row by row, twice, from one open file: once for its names, and once for its values, each gene going into the
    /// profiles as its row is read. Only the profiles are held in memory, so a table of any number of cells can be read.
    /// </summary>
    public class TranscriptomicTsvParser
    {
        /// <summary>The columns a cell metadata file must have, in this order, separated by tabs.</summary>
        public const string MetadataColumns = "CellID, Age, Sex, Batch, CellType";

        /// <summary>How many names or values to quote in a message; the count beside them covers all.</summary>
        private const int MaxExamples = 3;

        /// <summary>The names of a count table: its cells, one per column, and its genes with more than one row.</summary>
        private sealed class TableNames
        {
            /// <summary>The number of each cell name, from 0 in the order of the columns; a name over two columns has one.</summary>
            public Dictionary<string, int> Cells { get; } = new();

            /// <summary>The cell of each column after the gene names.</summary>
            public string[] ColumnNames { get; set; }
            public int[] ColumnCells { get; set; }

            /// <summary>Cell names that head more than one column.</summary>
            public List<string> RepeatedCells { get; } = new();

            /// <summary>
            /// The rows of each gene that has more than one, under the name first met. Names are compared with
            /// <see cref="GeneNameUtility.Comparer"/>, as in every reference profile.
            /// </summary>
            public Dictionary<string, int> RowsOfRepeatedGenes { get; } = new(GeneNameUtility.Comparer);

            /// <summary>Rows after the header.</summary>
            public int Rows { get; set; }
        }

        /// <summary>
        /// Parses the gene expression matrix and builds cell type profiles. Files that give no usable profile (no cell of
        /// the metadata is in the table, no cell type, no value) are refused with the reason, before the caller writes
        /// anything; what was left out of a usable table is described in the result's notes.
        /// </summary>
        public async Task<ParsedTranscriptomicData> ParseTranscriptomicDataAsync(
            string expressionMatrixPath,
            string metadataPath,
            IProgressReporter progress = null)
        {
            // A count table: linear values, and each gene's detection share is computed below as a 0 to 1 fraction.
            var result = new ParsedTranscriptomicData
            {
                ExpressionScale = SCPBrowser.ExpressionScale.Linear,
                DetectionScale = SCPBrowser.DetectionScale.Fraction
            };

            if (!File.Exists(expressionMatrixPath))
                throw new FileNotFoundException("Gene expression matrix file not found", expressionMatrixPath);

            // One open file for both reads. A writer cannot replace the table between its names and its values, which
            // would bind the new numbers to the old columns.
            await using var matrix = new FileStream(expressionMatrixPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            progress?.ReportMessage("Reading the names of the count table...");
            var table = await ReadNamesAsync(matrix);
            NoteRepeats(result, table);
            progress?.ReportProgress($"Found {table.Cells.Count:N0} cells and {table.Rows:N0} rows in matrix");

            progress?.ReportMessage("Parsing cell metadata...");
            result.Metadata = await ParseCellMetadataAsync(metadataPath, table, result, progress);
            progress?.ReportProgress($"Loaded metadata for {result.Metadata.Count:N0} cells");

            progress?.ReportMessage("Aggregating the count table into cell type profiles...");
            await BuildProfilesAsync(matrix, table, result, progress);
            progress?.ReportProgress($"Created {result.CellTypeProfiles.Count} cell type profiles");

            foreach (var note in result.Notes)
                progress?.ReportProgress(note);
            if (DescribeSkippedValues(result.SkippedValues, result.SkippedValueExamples) is string skipped)
                progress?.ReportProgress(skipped);

            if (result.CellTypeProfiles.Count == 0)
                throw new InvalidDataException(WhyNoProfile(result, table) +
                    "\n\nNothing was imported: the project's reference and its cell-type labels are unchanged.");

            return result;
        }

        /// <summary>Why the two files gave no cell type profile, with the names each writes when they do not match.</summary>
        private static string WhyNoProfile(ParsedTranscriptomicData parsedData, TableNames table)
        {
            string layout = $"Its columns must be {MetadataColumns}, in this order and separated by tabs.";
            if (parsedData.Metadata.Count == 0)
                return $"No row of the cell metadata could be read. {layout}";
            var typed = parsedData.Metadata.Where(m => !string.IsNullOrEmpty(m.CellType)).ToList();
            if (typed.Count == 0)
                return $"No cell of the cell metadata has a cell type. {layout}";
            if (typed.All(m => !table.Cells.ContainsKey(m.CellID)))
                return $"None of the {typed.Select(m => m.CellID).Distinct().Count()} cells of the cell metadata is a column of the count table. " +
                       $"The metadata names {Examples(typed.Select(m => m.CellID))}; the count table names " +
                       $"{Examples(table.Cells.Keys)}. Both files must write each name the same way.";
            string skipped = DescribeSkippedValues(parsedData.SkippedValues, parsedData.SkippedValueExamples);
            return "The count table has no value above zero for the cells of the cell metadata." + (skipped == null ? "" : " " + skipped);
        }

        /// <summary>The first of the names, quoted, and how many more there are: "'a', 'b', 'c' and 7 more".</summary>
        private static string Examples(IEnumerable<string> names) => FirstOf(names.Distinct().Select(name => $"'{name}'").ToList());

        private static string FirstOf(IReadOnlyList<string> items) =>
            string.Join(", ", items.Take(MaxExamples)) + (items.Count > MaxExamples ? $" and {items.Count - MaxExamples} more" : "");

        /// <summary>Reads the header and the first field of every row. The stream stays open.</summary>
        private static async Task<TableNames> ReadNamesAsync(Stream stream)
        {
            stream.Position = 0;
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, 1024, leaveOpen: true);
            var headerParts = (await reader.ReadLineAsync() ?? "").Split('\t');
            var table = new TableNames();
            var genes = new HashSet<string>(GeneNameUtility.Comparer);
            bool columnsRead = false;

            while (await reader.ReadLineAsync() is string line)
            {
                table.Rows++;
                if (!columnsRead && !string.IsNullOrWhiteSpace(line))
                {
                    ReadColumns(table, headerParts, line.Count(c => c == '\t') + 1);
                    columnsRead = true;
                }
                if (GeneOf(line) is not string gene || genes.Add(gene))
                    continue;
                genes.TryGetValue(gene, out string first);
                table.RowsOfRepeatedGenes[first] = table.RowsOfRepeatedGenes.GetValueOrDefault(first, 1) + 1;
            }

            if (!columnsRead)
                throw new InvalidDataException("File must have at least a header row and one data row");
            return table;
        }

        /// <summary>The gene a row names in its first field, or null for a row without a second field.</summary>
        private static string GeneOf(string line)
        {
            int tab = line.IndexOf('\t');
            return tab < 0 ? null : line.Substring(0, tab).Trim('"');
        }

        private static void ReadColumns(TableNames table, string[] headerParts, int firstRowFields)
        {
            // The header may or may not carry a leading label cell for the gene-name column. R's
            // write.table() omits it by default, so the first header field is already a cell name.
            // Without this check that header is read one column short, every expression value is bound
            // to the NEXT cell and the last column is dropped - silently, with a plausible cell count.
            // The first data row is what settles it.
            int headerOffset;
            if (firstRowFields == headerParts.Length)
            {
                headerOffset = 1; // Header leads with a label cell for the gene-name column
            }
            else if (firstRowFields == headerParts.Length + 1)
            {
                headerOffset = 0; // R-style header: one name per data column, no label cell
            }
            else
            {
                throw new InvalidDataException(
                    $"Expression matrix is malformed: the header has {headerParts.Length:N0} fields but the first " +
                    $"data row has {firstRowFields:N0}. Expected the data row to have the same number of " +
                    "fields (header with a leading label cell) or exactly one more (R-style header without one).");
            }

            table.ColumnNames = headerParts.Skip(headerOffset).Select(name => name.Trim('"')).ToArray();
            table.ColumnCells = new int[table.ColumnNames.Length];
            for (int i = 0; i < table.ColumnNames.Length; i++)
            {
                string name = table.ColumnNames[i];
                if (!table.Cells.TryGetValue(name, out int cell))
                    table.Cells[name] = cell = table.Cells.Count;
                else
                    table.RepeatedCells.Add(name);
                table.ColumnCells[i] = cell;
            }
        }

        /// <summary>
        /// Notes the genes with several rows (two genes that share a symbol, or names that differ only in case, which are one
        /// gene in every reference) and the cell names over several columns. Each cell keeps one value per gene, the larger,
        /// as when two protein groups of a run give the same gene.
        /// </summary>
        private static void NoteRepeats(ParsedTranscriptomicData result, TableNames table)
        {
            int genes = table.RowsOfRepeatedGenes.Count;
            if (genes > 0)
                result.Notes.Add($"{genes} {(genes == 1 ? "gene has" : "genes have")} more than one row in the count table " +
                                 $"(names that differ only in case are one gene): {Examples(table.RowsOfRepeatedGenes.Keys)}. " +
                                 $"Each cell counts once per gene, with its larger value.");
            int cells = table.RepeatedCells.Distinct().Count();
            if (cells > 0)
                result.Notes.Add($"{cells} cell {(cells == 1 ? "name heads" : "names head")} more than one column of the count table: " +
                                 $"{Examples(table.RepeatedCells)}. The larger value of each gene was kept.");
        }

        /// <summary>
        /// Reads the values of the table into one profile per cell type: per gene, the median and mean of the cells that
        /// detect it and the share of the type's cells that do. Only cells the count table holds count, each once per type (a
        /// cell may be listed under two). Each type keeps its genes in the order the rows first give it a value. A type with
        /// no such cell, or with no value in them, gets no profile and is named in the notes.
        /// </summary>
        private static async Task BuildProfilesAsync(Stream stream, TableNames table, ParsedTranscriptomicData result, IProgressReporter progress)
        {
            // Group the cells the count table holds by cell type. A cell it does not hold was not measured, so counting it
            // would lower every detection share of its type.
            var typedCells = result.Metadata.Where(m => !string.IsNullOrEmpty(m.CellType)).ToList();
            var cellsByType = typedCells
                .Where(m => table.Cells.ContainsKey(m.CellID))
                .DistinctBy(m => (m.CellType, m.CellID))
                .GroupBy(m => m.CellType)
                .Select(g => (Type: g.Key, Cells: g.ToList()))
                .ToList();
            NoteCellsNotFound(result, typedCells, table);
            progress?.ReportProgress($"Found {cellsByType.Count} unique cell types");

            var profiles = cellsByType.Select(t => new CellTypeProfile { CellType = t.Type, CellCount = t.Cells.Count }).ToList();
            var typesOfCell = new List<int>[table.Cells.Count];
            for (int t = 0; t < cellsByType.Count; t++)
                foreach (var cell in cellsByType[t].Cells)
                    (typesOfCell[table.Cells[cell.CellID]] ??= new List<int>()).Add(t);

            // The values of the gene at hand, one list per type, and the cells of genes and columns that are repeated.
            var valuesByType = cellsByType.Select(_ => new List<double>()).ToArray();
            var rowsLeft = new Dictionary<string, int>(table.RowsOfRepeatedGenes, GeneNameUtility.Comparer);
            var cellsOfRepeated = new Dictionary<string, Dictionary<int, double>>(GeneNameUtility.Comparer);

            stream.Position = 0;
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, 1024, leaveOpen: true);
            await reader.ReadLineAsync();
            for (int row = 2; await reader.ReadLineAsync() is string line; row++)
            {
                AddRow(line, row);
                if ((row - 1) % 500 == 0)
                    progress?.ReportProgress($"Processed {row - 1:N0} / {table.Rows:N0} rows ({(row - 1) * 100.0 / table.Rows:F1}%)");
            }

            for (int t = 0; t < profiles.Count; t++)
            {
                if (profiles[t].MedianExpression.Count == 0)
                    continue;
                result.CellTypeProfiles.Add(profiles[t]);
                result.CellTypeMetadata.Add(new CellTypeMetadata
                {
                    CellType = profiles[t].CellType,
                    CellCount = profiles[t].CellCount,
                    GenesExpressed = profiles[t].MedianExpression.Count,
                    AgeRange = GetAgeRange(cellsByType[t].Cells),
                    BatchInfo = GetBatchInfo(cellsByType[t].Cells)
                });
                progress?.ReportProgress($"  {profiles[t].CellType}: {profiles[t].CellCount} cells, {profiles[t].TotalGenesExpressed} genes expressed");
            }

            var leftOut = typedCells.Select(m => m.CellType).Distinct().Except(result.CellTypeProfiles.Select(p => p.CellType)).ToList();
            if (leftOut.Count > 0)
                result.Notes.Add($"{leftOut.Count} {(leftOut.Count == 1 ? "cell type has" : "cell types have")} no value in the count table " +
                                 $"and {(leftOut.Count == 1 ? "was" : "were")} left out: {Examples(leftOut)}.");

            void AddRow(string line, int row)
            {
                string gene = GeneOf(line);
                if (gene == null)
                    return;

                bool repeatedGene = rowsLeft.ContainsKey(gene);
                Dictionary<int, double> cells = null;
                if (repeatedGene || table.RepeatedCells.Count > 0)
                {
                    if (!cellsOfRepeated.TryGetValue(gene, out cells))
                        cellsOfRepeated[gene] = cells = new Dictionary<int, double>();
                }

                var rest = line.AsSpan(line.IndexOf('\t') + 1);
                for (int column = 0; column < table.ColumnCells.Length; column++)
                {
                    int tab = rest.IndexOf('\t');
                    var field = (tab < 0 ? rest : rest.Slice(0, tab)).Trim().Trim('"');
                    // Read with the invariant culture whatever the user's settings: a decimal point, an optional
                    // exponent, no thousands separator. An empty field means "not measured"; zero means "not
                    // detected"; anything else that is not a number of zero or more is counted and reported.
                    if (field.Length > 0)
                    {
                        if (!double.TryParse(field, NumberStyles.Float, CultureInfo.InvariantCulture, out double value)
                            || !double.IsFinite(value) || value < 0)
                        {
                            result.SkippedValues++;
                            if (result.SkippedValueExamples.Count < MaxExamples)
                                result.SkippedValueExamples.Add($"row {row} ({gene}), cell {table.ColumnNames[column]}: '{field}'");
                        }
                        else if (value > 0)
                        {
                            int cell = table.ColumnCells[column];
                            if (cells != null)
                                cells[cell] = cells.TryGetValue(cell, out double other) ? Math.Max(other, value) : value;
                            else
                                Give(cell, value);
                        }
                    }
                    if (tab < 0)
                        break;
                    rest = rest.Slice(tab + 1);
                }

                if (cells != null)
                {
                    foreach (var (cell, value) in cells)
                        Give(cell, value);
                    if (!repeatedGene || --rowsLeft[gene] == 0)
                        cellsOfRepeated.Remove(gene);
                }
                // A gene with rows still to come is entered now, which gives it its place among the genes, and again then.
                EnterGene(gene);
            }

            void Give(int cell, double value)
            {
                if (typesOfCell[cell] is { } types)
                    foreach (int t in types)
                        valuesByType[t].Add(value);
            }

            void EnterGene(string gene)
            {
                for (int t = 0; t < valuesByType.Length; t++)
                {
                    var values = valuesByType[t];
                    if (values.Count == 0)
                        continue;
                    double mean = values.Average();
                    values.Sort();
                    // Median (more robust than mean for expression data)
                    double median = values.Count % 2 == 0
                        ? (values[values.Count / 2 - 1] + values[values.Count / 2]) / 2.0
                        : values[values.Count / 2];
                    profiles[t].MedianExpression[gene] = median;
                    profiles[t].MeanExpression[gene] = mean;
                    // The share of the type's cells that express the gene
                    profiles[t].PercentExpressing[gene] = (double)values.Count / profiles[t].CellCount;
                    values.Clear();
                }
            }
        }

        /// <summary>Notes the cells of the metadata that the count table does not hold: how many, and the first of them.</summary>
        private static void NoteCellsNotFound(ParsedTranscriptomicData parsedData, List<CellMetadata> typedCells, TableNames table)
        {
            var listed = typedCells.Select(m => m.CellID).Distinct().ToList();
            var missing = listed.Where(name => !table.Cells.ContainsKey(name)).ToList();
            if (missing.Count == 0)
                return;
            parsedData.Notes.Add(
                $"{missing.Count} of the {listed.Count} cells of the cell metadata {(missing.Count == 1 ? "is" : "are")} not in the count table and " +
                $"{(missing.Count == 1 ? "was" : "were")} left out: {Examples(missing)}. The count table names " +
                $"{Examples(table.Cells.Keys)}. If these are the same cells, write their names the same way in both files and import again.");
        }

        /// <summary>The youngest and the oldest age of the cells: "2-10" for numbers, whatever their digits; other ages in the order of their text.</summary>
        private static string GetAgeRange(List<CellMetadata> cells)
        {
            var ages = cells.Where(c => !string.IsNullOrEmpty(c.Age) && c.Age != "NA")
                           .Select(c => c.Age)
                           .Distinct()
                           .ToList();

            if (ages.Count == 0)
                return null;

            if (ages.Count == 1)
                return ages[0];

            var numbers = ages.ToDictionary(age => age,
                age => double.TryParse(age, NumberStyles.Float, CultureInfo.InvariantCulture, out double number) ? number : double.NaN);
            var ordered = (numbers.Values.All(double.IsFinite)
                ? ages.OrderBy(age => numbers[age])
                : ages.OrderBy(age => age, StringComparer.Ordinal)).ToList();
            return $"{ordered[0]}-{ordered[^1]}";
        }

        private static string GetBatchInfo(List<CellMetadata> cells)
        {
            var batches = cells.Where(c => !string.IsNullOrEmpty(c.Batch) && c.Batch != "NA")
                              .Select(c => c.Batch)
                              .Distinct()
                              .ToList();

            if (batches.Count == 0)
                return null;

            if (batches.Count <= 3)
                return string.Join(", ", batches);

            return $"{batches.Count} batches";
        }

        /// <summary>
        /// A plain sentence about the values of a count table that were not imported, or null when there were none.
        /// </summary>
        public static string DescribeSkippedValues(int skipped, IReadOnlyList<string> examples)
        {
            if (skipped <= 0)
                return null;

            string count = skipped.ToString(CultureInfo.InvariantCulture);
            string head = skipped == 1
                ? "1 value of the count table was skipped because it is not a number of zero or more"
                : $"{count} values of the count table were skipped because they are not numbers of zero or more";
            string tail = examples != null && examples.Count > 0
                ? $" (for example {string.Join("; ", examples)})"
                : "";
            return $"{head}{tail}. Numbers are read with a decimal point and no thousands separator.";
        }

        /// <summary>
        /// True when the first row of the metadata is its header: its first field is no cell of the count table, and either
        /// it says "CellID" or the four columns after it have the names such columns have. A cell the table does not hold is
        /// data, also when no other row has its type.
        /// </summary>
        private static bool StartsWithHeader(string[] lines, TableNames table)
        {
            if (lines.Length == 0)
                return false;
            var first = lines[0].Split('\t').Select(field => field.Trim('"')).ToArray();
            if (table.Cells.ContainsKey(first[0]))
                return false;
            return lines[0].Contains("CellID", StringComparison.OrdinalIgnoreCase)
                || (first.Length >= 5 && first.Skip(1).Take(4).All(name => name.ToLowerInvariant() is "age" or "sex" or "batch"
                    or "celltype" or "cell_type" or "cluster"));
        }

        private static async Task<List<CellMetadata>> ParseCellMetadataAsync(
            string filePath,
            TableNames table,
            ParsedTranscriptomicData result,
            IProgressReporter progress = null)
        {
            if (!File.Exists(filePath))
                throw new FileNotFoundException("Cell metadata file not found", filePath);

            var metadata = new List<CellMetadata>();
            var lines = await File.ReadAllLinesAsync(filePath);

            int startIndex = StartsWithHeader(lines, table) ? 1 : 0;
            var shortRows = new List<string>();

            progress?.ReportProgress($"Reading metadata for {lines.Length - startIndex:N0} cells...");

            for (int i = startIndex; i < lines.Length; i++)
            {
                var parts = lines[i].Split('\t');

                if (parts.Length < 5)
                {
                    if (!string.IsNullOrWhiteSpace(lines[i]))
                        shortRows.Add((i + 1).ToString(CultureInfo.InvariantCulture));
                    continue;
                }

                var cell = new CellMetadata
                {
                    CellID = parts[0].Trim('"'),
                    Age = parts[1].Trim('"'),
                    Batch = parts[3].Trim('"'),
                    CellType = parts[4].Trim('"')
                };

                if (cell.CellType == "NA") cell.CellType = null;

                metadata.Add(cell);
            }

            if (shortRows.Count > 0)
                result.Notes.Add($"{shortRows.Count} {(shortRows.Count == 1 ? "row" : "rows")} of the cell metadata " +
                                 $"{(shortRows.Count == 1 ? "has" : "have")} fewer than five columns ({MetadataColumns}) and " +
                                 $"{(shortRows.Count == 1 ? "was" : "were")} left out: row {FirstOf(shortRows)}.");
            progress?.ReportProgress($"Metadata parsing complete: {metadata.Count:N0} cells");
            return metadata;
        }
    }
}
