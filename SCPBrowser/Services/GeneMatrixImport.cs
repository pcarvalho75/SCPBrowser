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
        /// Copies <paramref name="sourcePath"/> into the project's imports folder under a name that no file there has and
        /// no import of the project names, then writes the import in one transaction: a new plate named after the file
        /// when <paramref name="plateId"/> is null, the import record, <paramref name="runs"/> and their quantities from
        /// <paramref name="data"/>. If anything fails, the copy is deleted, nothing of the import stays in the project
        /// and no other import is touched; the error is raised to the caller. Returns the new import's id.
        /// </summary>
        public static async Task<int> ImportAsync(ParquetDataService parquet, string projectDirectory, string sourcePath,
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
                    ColumnMappingJson = "{\"source\":\"xlsx-gene-matrix\"}"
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
