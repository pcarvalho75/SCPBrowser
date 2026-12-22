using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using SCPBrowser.Services;

namespace TransmutationLearning
{
    /// <summary>What a SingleR file holds: its cells, and how many of its rows were too short to read.</summary>
    public sealed record ClassificationFile(List<CellClassification> Cells, int SkippedRows);

    /// <summary>
    /// Parses SingleR-style classification metadata files
    /// Expected format: tab-delimited with columns for Run, scores per cell type, labels, delta.next, pruned.labels.
    /// Numbers are read with a decimal point whatever the Windows settings; a number written any other way is refused.
    /// </summary>
    public static class ClassificationMetadataParser
    {
        public static ClassificationFile Parse(string filePath)
        {
            var results = new List<CellClassification>();
            var lines = File.ReadAllLines(filePath);

            if (lines.Length < 2)
                throw new InvalidDataException("The classification file must have a header and at least one row.");

            // Parse header to identify columns (strip quotes if present)
            var header = lines[0].Split('\t').Select(Clean).ToArray();
            var firstDataRow = lines[1].Split('\t');

            // R row-names quirk: the data have one more column than the header, and the first one is the run.
            if (firstDataRow.Length == header.Length + 1)
                header = new[] { "" }.Concat(header).ToArray();

            // Find special columns
            int runIndex = -1;
            int labelsIndex = -1;
            int deltaIndex = -1;
            int prunedIndex = -1;
            var scoreColumns = new List<(int index, string cellType)>();

            for (int i = 0; i < header.Length; i++)
            {
                string col = header[i];
                bool Is(params string[] names) => names.Contains(col, StringComparer.OrdinalIgnoreCase);

                if (Is("Run", "cell") || col.Length == 0 && i == 0)
                    runIndex = i;
                else if (Is("labels"))
                    labelsIndex = i;
                else if (Is("delta.next", "delta_next"))
                    deltaIndex = i;
                else if (Is("pruned.labels", "pruned_labels"))
                    prunedIndex = i;
                else if (col.StartsWith("scores.", StringComparison.Ordinal))
                    scoreColumns.Add((i, col.Substring("scores.".Length)));
                else if (col.Length > 0 && i < firstDataRow.Length && MachineText.TryParseQuantity(Clean(firstDataRow[i]), out _))
                    scoreColumns.Add((i, col));   // a numeric column named after its cell type
            }

            // Validate required columns
            if (runIndex < 0)
                throw new InvalidDataException("Could not find the Run column (or a first column with the run names).");
            if (labelsIndex < 0)
                throw new InvalidDataException("Could not find the 'labels' column.");
            if (deltaIndex < 0)
                throw new InvalidDataException("Could not find the 'delta.next' column.");

            // Parse data rows
            int skipped = 0;
            for (int i = 1; i < lines.Length; i++)
            {
                if (string.IsNullOrWhiteSpace(lines[i]))
                    continue;
                var parts = lines[i].Split('\t');
                if (parts.Length < header.Length)
                {
                    skipped++;
                    continue;
                }

                string run = Clean(parts[runIndex]);
                double? Number(int column) => ReadNumber(Clean(parts[column]), i + 1, run, header[column]);

                var classification = new CellClassification
                {
                    Run = run,
                    Labels = Clean(parts[labelsIndex]),
                    DeltaNext = Number(deltaIndex) ?? 0,
                    PrunedLabels = prunedIndex >= 0 ? Clean(parts[prunedIndex]) : ""
                };

                foreach (var (index, cellType) in scoreColumns)
                {
                    if (Number(index) is double score)
                        classification.Scores[cellType] = score;
                }

                // Compute rankings for Distillation feature
                classification.ComputeRankings();

                results.Add(classification);
            }

            RefuseRepeatedRuns(results);
            return new ClassificationFile(results, skipped);
        }

        private static string Clean(string cell) => cell.Trim().Trim('"').Trim();

        /// <summary>The number in a cell, or null where R wrote that there is none. Anything else that is not a number is refused.</summary>
        private static double? ReadNumber(string text, int line, string run, string column)
        {
            if (text.Length == 0 || text is "NA" or "NaN")
                return null;
            if (MachineText.TryParseQuantity(text, out double value))
                return value;
            throw new InvalidDataException(
                $"Line {line} (run {run}) has \"{text}\" in column {column}, which is not a number with a decimal point. " +
                "Save the classification file with decimal points and load it again.");
        }

        /// <summary>A run has one row: with two, one of the labels would be used without a word about the other.</summary>
        private static void RefuseRepeatedRuns(List<CellClassification> cells)
        {
            var repeated = cells.GroupBy(c => c.Run).Where(g => g.Count() > 1).ToList();
            if (repeated.Count == 0)
                return;
            string examples = string.Join(", ", repeated.Take(3).Select(g => $"{g.Key} ({string.Join(" and ", g.Select(c => c.Labels).Distinct())})"));
            throw new InvalidDataException(
                $"The classification file lists {repeated.Count} {(repeated.Count == 1 ? "run" : "runs")} more than once, for example {examples}. " +
                "Keep one row for each run and load it again.");
        }

        /// <summary>
        /// Get unique cell types from parsed classifications
        /// </summary>
        public static List<string> GetCellTypes(List<CellClassification> classifications)
        {
            return classifications
                .Select(c => c.Labels)
                .Where(l => !string.IsNullOrEmpty(l))
                .Distinct()
                .OrderBy(s => s)
                .ToList();
        }
    }
}
