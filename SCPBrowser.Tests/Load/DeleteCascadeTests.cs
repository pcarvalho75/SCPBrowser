using Microsoft.Data.Sqlite;
using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.Views;

namespace SCPBrowser.Tests.Load;

/// <summary>
/// Deleting an import or a condition leaves no cellenONE cell linked to a run that is gone and no saved k-means label
/// of such a run, and keeps those of the runs that stay.
/// </summary>
public sealed class DeleteCascadeTests
{
    private static long Scalar(string project, string sql)
    {
        using var connection = new SqliteConnection($"Data Source={project};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(command.ExecuteScalar());
    }

    private static void Execute(string project, string sql)
    {
        using var connection = new SqliteConnection($"Data Source={project};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    /// <summary>Rows of either table that point at a run the project no longer has: the query of the check.</summary>
    private static (long Links, long Labels) Dangling(string project) => (
        Scalar(project, "SELECT COUNT(*) FROM isolated_cells WHERE raw_file_id IS NOT NULL AND raw_file_id NOT IN (SELECT raw_file_id FROM raw_files)"),
        Scalar(project, "SELECT COUNT(*) FROM kmeans_clusters WHERE run_name NOT IN (SELECT raw_file_name FROM raw_files)"));

    /// <summary>
    /// A project with two imports: r1 and r2 (condition A) in import 1, r3 (A) and r4 (B) in import 2; one cellenONE
    /// cell linked to each run and a k-means label for each run. Returns the path and import 1's id.
    /// </summary>
    private static async Task<(string Project, int FirstImport)> ProjectAsync(bool withCellsAndLabels = true)
    {
        string project = Path.Combine(TestData.NewScratchFolder("deletecascade"), "project.db");
        var db = new ProjectDatabaseService(project);
        await db.CreateProjectAsync("delete cascade", "");
        int plate = await new PlateService(project).CreatePlateAsync(new PlateInfo { PlateName = "Plate 1" });
        var first = await SyntheticReport.StoreImportAsync(project, "one.parquet", plate,
            new Dictionary<string, int> { ["r1"] = plate, ["r2"] = plate });
        await SyntheticReport.StoreImportAsync(project, "two.parquet", plate,
            new Dictionary<string, int> { ["r3"] = plate, ["r4"] = plate });
        Execute(project, "UPDATE raw_files SET biological_condition = CASE raw_file_name WHEN 'r4' THEN 'B' ELSE 'A' END");

        if (withCellsAndLabels)
        {
            await db.EnsureCellenOneTablesExistAsync();
            Execute(project, $"INSERT INTO cellenone_runs (cellenone_run_id, plate_id) VALUES (1, {plate})");
            Execute(project, @"INSERT INTO isolated_cells (cellenone_run_id, plate_id, drop_no, target_well, raw_file_id, link_method, link_confidence)
                               SELECT 1, plate_id, raw_file_id, 'A' || raw_file_id, raw_file_id, 'name', 0.9 FROM raw_files");
            await db.SaveKMeansAssignmentsAsync(new Dictionary<string, int> { ["r1"] = 0, ["r2"] = 1, ["r3"] = 0, ["r4"] = 1 }, 2, "PCA");
        }
        int firstImport = (int)Scalar(project, $"SELECT import_id FROM raw_files WHERE raw_file_id = {first[0].RawFileId}");
        return (project, firstImport);
    }

    [Fact]
    public async Task DeletingAnImportLeavesNoLinkOrLabelOfItsRuns()
    {
        var (project, firstImport) = await ProjectAsync();

        await new ParquetDataService(project).DeleteParquetImportByIdAsync(firstImport);

        Assert.Equal((0L, 0L), Dangling(project));
        // The cells of the deleted runs stay, unlinked; the runs that stay keep their links and labels.
        Assert.Equal(4, Scalar(project, "SELECT COUNT(*) FROM isolated_cells"));
        Assert.Equal(2, Scalar(project, "SELECT COUNT(*) FROM isolated_cells WHERE raw_file_id IS NOT NULL"));
        Assert.Equal(2, Scalar(project, "SELECT COUNT(*) FROM isolated_cells WHERE raw_file_id IS NULL AND link_method IS NULL AND link_confidence IS NULL"));
        Assert.Equal(2, Scalar(project, "SELECT COUNT(*) FROM kmeans_clusters WHERE run_name IN ('r3', 'r4')"));
    }

    [Fact]
    public async Task DeletingAConditionLeavesNoLinkOrLabelOfItsRuns()
    {
        var (project, _) = await ProjectAsync();

        await new ParquetDataService(project).DeleteConditionCascadeAsync("B");

        Assert.Equal((0L, 0L), Dangling(project));
        Assert.Equal(3, Scalar(project, "SELECT COUNT(*) FROM isolated_cells WHERE raw_file_id IS NOT NULL"));
        Assert.Equal(3, Scalar(project, "SELECT COUNT(*) FROM kmeans_clusters"));
    }

    [Fact]
    public async Task AProjectWithoutTheseTablesStillDeletes()
    {
        var (project, firstImport) = await ProjectAsync(withCellsAndLabels: false);
        bool hadKMeans = Scalar(project, "SELECT COUNT(*) FROM sqlite_master WHERE name = 'kmeans_clusters'") > 0;

        await new ParquetDataService(project).DeleteParquetImportByIdAsync(firstImport);
        await new ParquetDataService(project).DeleteConditionCascadeAsync("B");

        Assert.False(hadKMeans);
        Assert.Equal(1, Scalar(project, "SELECT COUNT(*) FROM raw_files"));
    }
    /// <summary>
    /// A second import of the runs r1 and r2 under the same names, written as the import dialog writes a re-import
    /// before it removes the import it replaces. Two runs of one name can stand side by side only in a project whose
    /// run names were never made unique (an older project that held duplicates, where the unique index is not
    /// created), so the index is dropped first. Returns the new import's id.
    /// </summary>
    private static async Task<int> WriteReplacementAsync(string project)
    {
        Execute(project, "DROP INDEX IF EXISTS idx_raw_files_name_unique");
        int plate = (int)Scalar(project, "SELECT MIN(plate_id) FROM plates");
        var rows = await SyntheticReport.StoreImportAsync(project, "one-again.parquet", plate,
            new Dictionary<string, int> { ["r1"] = plate, ["r2"] = plate });
        return (int)Scalar(project, $"SELECT import_id FROM raw_files WHERE raw_file_id = {rows[0].RawFileId}");
    }

    [Fact]
    public async Task AReimportedRunDoesNotKeepTheLabelOfTheRunItReplaced()
    {
        var (project, firstImport) = await ProjectAsync();
        await WriteReplacementAsync(project);

        // The re-import succeeded: the import it replaces goes.
        await new ParquetDataService(project).DeleteParquetImportByIdAsync(firstImport);

        Assert.Equal((0L, 0L), Dangling(project));
        Assert.Equal(0, Scalar(project, "SELECT COUNT(*) FROM kmeans_clusters WHERE run_name IN ('r1', 'r2')"));
        Assert.Equal(2, Scalar(project, "SELECT COUNT(*) FROM kmeans_clusters WHERE run_name IN ('r3', 'r4')"));
    }

    [Fact]
    public async Task AFailedReimportTakingItsRowsAwayKeepsTheLabelsOfTheRunsThatStay()
    {
        var (project, _) = await ProjectAsync();
        int replacement = await WriteReplacementAsync(project);

        // The re-import failed after writing its rows: they are taken away again, the original import stays.
        await new ParquetDataService(project).DeleteParquetImportByIdAsync(replacement);

        Assert.Equal((0L, 0L), Dangling(project));
        Assert.Equal(4, Scalar(project, "SELECT COUNT(*) FROM kmeans_clusters"));
    }

    [Fact]
    public async Task ADeleteAlsoClearsALabelLeftBehindByAnEarlierVersion()
    {
        var (project, _) = await ProjectAsync();
        Execute(project, "INSERT INTO kmeans_clusters (run_name, cluster_id, cluster_label, k, basis) VALUES ('gone', 0, 'Cluster 1', 2, 'PCA')");

        await new ParquetDataService(project).DeleteConditionCascadeAsync("B");

        Assert.Equal((0L, 0L), Dangling(project));
    }
}
