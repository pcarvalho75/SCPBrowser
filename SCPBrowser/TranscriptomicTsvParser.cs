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
        /// <summary>
        /// Parses the gene expression matrix and builds cell type profiles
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
            result.Metadata = await ParseCellMetadataAsync(metadataPath, result.CellLookup, progress);
            progress?.ReportProgress($"Loaded metadata for {result.Metadata.Count:N0} cells");

            // NEW: Aggregate into cell type profiles
            progress?.ReportMessage("Aggregating data into cell type profiles...");
            AggregateToCellTypeProfiles(result, progress);
            progress?.ReportProgress($"Created {result.CellTypeProfiles.Count} cell type profiles");

            return result;
        }

        /// <summary>
        /// NEW METHOD: Aggregates individual cell data into cell type profiles
        /// </summary>
        private void AggregateToCellTypeProfiles(ParsedTranscriptomicData parsedData, IProgressReporter progress = null)
        {
            // Group cells by cell type
            var cellsByType = parsedData.Metadata
                .Where(m => !string.IsNullOrEmpty(m.CellType))
                .GroupBy(m => m.CellType)
                .ToList();

            progress?.ReportProgress($"Found {cellsByType.Count} unique cell types");

            // One pass over the records for all cell types. A cell's records go to every type that lists it (a cell
            // may be listed under two types), each type keeps its genes in the order the records first meet them, and
            // each gene's values stay in record order - exactly what a separate pass per type would collect.
            var typesOfCell = new Dictionary<int, List<int>>();
            for (int t = 0; t < cellsByType.Count; t++)
            {
                foreach (var cellName in cellsByType[t].Select(c => c.CellID).Distinct())
                {
                    int cellId = parsedData.CellLookup.GetCellId(cellName);
                    if (cellId == 0) continue;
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

            for (int i = headerOffset; i < headerParts.Length; i++)
            {
                var cellName = headerParts[i].Trim('"');
                cellNames[i - headerOffset] = cellName;
                cellIds[i - headerOffset] = result.CellLookup.GetOrAddCellId(cellName);
            }

            progress?.ReportProgress($"Found {cellIds.Length:N0} cells in matrix");

            // Parse data rows
            int totalNonZeroValues = 0;
            for (int rowIndex = 1; rowIndex < lines.Length; rowIndex++)
            {
                var parts = lines[rowIndex].Split('\t');

                if (parts.Length < 2)
                    continue;

                var geneName = parts[0].Trim('"');
                var geneId = result.GeneLookup.GetOrAddGeneId(geneName);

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
                        if (result.SkippedValueExamples.Count < MaxSkippedValueExamples)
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

            progress?.ReportProgress($"Matrix parsing complete: {totalNonZeroValues:N0} non-zero values from {result.GeneLookup.Count:N0} genes");

            string skipped = DescribeSkippedValues(result.SkippedValues, result.SkippedValueExamples);
            if (skipped != null)
                progress?.ReportProgress(skipped);
        }

        /// <summary>How many skipped values to quote in the message; the count covers all of them.</summary>
        private const int MaxSkippedValueExamples = 3;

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

        private async Task<List<CellMetadata>> ParseCellMetadataAsync(
            string filePath,
            CellLookup cellLookup,
            IProgressReporter progress = null)
        {
            if (!File.Exists(filePath))
                throw new FileNotFoundException("Cell metadata file not found", filePath);

            var metadata = new List<CellMetadata>();
            var lines = await File.ReadAllLinesAsync(filePath);

            int startIndex = 0;

            if (lines.Length > 0 && lines[0].Contains("CellID", StringComparison.OrdinalIgnoreCase))
                startIndex = 1;

            progress?.ReportProgress($"Reading metadata for {lines.Length - startIndex:N0} cells...");

            for (int i = startIndex; i < lines.Length; i++)
            {
                var parts = lines[i].Split('\t');

                if (parts.Length < 5)
                    continue;

                var cellName = parts[0].Trim('"');

                // Register cell in lookup table (if not already there from expression matrix)
                cellLookup.GetOrAddCellId(cellName);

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

            progress?.ReportProgress($"Metadata parsing complete: {metadata.Count:N0} cells");
            return metadata;
        }
    }
}