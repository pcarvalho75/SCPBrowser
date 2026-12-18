using Microsoft.Data.Sqlite;
using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.Views;

namespace SCPBrowser.Tests.Load;

/// <summary>
/// An import's record: its unused row count defaults to 0 in a new project and is still written for an older one; and the
/// imports a condition's delete leaves empty are the same in its preview and in the delete.
/// </summary>
public sealed class ImportRecordTests : IDisposable
{
    private readonly string _folder = TestData.NewScratchFolder("importrecord");

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static void Execute(string project, string sql)
    {
        using var connection = new SqliteConnection($"Data Source={project};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static string? Scalar(string project, string sql)
    {
        using var connection = new SqliteConnection($"Data Source={project};Pooling=False;Mode=ReadOnly");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToString(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
    }

    private async Task<(string Project, int Plate)> ProjectAsync()
    {
        string project = Path.Combine(_folder, "project.db");
        await new ProjectDatabaseService(project).CreateProjectAsync("records", "");
        int plate = await new PlateService(project).CreatePlateAsync(new PlateInfo { PlateName = "Plate 1" });
        SqlitePools.Release(project);
        return (project, plate);
    }

    [Fact]
    public async Task ANewProjectsRowCountDefaultsToZeroAndAnOlderProjectStillTakesAnImport()
    {
        var (project, plate) = await ProjectAsync();
        Assert.Equal("0", Scalar(project, "SELECT dflt_value FROM pragma_table_info('parquet_imports') WHERE name = 'row_count'"));

        // An older project: the same column, NOT NULL with no default.
        Execute(project, @"PRAGMA foreign_keys = OFF; DROP TABLE parquet_imports;
            CREATE TABLE parquet_imports (import_id INTEGER PRIMARY KEY AUTOINCREMENT, plate_id INTEGER NOT NULL,
                file_name TEXT NOT NULL, file_hash TEXT NOT NULL, import_timestamp TEXT NOT NULL, row_count INTEGER NOT NULL,
                protein_count INTEGER NOT NULL, cell_count INTEGER NOT NULL, column_mapping TEXT NOT NULL,
                FOREIGN KEY (plate_id) REFERENCES plates(plate_id));");
        int id = await new ParquetDataService(project).InsertParquetImportAsync(new ParquetImportInfo
        {
            PlateId = plate, FileName = "a.parquet", FileHash = "h", ImportTimestamp = DateTime.Now, ColumnMappingJson = "{}",
        });
        SqlitePools.Release(project);
        Assert.Equal("0", Scalar(project, $"SELECT row_count FROM parquet_imports WHERE import_id = {id}"));
    }

    [Fact]
    public async Task AProjectWithARowCountDefaultUsesItForAnImport()
    {
        var (project, plate) = await ProjectAsync();
        Execute(project, @"PRAGMA foreign_keys = OFF; DROP TABLE parquet_imports;
            CREATE TABLE parquet_imports (import_id INTEGER PRIMARY KEY AUTOINCREMENT, plate_id INTEGER NOT NULL,
                file_name TEXT NOT NULL, file_hash TEXT NOT NULL, import_timestamp TEXT NOT NULL,
                row_count INTEGER NOT NULL DEFAULT 7, protein_count INTEGER NOT NULL, cell_count INTEGER NOT NULL,
                column_mapping TEXT NOT NULL, FOREIGN KEY (plate_id) REFERENCES plates(plate_id));");
        int id = await new ParquetDataService(project).InsertParquetImportAsync(new ParquetImportInfo
        {
            PlateId = plate, FileName = "a.parquet", FileHash = "h", ImportTimestamp = DateTime.Now, ColumnMappingJson = "{}",
        });
        SqlitePools.Release(project);
        Assert.Equal("7", Scalar(project, $"SELECT row_count FROM parquet_imports WHERE import_id = {id}"));
    }

    [Fact]
    public async Task ADeletesPreviewAndTheDeleteTakeTheSameEmptiedImports()
    {
        var (project, plate) = await ProjectAsync();
        // Import 1 holds only condition A; import 2 holds A and B; import 3 only B.
        await SyntheticReport.StoreImportAsync(project, "one.parquet", plate, new Dictionary<string, int> { ["r1"] = plate, ["r2"] = plate });
        await SyntheticReport.StoreImportAsync(project, "two.parquet", plate, new Dictionary<string, int> { ["r3"] = plate, ["r4"] = plate });
        await SyntheticReport.StoreImportAsync(project, "three.parquet", plate, new Dictionary<string, int> { ["r5"] = plate });
        Execute(project, "UPDATE raw_files SET biological_condition = CASE WHEN raw_file_name IN ('r1', 'r2', 'r3') THEN 'A' ELSE 'B' END");
        SqlitePools.Release(project);
        int one = int.Parse(Scalar(project, "SELECT import_id FROM parquet_imports WHERE file_name = 'one.parquet'")!);
        var service = new ParquetDataService(project);

        var preview = await service.GetConditionStatsAsync("A");
        var deleted = await service.DeleteConditionCascadeAsync("A");
        SqlitePools.Release(project);

        Assert.Equal([one], preview.OrphanImportIdsAfterDelete);
        Assert.Equal(1, deleted.DeletedOrphanImports);
        Assert.Equal("two.parquet,three.parquet", Scalar(project, "SELECT group_concat(file_name) FROM (SELECT file_name FROM parquet_imports ORDER BY import_id)"));
    }
}
