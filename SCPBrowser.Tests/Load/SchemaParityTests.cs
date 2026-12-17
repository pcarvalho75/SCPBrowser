using Microsoft.Data.Sqlite;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Load;

/// <summary>
/// A project created now and an older one brought up to date when it opens have the same schema: every table the open
/// adds is defined once, for both.
/// </summary>
public sealed class SchemaParityTests : IDisposable
{
    private readonly string _folder = TestData.NewScratchFolder("schemaparity");

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    /// <summary>The tables a project gets at creation that an older project gains at open.</summary>
    private static readonly string[] AddedAtOpen =
    [
        "project_settings", "protein_annotations", "raw_file_cell_type_classifications", "excluded_runs",
        "cell_type_key_markers", "protein_contaminants", "kmeans_clusters",
    ];

    /// <summary>What a project open, and first use, make sure of.</summary>
    private static async Task MigrateAsync(string project)
    {
        var database = new ProjectDatabaseService(project);
        await database.GetSettingAsync("any");
        await database.EnsureMarkerClassesTablesExistAsync();
        await database.EnsureCellenOneTablesExistAsync();
        await database.EnsureCellTypeClassificationsTableExistsAsync();
        await database.EnsureExcludedRunsTableExistsAsync();
        await database.EnsureProteinAnnotationsTableExistsAsync();
        await database.MigrateProteinAnnotationsAddSourceColumnAsync();
        await database.EnsureKeyMarkersTableExistsAsync();
        await database.EnsurePriorsTableExistsAsync();
        await database.EnsureProteinContaminantsTableExistsAsync();
        await database.EnsureKMeansClustersTableExistsAsync();
        SqlitePools.Release(project);
    }

    /// <summary>Every table and index as SQLite stores it (its CREATE statement, white space made single).</summary>
    private static List<string> Schema(string project)
    {
        var rows = new List<string>();
        using var connection = new SqliteConnection($"Data Source={project};Pooling=False;Mode=ReadOnly");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT type, name, sql FROM sqlite_master WHERE name NOT LIKE 'sqlite_%' ORDER BY type, name";
        using var reader = command.ExecuteReader();
        while (reader.Read())
            rows.Add($"{reader.GetString(0)} {reader.GetString(1)}: " +
                     (reader.IsDBNull(2) ? "" : string.Join(' ', reader.GetString(2).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))));
        return rows;
    }

    [Fact]
    public async Task ANewProjectAndAnOlderOneBroughtUpToDateHaveTheSameSchema()
    {
        string fresh = Path.Combine(_folder, "new.db");
        await new ProjectDatabaseService(fresh).CreateProjectAsync("new", "");
        await MigrateAsync(fresh);

        // An older project: the same project without the tables an open adds.
        string older = Path.Combine(_folder, "older.db");
        await new ProjectDatabaseService(older).CreateProjectAsync("older", "");
        SqlitePools.Release(older);
        using (var connection = new SqliteConnection($"Data Source={older};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = string.Join(' ', AddedAtOpen.Select(t => $"DROP TABLE IF EXISTS {t};"));
            command.ExecuteNonQuery();
        }
        Assert.DoesNotContain(Schema(older), row => AddedAtOpen.Any(t => row.StartsWith($"table {t}:")));
        await MigrateAsync(older);

        Assert.Equal(Schema(fresh), Schema(older));
    }
}
