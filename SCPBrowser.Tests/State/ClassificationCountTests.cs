using Microsoft.Data.Sqlite;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.State;

/// <summary>
/// The status strip's "Classified N" is counted by the database: the same number the stored labels give, without
/// reading the labels, their class scores or their marker terms.
/// </summary>
public sealed class ClassificationCountTests : IDisposable
{
    private readonly string _folder = TestData.NewScratchFolder("classifiedcount");

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    /// <summary>
    /// A project with five runs, four of them labelled; two labelled runs share a name, which the stored labels count
    /// once (one label per run name).
    /// </summary>
    private async Task<string> ProjectAsync()
    {
        string path = Path.Combine(_folder, "project.db");
        var database = new ProjectDatabaseService(path);
        await database.CreateProjectAsync("Count", "");
        await database.EnsureCellTypeClassificationsTableExistsAsync();
        using (var connection = new SqliteConnection($"Data Source={path};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = @"
                INSERT INTO plates (project_id, plate_name) VALUES ((SELECT project_id FROM project_info LIMIT 1), 'Plate 1');
                INSERT INTO parquet_imports (plate_id, file_name, file_hash, import_timestamp, row_count, protein_count, cell_count, column_mapping)
                    VALUES (1, 'report.parquet', 'x', '2026-12-17', 0, 0, 5, '{}');
                INSERT INTO raw_files (import_id, plate_id, raw_file_name, biological_condition)
                    VALUES (1, 1, 'run1', 'A'), (1, 1, 'RUN1', 'A'), (1, 1, 'run3', 'B'), (1, 1, 'run3', 'B'), (1, 1, 'run5', 'B');
                INSERT INTO raw_file_cell_type_classifications
                    (raw_file_id, predicted_cell_type, composite_score, spearman_correlation, specificity_score, hypergeometric_pvalue, confidence, scorer_method)
                    VALUES (1, 'A', 0.9, 0.8, 0, 1, 0.9, 'Profile'), (2, 'A', 0.7, 0.6, 0, 1, 0.7, 'Profile'),
                           (3, 'B', 0.8, 0.7, 0, 1, 0.8, 'Profile'), (4, 'B', 0.6, 0.5, 0, 1, 0.6, 'Profile');";
            command.ExecuteNonQuery();
        }
        SqlitePools.Release(path);
        return path;
    }

    [Fact]
    public async Task TheCountIsTheNumberOfStoredLabels()
    {
        string path = await ProjectAsync();
        int labels = (await new CellTypeClassificationService(path).LoadCellTypeClassificationsAsync()).Count;
        int counted = await new ProjectDatabaseService(path).CountClassifiedRunsAsync();
        SqlitePools.Release(path);

        Assert.Equal(3, labels);   // run1 and RUN1 differ by case, run3 is counted once, run5 has no stored row
        Assert.Equal(labels, counted);
    }

    /// <summary>
    /// The count reads no class score: with the class-score table unreadable (columns missing), loading the labels
    /// fails while counting them does not.
    /// </summary>
    [Fact]
    public async Task TheCountReadsNoClassScore()
    {
        string path = await ProjectAsync();
        using (var connection = new SqliteConnection($"Data Source={path};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = $"DROP TABLE IF EXISTS {CellTypeClassificationService.ClassScoresTable}; " +
                                  $"CREATE TABLE {CellTypeClassificationService.ClassScoresTable} (raw_file_id INTEGER);";
            command.ExecuteNonQuery();
        }
        SqlitePools.Release(path);

        await Assert.ThrowsAnyAsync<Exception>(() => new CellTypeClassificationService(path).LoadCellTypeClassificationsAsync());
        int counted = await new ProjectDatabaseService(path).CountClassifiedRunsAsync();
        SqlitePools.Release(path);

        Assert.Equal(3, counted);
    }

    [Fact]
    public async Task AFailureInTheJoinStillSurfacesWhenTheClassificationTableExists()
    {
        string path = await ProjectAsync();
        using (var connection = new SqliteConnection($"Data Source={path};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "ALTER TABLE raw_files RENAME COLUMN raw_file_name TO unavailable";
            command.ExecuteNonQuery();
        }

        await Assert.ThrowsAsync<SqliteException>(() => new ProjectDatabaseService(path).CountClassifiedRunsAsync());
        SqlitePools.Release(path);
    }

    [Fact]
    public async Task AProjectWithNoClassificationTableCountsNone()
    {
        string path = Path.Combine(_folder, "empty.db");
        await new ProjectDatabaseService(path).CreateProjectAsync("Empty", "");
        using (var connection = new SqliteConnection($"Data Source={path};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "DROP TABLE IF EXISTS raw_file_cell_type_classifications";
            command.ExecuteNonQuery();
        }
        int counted = await new ProjectDatabaseService(path).CountClassifiedRunsAsync();
        SqlitePools.Release(path);

        Assert.Equal(0, counted);
    }
}
