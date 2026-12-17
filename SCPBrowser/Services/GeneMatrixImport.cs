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
        /// The column mapping an import of this program records. "repeatedGenes":"summed" says the rows of a gene that
        /// has more than one row were added together in its stored quantities; an import recorded without it kept the last
        /// row's value, and its file is read that way until it is imported again.
        /// </summary>
        public const string ColumnMapping = "{\"source\":\"xlsx-gene-matrix\",\"repeatedGenes\":\"summed\"}";

        /// <summary>Whether an import with this recorded column mapping added the rows of a repeated gene together.</summary>
        public static bool SumsRepeatedRows(string? columnMapping)
        {
            if (string.IsNullOrWhiteSpace(columnMapping))
                return false;
            try
            {
                using var json = System.Text.Json.JsonDocument.Parse(columnMapping);
                return json.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object
                    && json.RootElement.TryGetProperty("repeatedGenes", out var rule)
                    && rule.ValueKind == System.Text.Json.JsonValueKind.String
                    && rule.GetString() == "summed";
            }
            catch (System.Text.Json.JsonException)
            {
                return false;
            }
        }

        /// <summary>
        /// What the user is told when the project's Excel matrix repeats genes that its import kept at the last row's
        /// value: which genes (the first 20, then a count), that the project keeps that reading, and how to add the rows.
        /// </summary>
        public static string KeptReadingMessage(IReadOnlyList<string> genes) =>
            $"{genes.Count} gene(s) have more than one row in this project's Excel matrix. The project keeps the values it "
            + "was imported with (the last row's), so that every view and the stored quantities agree. Import the file "
            + "again to add the rows of each gene together:\n\n"
            + string.Join(", ", genes.Take(20))
            + (genes.Count > 20 ? $", and {genes.Count - 20} more." : ".");

        /// <summary>
        /// Copies <paramref name="sourcePath"/> into the project's imports folder under a name that no file there has and
        /// no import of the project names, then writes the import in one transaction: a new plate named after the file
        /// when <paramref name="plateId"/> is null, the import record, <paramref name="runs"/> and their quantities from
        /// <paramref name="data"/>. If anything fails, the copy is deleted, nothing of the import stays in the project
        /// and no other import is touched; the error is raised to the caller. Returns the new import's id.
        /// </summary>
        public static Task<int> ImportAsync(ParquetDataService parquet, string projectDirectory, string sourcePath,
            ProteomicsData data, List<RawFileInfo> runs, int? plateId) =>
            // The whole import, the copy of the file included, runs on the thread pool: the screen stays free.
            Task.Run(() => ImportCoreAsync(parquet, projectDirectory, sourcePath, data, runs, plateId));

        private static async Task<int> ImportCoreAsync(ParquetDataService parquet, string projectDirectory, string sourcePath,
            ProteomicsData data, List<RawFileInfo> runs, int? plateId)
        {
            string importsDir = Path.Combine(projectDirectory, "imports");
            Directory.CreateDirectory(importsDir);
            // A file of an import may be gone from the folder while the import is still in the project: its name stays taken.
            var namedByImports = new HashSet<string>(await parquet.GetAllImportedParquetFilesAsync(), StringComparer.OrdinalIgnoreCase);
            string baseName = Path.GetFileNameWithoutExtension(sourcePath);
            string destName = baseName + ".xlsx";
            int dedupe = 1;
            while (File.Exists(Path.Combine(importsDir, destName)) || namedByImports.Contains(destName))
                destName = $"{baseName}_{dedupe++}.xlsx";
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
                    RowCount = data.ProteinQuantMatrix.Count,
                    ProteinCount = data.TotalProteinGroups,
                    CellCount = data.TotalRawFiles,
                    ColumnMappingJson = ColumnMapping
                };
                PlateInfo? newPlate = plateId.HasValue ? null : new PlateInfo
                {
                    PlateName = baseName,
                    Description = "Excel gene-matrix import"
                };
                return await parquet.WriteGeneMatrixImportAsync(importInfo, runs, data, newPlate);
            }
            catch
            {
                try { File.Delete(destPath); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                throw;
            }
        }
    }
}
