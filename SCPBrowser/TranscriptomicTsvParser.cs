using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace SCPBrowser
{
    public class TranscriptomicTsvParser
    {
        /// <summary>The columns a cell metadata file must have, in this order, separated by tabs.</summary>
        public const string MetadataColumns = "CellID, Age, Sex, Batch, CellType";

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

            progress?.ReportMessage("Parsing gene expression matrix...");
            await ParseGeneExpressionMatrixAsync(expressionMatrixPath, result, progress);
            progress?.ReportProgress($"Loaded {result.ExpressionRecords.Count:N0} non-zero expression values");
            progress?.ReportProgress($"Unique genes: {result.GeneLookup.Count:N0}, Unique cells: {result.CellLookup.Count:N0}");

            progress?.ReportMessage("Parsing cell metadata...");
            result.Metadata = await ParseCellMetadataAsync(metadataPath, result, progress);
            progress?.ReportProgress($"Loaded metadata for {result.Metadata.Count:N0} cells");

            // NEW: Aggregate into cell type profiles
            progress?.ReportMessage("Aggregating data into cell type profiles...");
            AggregateToCellTypeProfiles(result, progress);
            progress?.ReportProgress($"Created {result.CellTypeProfiles.Count} cell type profiles");

            if (result.CellTypeProfiles.Count == 0)
                throw new InvalidDataException(WhyNoProfile(result) +
                    "\n\nNothing was imported: the project's reference and its cell-type labels are unchanged.");

            return result;
        }

        /// <summary>Why the two files gave no cell type profile, with the names each writes when they do not match.</summary>
        private static string WhyNoProfile(ParsedTranscriptomicData parsedData)
        {
            string layout = $"Its columns must be {MetadataColumns}, in this order and separated by tabs.";
            if (parsedData.Metadata.Count == 0)
                return $"No row of the cell metadata could be read. {layout}";
            var typed = parsedData.Metadata.Where(m => !string.IsNullOrEmpty(m.CellType)).ToList();
            if (typed.Count == 0)
                return $"No cell of the cell metadata has a cell type. {layout}";
            if (typed.All(m => parsedData.CellLookup.GetCellId(m.CellID) == 0))
                return $"None of the {typed.Select(m => m.CellID).Distinct().Count()} cells of the cell metadata is a column of the count table. " +
                       $"The metadata names {Examples(typed.Select(m => m.CellID))}; the count table names " +
                       $"{Examples(parsedData.CellLookup.Names)}. Both files must write each name the same way.";
            string skipped = DescribeSkippedValues(parsedData.SkippedValues, parsedData.SkippedValueExamples);
            return "The count table has no value above zero for the cells of the cell metadata." + (skipped == null ? "" : " " + skipped);
        }

        /// <summary>The first of the names, quoted, and how many more there are: "'a', 'b', 'c' and 7 more".</summary>
        private static string Examples(IEnumerable<string> names) => FirstOf(names.Distinct().Select(name => $"'{name}'").ToList());

        private static string FirstOf(IReadOnlyList<string> items) =>
            string.Join(", ", items.Take(MaxExamples)) + (items.Count > MaxExamples ? $" and {items.Count - MaxExamples} more" : "");

        /// <summary>How many names or values to quote in a message; the count beside them covers all.</summary>
        private const int MaxExamples = 3;

        /// <summary>
        /// Aggregates the cells of each type into its profile: per gene, the median and mean of the cells that detect it and
        /// the share of the type's cells that do. Only cells the count table holds count, each once per type. A type with
        /// no such cell, or with no value in them, gets no profile and is named in the notes.
        /// </summary>
        private void AggregateToCellTypeProfiles(ParsedTranscriptomicData parsedData, IProgressReporter progress = null)
        {
            // Group the cells the count table holds by cell type. A cell it does not hold was not measured, so counting it
            // would lower every detection share of its type.
            var typedCells = parsedData.Metadata.Where(m => !string.IsNullOrEmpty(m.CellType)).ToList();
            var cellsByType = typedCells
                .Where(m => parsedData.CellLookup.GetCellId(m.CellID) != 0)
                .DistinctBy(m => (m.CellType, m.CellID))
                .GroupBy(m => m.CellType)
                .ToList();
            NoteCellsNotFound(parsedData, typedCells);

            progress?.ReportProgress($"Found {cellsByType.Count} unique cell types");

            // One pass over the records for all cell types. A cell's records go to every type that lists it (a cell
            // may be listed under two types), each type keeps its genes in the order the records first meet them, and
            // each gene's values stay in record order - exactly what a separate pass per type would collect.
            var typesOfCell = new Dictionary<int, List<int>>();
            for (int t = 0; t < cellsByType.Count; t++)
            {
                foreach (var cell in cellsByType[t])
                {
                    int cellId = parsedData.CellLookup.GetCellId(cell.CellID);
                    if (!typesOfCell.TryGetValue(cellId, out var types))
                        typesOfCell[cellId] = types = new List<int>();
                    types.Add(t);
                }
            }

            // gene name -> list of expression values from all cells of the type, one dictionary per type
            var valuesByType = cellsByType.Select(_ => new Dictionary<string, List<double>>()).ToList();
            foreach (var record in parsedData.ExpressionRecords)
            {
                if (!typesOfCell.TryGetValue(record.CellId, out var types))
                    continue;
                var geneName = parsedData.GeneLookup.GetGeneName(record.GeneId);
                if (geneName == null)
                    continue;
                foreach (int t in types)
                {
                    var geneValues = valuesByType[t];
                    if (!geneValues.TryGetValue(geneName, out var values))
                        geneValues[geneName] = values = new List<double>();
                    values.Add(record.Count);
                }
            }

            for (int typeIndex = 0; typeIndex < cellsByType.Count; typeIndex++)
            {
                var cellType = cellsByType[typeIndex].Key;
                var cellsInType = cellsByType[typeIndex].ToList();
                var geneExpressionData = valuesByType[typeIndex];

                progress?.ReportProgress($"Aggregating {cellType}: {cellsInType.Count} cells...");

                // Calculate aggregated statistics for each gene
                var profile = new CellTypeProfile
                {
                    CellType = cellType,
                    CellCount = cellsInType.Count
                };

                foreach (var (geneName, expressionValues) in geneExpressionData)
                {
                    if (expressionValues.Count > 0)
                    {
                        // Calculate median (more robust than mean for expression data)
                        var sorted = expressionValues.OrderBy(x => x).ToList();
                        double median = sorted.Count % 2 == 0
                            ? (sorted[sorted.Count / 2 - 1] + sorted[sorted.Count / 2]) / 2.0
                            : sorted[sorted.Count / 2];

                        // Calculate mean
                        double mean = expressionValues.Average();

                        // Calculate percent expressing (percentage of cells in this type that express this gene)
                        double percentExpressing = (double)expressionValues.Count / cellsInType.Count;

                        profile.MedianExpression[geneName] = median;
                        profile.MeanExpression[geneName] = mean;
                        profile.PercentExpressing[geneName] = percentExpressing;
                    }
                }

                if (profile.MedianExpression.Count == 0)
                    continue;
                parsedData.CellTypeProfiles.Add(profile);

                // Create metadata
                var metadata = new CellTypeMetadata
                {
                    CellType = cellType,
                    CellCount = cellsInType.Count,
                    GenesExpressed = profile.MedianExpression.Count,
                    AgeRange = GetAgeRange(cellsInType),
                    BatchInfo = GetBatchInfo(cellsInType)
                };

                parsedData.CellTypeMetadata.Add(metadata);

                progress?.ReportProgress($"  {cellType}: {profile.TotalGenesExpressed} genes expressed");
            }

            var leftOut = typedCells.Select(m => m.CellType).Distinct()
                .Except(parsedData.CellTypeProfiles.Select(p => p.CellType)).ToList();
            if (leftOut.Count > 0)
                parsedData.Notes.Add($"{leftOut.Count} {(leftOut.Count == 1 ? "cell type has" : "cell types have")} no value in the count table " +
                                     $"and {(leftOut.Count == 1 ? "was" : "were")} left out: {Examples(leftOut)}.");
            foreach (var note in parsedData.Notes)
                progress?.ReportProgress(note);
        }

        /// <summary>Notes the cells of the metadata that the count table does not hold: how many, and the first of them.</summary>
        private static void NoteCellsNotFound(ParsedTranscriptomicData parsedData, List<CellMetadata> typedCells)
        {
            var listed = typedCells.Select(m => m.CellID).Distinct().ToList();
            var missing = listed.Where(name => parsedData.CellLookup.GetCellId(name) == 0).ToList();
            if (missing.Count == 0)
                return;
            parsedData.Notes.Add(
                $"{missing.Count} of the {listed.Count} cells of the cell metadata {(missing.Count == 1 ? "is" : "are")} not in the count table and " +
                $"{(missing.Count == 1 ? "was" : "were")} left out: {Examples(missing)}. The count table names " +
                $"{Examples(parsedData.CellLookup.Names)}. If these are the same cells, write their names the same way in both files and import again.");
        }

        private string GetAgeRange(List<CellMetadata> cells)
        {
            var ages = cells.Where(c => !string.IsNullOrEmpty(c.Age) && c.Age != "NA")
                           .Select(c => c.Age)
                           .Distinct()
                           .ToList();

            if (ages.Count == 0)
                return null;

            if (ages.Count == 1)
                return ages[0];

            return $"{ages.Min()}-{ages.Max()}";
        }

        private string GetBatchInfo(List<CellMetadata> cells)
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

        private async Task ParseGeneExpressionMatrixAsync(
            string filePath,
            ParsedTranscriptomicData result,
            IProgressReporter progress = null)
        {
            if (!File.Exists(filePath))
                throw new FileNotFoundException("Gene expression matrix file not found", filePath);

            var lines = await File.ReadAllLinesAsync(filePath);

            if (lines.Length < 2)
                throw new InvalidDataException("File must have at least a header row and one data row");

            progress?.ReportProgress($"Reading matrix with {lines.Length:N0} rows...");

            // Parse header to get cell names
            var headerParts = lines[0].Split('\t');

            // The header may or may not carry a leading label cell for the gene-name column. R's
            // write.table() omits it by default, so the first header field is already a cell name.
            // Without this check that header is read one column short, every expression value is bound
            // to the NEXT cell and the last column is dropped - silently, with a plausible cell count.
            // The first data row is what settles it.
            int firstDataRow = -1;
            for (int i = 1; i < lines.Length; i++)
            {
                if (!string.IsNullOrWhiteSpace(lines[i]))
                {
                    firstDataRow = i;
                    break;
                }
            }

            if (firstDataRow < 0)
                throw new InvalidDataException("File must have at least a header row and one data row");

            var firstDataParts = lines[firstDataRow].Split('\t');

            int headerOffset;
            if (firstDataParts.Length == headerParts.Length)
            {
                headerOffset = 1; // Header leads with a label cell for the gene-name column
            }
            else if (firstDataParts.Length == headerParts.Length + 1)
            {
                headerOffset = 0; // R-style header: one name per data column, no label cell
            }
            else
            {
                throw new InvalidDataException(
                    $"Expression matrix is malformed: the header has {headerParts.Length:N0} fields but the first " +
                    $"data row has {firstDataParts.Length:N0}. Expected the data row to have the same number of " +
                    "fields (header with a leading label cell) or exactly one more (R-style header without one).");
            }

            var cellIds = new int[headerParts.Length - headerOffset];
            var cellNames = new string[headerParts.Length - headerOffset];

            var repeatedCells = new List<string>();
            for (int i = headerOffset; i < headerParts.Length; i++)
            {
                var cellName = headerParts[i].Trim('"');
                cellNames[i - headerOffset] = cellName;
                if (result.CellLookup.GetCellId(cellName) != 0)
                    repeatedCells.Add(cellName);
                cellIds[i - headerOffset] = result.CellLookup.GetOrAddCellId(cellName);
            }

            progress?.ReportProgress($"Found {cellIds.Length:N0} cells in matrix");

            // Parse data rows
            int totalNonZeroValues = 0;
            var repeatedGenes = new HashSet<int>();
            for (int rowIndex = 1; rowIndex < lines.Length; rowIndex++)
            {
                var parts = lines[rowIndex].Split('\t');

                if (parts.Length < 2)
                    continue;

                var geneName = parts[0].Trim('"');
                int genesBefore = result.GeneLookup.Count;
                var geneId = result.GeneLookup.GetOrAddGeneId(geneName);
                if (result.GeneLookup.Count == genesBefore)
                    repeatedGenes.Add(geneId);

                for (int colIndex = 1; colIndex < parts.Length && colIndex - 1 < cellIds.Length; colIndex++)
                {
                    // Read with the invariant culture whatever the user's settings: a decimal point, an optional
                    // exponent, no thousands separator. An empty field means "not measured"; zero means "not
                    // detected"; anything else that is not a number of zero or more is counted and reported.
                    var field = parts[colIndex].Trim().Trim('"');
                    if (field.Length == 0)
                        continue;

                    if (double.TryParse(field, NumberStyles.Float, CultureInfo.InvariantCulture, out double value)
                        && double.IsFinite(value) && value >= 0)
                    {
                        if (value > 0)
                        {
                            result.ExpressionRecords.Add(new GeneExpressionRecord
                            {
                                GeneId = geneId,
                                CellId = cellIds[colIndex - 1],
                                Count = value
                            });
                            totalNonZeroValues++;
                        }
                    }
                    else
                    {
                        result.SkippedValues++;
                        if (result.SkippedValueExamples.Count < MaxExamples)
                            result.SkippedValueExamples.Add($"row {rowIndex + 1} ({geneName}), cell {cellNames[colIndex - 1]}: '{field}'");
                    }
                }

                // Progress reporting for large files
                if (rowIndex % 500 == 0)
                {
                    var percentage = (rowIndex * 100.0 / (lines.Length - 1));
                    progress?.ReportProgress($"Processed {rowIndex:N0} / {lines.Length - 1:N0} genes ({percentage:F1}%) - {totalNonZeroValues:N0} non-zero values");
                }
            }

            KeepLargerOfRepeats(result, repeatedGenes, repeatedCells);
            progress?.ReportProgress($"Matrix parsing complete: {totalNonZeroValues:N0} non-zero values from {result.GeneLookup.Count:N0} genes");

            string skipped = DescribeSkippedValues(result.SkippedValues, result.SkippedValueExamples);
            if (skipped != null)
                progress?.ReportProgress(skipped);
        }

        /// <summary>
        /// Leaves one value per gene and cell. A gene may have several rows (two genes that share a symbol, or names that
        /// differ only in case, which are one gene in every reference) and a cell name several columns: the larger value is
        /// kept, as when two protein groups of a run give the same gene. Both cases are noted.
        /// </summary>
        private static void KeepLargerOfRepeats(ParsedTranscriptomicData result, HashSet<int> repeatedGenes, List<string> repeatedCells)
        {
            if (repeatedGenes.Count == 0 && repeatedCells.Count == 0)
                return;

            var kept = new Dictionary<(int Gene, int Cell), GeneExpressionRecord>();
            result.ExpressionRecords.RemoveAll(record =>
            {
                if (repeatedCells.Count == 0 && !repeatedGenes.Contains(record.GeneId))
                    return false;
                if (kept.TryAdd((record.GeneId, record.CellId), record))
                    return false;
                var first = kept[(record.GeneId, record.CellId)];
                first.Count = Math.Max(first.Count, record.Count);
                return true;
            });

            if (repeatedGenes.Count > 0)
                result.Notes.Add($"{repeatedGenes.Count} {(repeatedGenes.Count == 1 ? "gene has" : "genes have")} more than one row in the count table " +
                                 $"(names that differ only in case are one gene): {Examples(repeatedGenes.Select(result.GeneLookup.GetGeneName))}. " +
                                 $"Each cell counts once per gene, with its larger value.");
            var cells = repeatedCells.Distinct().ToList();
            if (cells.Count > 0)
                result.Notes.Add($"{cells.Count} cell {(cells.Count == 1 ? "name heads" : "names head")} more than one column of the count table: " +
                                 $"{Examples(cells)}. The larger value of each gene was kept.");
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
        /// it says "CellID" or the other fields have recognizable column names. A missing cell with a unique type is data,
        /// not a header.
        /// </summary>
        private static bool StartsWithHeader(string[] lines, CellLookup cellLookup)
        {
            if (lines.Length == 0)
                return false;
            var first = lines[0].Split('\t').Select(field => field.Trim('"')).ToArray();
            if (cellLookup.GetCellId(first[0]) != 0)
                return false;
            if (lines[0].Contains("CellID", StringComparison.OrdinalIgnoreCase))
                return true;
            return first.Length >= 5 && first.Skip(1).All(label => label.ToLowerInvariant() is "age" or "sex" or "batch"
                or "celltype" or "cell_type" or "cluster");
        }

        private async Task<List<CellMetadata>> ParseCellMetadataAsync(
            string filePath,
            ParsedTranscriptomicData result,
            IProgressReporter progress = null)
        {
            if (!File.Exists(filePath))
                throw new FileNotFoundException("Cell metadata file not found", filePath);

            var metadata = new List<CellMetadata>();
            var lines = await File.ReadAllLinesAsync(filePath);

            int startIndex = StartsWithHeader(lines, result.CellLookup) ? 1 : 0;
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

                var cellName = parts[0].Trim('"');

                var cell = new CellMetadata
                {
                    CellID = cellName,
                    Age = parts.Length > 1 ? parts[1].Trim('"') : null,
                    Sex = parts.Length > 2 ? parts[2].Trim('"') : null,
                    Batch = parts.Length > 3 ? parts[3].Trim('"') : null,
                    CellType = parts.Length > 4 ? parts[4].Trim('"') : null
                };

                if (cell.CellType == "NA") cell.CellType = null;

                if (parts.Length > 5 && parts[5] != "NA")
                {
                    if (int.TryParse(parts[5], out int genesDetected))
                        cell.GenesDetected = genesDetected;
                }

                if (parts.Length > 6 && parts[6] != "NA")
                {
                    if (long.TryParse(parts[6], out long totalReads))
                        cell.TotalReads = totalReads;
                }

                if (parts.Length > 7 && parts[7] != "NA")
                {
                    if (long.TryParse(parts[7], out long mappedReads))
                        cell.MappedReads = mappedReads;
                }

                if (parts.Length > 8 && parts[8] != "NA")
                {
                    if (double.TryParse(parts[8], NumberStyles.Float, CultureInfo.InvariantCulture, out double mappingRate))
                        cell.MappingRate = mappingRate;
                }

                metadata.Add(cell);

                if ((i - startIndex) % 1000 == 0)
                {
                    progress?.ReportProgress($"Processed {i - startIndex:N0} cell metadata records...");
                }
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