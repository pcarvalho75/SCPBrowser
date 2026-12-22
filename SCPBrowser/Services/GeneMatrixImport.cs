using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using SCPBrowser.Models;

namespace SCPBrowser.Services
{
    /// <summary>The import of an Excel gene matrix into the open project, as the import dialog runs it.</summary>
    public static class GeneMatrixImport
    {
        /// <summary>
        /// The column mapping an import of this program records, which says how its file was read
        /// (<see cref="GeneMatrixReading"/>). "repeatedGenes":"summed": the rows of a gene that has more than one row were
        /// added together; an import recorded without it kept the last row's value. "reading":2: the rules added after it.
        /// The project's file is read as recorded until it is imported again.
        /// </summary>
        public const string ColumnMapping = "{\"source\":\"xlsx-gene-matrix\",\"repeatedGenes\":\"summed\",\"reading\":2}";

        /// <summary>
        /// What the user is told when the project's Excel matrix repeats genes that its import kept at the last row's
        /// value: which genes (the first 20, then a count), that the project keeps that reading, and how to add the rows.
        /// </summary>
        public static string KeptReadingMessage(IReadOnlyList<string> genes) =>
            $"{CountText.Of(genes.Count, "gene")} {CountText.Noun(genes.Count, "has", "have")} more than one row in this project's Excel matrix. The project keeps the values it "
            + "was imported with (the last row's), so that every view and the stored quantities agree. Import the file "
            + "again to add the rows of each gene together:\n\n"
            + string.Join(", ", genes.Take(20))
            + (genes.Count > 20 ? $", and {genes.Count - 20} more." : ".");

        /// <summary>
        /// The cells whose text is no single number, for the user: how many in which samples (the first 15), with an example
        /// of each, and what to do.
        /// </summary>
        public static string UnreadCellsMessage(IReadOnlyList<UnreadCells> unread)
        {
            int cells = unread.Sum(sample => sample.Count);
            return $"{cells:N0} {(cells == 1 ? "cell" : "cells")} of this matrix {(cells == 1 ? "holds" : "hold")} text that cannot be read as one "
                + "number, so these genes count as not detected there:\n\n"
                + string.Join("\n", unread.Take(15).Select(sample => $"    {sample.Sample}: {sample.Count:N0} (\"{sample.Text}\" for {sample.Gene})"))
                + (unread.Count > 15 ? $"\n    ... and {unread.Count - 15} more samples" : "")
                + "\n\nA number may have a decimal point or a decimal comma, and no thousands separator: \"1.234,5\" and \"1,234\" "
                + "could each be two numbers, so they are not guessed. Correct the file and pick it again, or import it without these cells.";
        }

        /// <summary>As <see cref="UnreadCellsMessage"/>, for a file of the project read the way its earlier import read it.</summary>
        public static string KeptUnreadMessage(string file, IReadOnlyList<UnreadCells> unread) =>
            $"The import of {file} left out numbers written as text with a decimal comma: {unread.Sum(sample => sample.Count):N0} "
            + $"in {unread.Count:N0} of its samples (\"{unread[0].Text}\" for {unread[0].Gene} in {unread[0].Sample}, for one). Those genes count "
            + "as not detected there. The project keeps the values it was imported with, so that every view and the stored "
            + "quantities agree. Import the file again to read them.";

        /// <summary>
        /// For the user: what an earlier import reads in another way than a new one, so the project keeps its numbers (the
        /// sheet, the samples without a value, the genes of protein groups); null when nothing of that touches the file.
        /// </summary>
        public static string? KeptMessage(string file, GeneMatrixNotes notes, GeneMatrixReading reading)
        {
            var kept = new List<string>();
            if (!reading.FirstVisibleTab && notes.Sheet != notes.FirstTab)
                kept.Add($"It read the sheet \"{notes.Sheet}\", which is not the first one the workbook shows (\"{notes.FirstTab}\").");
            if (!reading.KeepsEmptySamples && notes.EmptySamples.Count > 0)
                kept.Add($"It left out {notes.EmptySamples.Count} samples with nothing detected ({Names(notes.EmptySamples)}), which a new import keeps as runs.");
            if (!reading.KnowsProteinGroups && notes.ProteinGroups)
                kept.Add("It took the name of each protein group for a gene, so cell types and pathways find none of their genes.");
            return kept.Count == 0 ? null
                : $"The project keeps the import of {file} as it was made:\n\n{string.Join("\n", kept)}\n\n"
                  + "To read the file as a new import does, delete the import and import the file again.";
        }

