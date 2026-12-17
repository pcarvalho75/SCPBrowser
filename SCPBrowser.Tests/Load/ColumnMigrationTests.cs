using Microsoft.Data.Sqlite;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Load;

/// <summary>
/// The columns a project gains when it is opened by a newer program are added only when missing, with the declarations
/// they always had; a column that is there is left alone, and a database that cannot be written says so instead of
/// passing for one that already has the column.
/// </summary>
public sealed class ColumnMigrationTests : IDisposable
{
    private readonly string _folder = TestData.NewScratchFolder("columnmigration");

    public void Dispose()
    {
        foreach (string file in Directory.Exists(_folder) ? Directory.GetFiles(_folder) : [])
            File.SetAttributes(file, FileAttributes.Normal);
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    /// <summary>Every column added by a migration at open: table, column, type, NOT NULL, default.</summary>
    private static readonly (string Table, string Column, string Type, bool NotNull, string? Default)[] Migrated =
    [
        ("marker_class_genes", "enabled", "INTEGER", true, "1"),
        ("marker_classes", "enabled", "INTEGER", true, "1"),
        ("isolated_cells", "image_x", "REAL", false, null),
        ("isolated_cells", "image_y", "REAL", false, null),
        ("isolated_cells", "n_objects", "INTEGER", false, null),
        ("isolated_cells", "blob_count", "INTEGER", false, null),
        ("isolated_cells", "review_status", "TEXT", false, null),
        ("isolated_cells", "review_note", "TEXT", false, null),
        ("cellenone_runs", "ejection_bound", "INTEGER", false, null),
        ("cellenone_runs", "sedimentation_bound", "INTEGER", false, null),
        ("excluded_runs", "exclusion_reason", "TEXT", false, null),
        ("raw_file_cell_type_classifications", "confidence", "REAL", true, "0.0"),
        ("raw_file_cell_type_classifications", "scorer_method", "TEXT", true, "'Standard'"),
        ("protein_annotations", "source", "TEXT", false, null),
    ];

    private static void Execute(string project, string sql)
    {
        using var connection = new SqliteConnection($"Data Source={project};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    /// <summary>Every column of every table, as name, type, NOT NULL and default.</summary>
    private static List<string> Schema(string project)
    {
        var rows = new List<string>();
        using var connection = new SqliteConnection($"Data Source={project};Pooling=False;Mode=ReadOnly");
        connection.Open();
        var tables = new List<string>();
        using (var list = connection.CreateCommand())
        {
            list.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%' ORDER BY name";
            using var reader = list.ExecuteReader();
            while (reader.Read()) tables.Add(reader.GetString(0));
        }
        foreach (string table in tables)
        {
            using var info = connection.CreateCommand();
            info.CommandText = $"PRAGMA table_info({table})";
            using var reader = info.ExecuteReader();
            while (reader.Read())
                rows.Add($"{table}.{reader.GetString(1)} {reader.GetString(2)} {(reader.GetInt64(3) == 1 ? "NOT NULL" : "NULL")} {(reader.IsDBNull(4) ? "-" : reader.GetString(4))}");
        }
        return rows;
    }

    /// <summary>Runs every migration of a project open that adds columns.</summary>
    private static async Task MigrateAsync(string project)
    {
        var database = new ProjectDatabaseService(project);
        await database.EnsureMarkerClassesTablesExistAsync();
        await database.EnsureCellenOneTablesExistAsync();
        await database.EnsureCellTypeClassificationsTableExistsAsync();
        await database.EnsureExcludedRunsTableExistsAsync();
        await database.MigrateProteinAnnotationsAddSourceColumnAsync();
        SqlitePools.Release(project);
    }

    /// <summary>A project as an older program left it: every table there, without the columns the migrations add.</summary>
    private async Task<string> OlderProjectAsync()
    {
        string project = Path.Combine(_folder, "project.db");
        await new ProjectDatabaseService(project).CreateProjectAsync("older", "");
        await MigrateAsync(project);
        foreach (var (table, column, _, _, _) in Migrated)
            Execute(project, $"ALTER TABLE {table} DROP COLUMN {column}");
        return project;
    }

    [Fact]
    public async Task EachMissingColumnIsAddedAsDeclaredBeforeAndAColumnThereIsLeftAlone()
    {
        string project = await OlderProjectAsync();
        Assert.DoesNotContain(Schema(project), row => Migrated.Any(m => row.StartsWith($"{m.Table}.{m.Column} ")));

        await MigrateAsync(project);
        var migrated = Schema(project);
        foreach (var (table, column, type, notNull, dflt) in Migrated)
            Assert.Contains($"{table}.{column} {type} {(notNull ? "NOT NULL" : "NULL")} {dflt ?? "-"}", migrated);

        // A second open finds every column there and changes nothing.
        await MigrateAsync(project);
        Assert.Equal(migrated, Schema(project));
    }

    [Fact]
    public async Task ADatabaseThatCannotBeWrittenReportsItInsteadOfPassingForMigrated()
    {
        string project = await OlderProjectAsync();
        File.SetAttributes(project, FileAttributes.ReadOnly);

        var error = await Record.ExceptionAsync(() => new ProjectDatabaseService(project).EnsureCellTypeClassificationsTableExistsAsync());
        SqlitePools.Release(project);

        var sqlite = Assert.IsType<SqliteException>(error);
        Assert.Equal(8, sqlite.SqliteErrorCode);   // SQLITE_READONLY: the column could not be added
        Assert.DoesNotContain(Schema(project), row => row.StartsWith("raw_file_cell_type_classifications.scorer_method "));
    }

    [Fact]
    public async Task ADatabaseThatCannotBeWrittenOpensWhenItHasEveryColumn()
    {
        string project = Path.Combine(_folder, "project.db");
        await new ProjectDatabaseService(project).CreateProjectAsync("current", "");
        await MigrateAsync(project);
        var before = Schema(project);
        File.SetAttributes(project, FileAttributes.ReadOnly);

        // Nothing is missing, so nothing is written: the migrations read the schema and leave it.
        await MigrateAsync(project);

        Assert.Equal(before, Schema(project));
    }
}