        private static string Names(IReadOnlyList<string> names) => string.Join(", ", names.Take(3)) + (names.Count > 3 ? ", ..." : "");

        /// <summary>
        /// What was read, for the line under the file: the sheet (and that it is the first of several), the samples, the rows,
        /// the conditions found in the paths, the detected values, and what was left out or is empty.
        /// </summary>
        public static string Summary(ProteomicsData data, GeneMatrixNotes notes, int conditions)
        {
            long detected = data.ProteinCountPerFile.Values.Sum(count => (long)count);
            var parts = new List<string>();
            if (notes.Sheet.Length > 0)
                parts.Add($"Sheet \"{notes.Sheet}\"" + (notes.Tabs > 1 ? $" (the first of {notes.Tabs} sheets)" : ""));
            parts.Add($"{data.RawFileNames.Count} samples");
            parts.Add($"{data.TotalProteinGroups:N0} {data.MatrixRowsName}");
            parts.Add($"{CountText.Of(conditions, "condition")} auto-detected from file paths");
            parts.Add($"{detected:N0} detected values");
            if (notes.EmptySamples.Count > 0)
                parts.Add($"{notes.EmptySamples.Count} with nothing detected ({Names(notes.EmptySamples)})");
            if (notes.TextColumns.Count > 0)
                parts.Add($"{CountText.Of(notes.TextColumns.Count, "column")} of text not read as samples ({Names(notes.TextColumns)})");
            return string.Join(" · ", parts) + ".";
        }

        /// <summary>
        /// Copies <paramref name="sourcePath"/> into the project's imports folder under a name that no file there has and
        /// no import of the project names, then writes the import in one transaction: a new plate named after the file
        /// when <paramref name="plateId"/> is null, the import record, <paramref name="runs"/> and their quantities from
        /// <paramref name="data"/>. If anything fails, the copy is deleted, nothing of the import stays in the project
        /// and no other import is touched; the error is raised to the caller. Returns the new import's id.
        /// </summary>
        public static Task<int> ImportAsync(ParquetDataService parquet, string projectDirectory, string sourcePath,
            ProteomicsData data, List<RawFileInfo> runs, int? plateId)
        {
            var importRuns = ParquetDataService.SnapshotImportRuns(runs);
            return Task.Run(() => ImportCoreAsync(parquet, projectDirectory, sourcePath, data, importRuns, plateId));
        }

        /// <summary>
        /// <paramref name="fileName"/>, or the first of "name_1", "name_2" and so on that no file of the imports folder has and
        /// no import of the project names: a file may be gone from the folder while its import is still in the project, and
        /// its name stays taken.
        /// </summary>
        public static async Task<string> FreeImportNameAsync(ParquetDataService parquet, string importsDir, string fileName)
        {
            var namedByImports = new HashSet<string>(await parquet.GetAllImportedParquetFilesAsync(), StringComparer.OrdinalIgnoreCase);
            string name = fileName;
            for (int i = 1; File.Exists(Path.Combine(importsDir, name)) || namedByImports.Contains(name); i++)
                name = $"{Path.GetFileNameWithoutExtension(fileName)}_{i}{Path.GetExtension(fileName)}";
            return name;
        }

        private static async Task<int> ImportCoreAsync(ParquetDataService parquet, string projectDirectory, string sourcePath,
            ProteomicsData data, List<RawFileInfo> runs, int? plateId)
        {
            string importsDir = Path.Combine(projectDirectory, "imports");
            Directory.CreateDirectory(importsDir);
            string baseName = Path.GetFileNameWithoutExtension(sourcePath);
            string destName = await FreeImportNameAsync(parquet, importsDir, baseName + ".xlsx");
            string destPath = Path.Combine(importsDir, destName);
            File.Copy(sourcePath, destPath);

            try
            {
                var importInfo = new ParquetImportInfo
                {
                    PlateId = plateId ?? 0,
                    FileName = destName,
                    FileHash = string.Empty,
                    ImportTimestamp = DateTime.Now,
                    ProteinCount = data.TotalProteinGroups,
                    CellCount = data.TotalRawFiles,
                    ColumnMappingJson = ColumnMapping
                };
                PlateInfo? newPlate = plateId.HasValue ? null : new PlateInfo
                {
                    PlateName = baseName,
                    Description = "Excel gene-matrix import"
                };
                return await parquet.WriteGeneMatrixImportCoreAsync(importInfo, runs, data, newPlate);
            }
            catch
            {
                try { File.Delete(destPath); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                throw;
            }
        }
    }
}
