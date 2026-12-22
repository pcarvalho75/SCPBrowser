using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.Load;
using SCPBrowser.Tests.State;

namespace SCPBrowser.Tests.Orion;

/// <summary>
/// An import's record knows the search engine that made its file, the engine's version and the options the file was read
/// with. A project of the last release gains those columns when it opens, with engine DIA-NN, and nothing else changes.
/// </summary>
[Collection(TimingLogCollection.Name)] // serial with the other tests that open the main window
public sealed class ImportEngineRecordTests : IDisposable
{
    private readonly string _folder = TestData.NewScratchFolder("importengine");

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static readonly string[] EngineColumns = ["engine", "engine_version", "import_options"];

    // The import record as release 1.0.0.22 created it (read from that release's projects).
    private const string ReleaseImportsTable = @"PRAGMA foreign_keys = OFF; DROP TABLE parquet_imports;
        CREATE TABLE parquet_imports (import_id INTEGER PRIMARY KEY AUTOINCREMENT, plate_id INTEGER NOT NULL,
            file_name TEXT NOT NULL, file_hash TEXT NOT NULL, import_timestamp TEXT NOT NULL, row_count INTEGER NOT NULL,
            protein_count INTEGER NOT NULL, cell_count INTEGER NOT NULL, column_mapping TEXT NOT NULL,
            FOREIGN KEY (plate_id) REFERENCES plates(plate_id));";

    private static void Execute(string project, string sql)
    {
        using var connection = new SqliteConnection($"Data Source={project};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    /// <summary>Every row of <paramref name="sql"/>, its values as invariant text ("null" for none), one line per row.</summary>
    private static List<string> Rows(string project, string sql)
    {
        var rows = new List<string>();
        using var connection = new SqliteConnection($"Data Source={project};Pooling=False;Mode=ReadOnly");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        using var reader = command.ExecuteReader();
        while (reader.Read())
            rows.Add(string.Join('|', Enumerable.Range(0, reader.FieldCount)
                .Select(i => reader.IsDBNull(i) ? "null" : Convert.ToString(reader.GetValue(i), CultureInfo.InvariantCulture))));
        return rows;
    }

    /// <summary>The declaration of each engine column as SQLite reports it: name, type, not-null flag and default.</summary>
    private static List<string> EngineColumnDeclarations(string project) =>
        Rows(project, "SELECT name, type, \"notnull\", dflt_value FROM pragma_table_info('parquet_imports') " +
                      $"WHERE name IN ({string.Join(", ", EngineColumns.Select(c => $"'{c}'"))}) ORDER BY cid");

    private async Task<(string Project, int Plate)> ProjectAsync(string name)
    {
        string project = Path.Combine(_folder, name + ".db");
        await new ProjectDatabaseService(project).CreateProjectAsync(name, "");
        int plate = await new PlateService(project).CreatePlateAsync(new PlateInfo { PlateName = "Plate 1" });
        SqlitePools.Release(project);
        return (project, plate);
    }

    private static readonly ImportOptions Options = new()
    {
        ProteinQuantity = ImportOptions.ProteinGroupQuantity,
        ExcludeParallaxAdded = true,
        PrecursorQ = 0.005,
        ProteinQ = 0.01,
        SearchQLimit = 0.01,
    };

    [Fact]
    public async Task ANewImportRecordsItsEngineTheEnginesVersionAndItsOptions()
    {
        var (project, plate) = await ProjectAsync("new");
        var service = new ParquetDataService(project);
        int orion = await service.InsertParquetImportAsync(new ParquetImportInfo
        {
            PlateId = plate, FileName = "cells.orn", FileHash = "h1", ImportTimestamp = new DateTime(2026, 12, 18, 9, 0, 0),
            ColumnMappingJson = "{}", Engine = SearchEngines.Orion, EngineVersion = "1.0.0.9", ImportOptionsJson = Options.ToJson(),
        });
        int diann = await service.InsertParquetImportAsync(new ParquetImportInfo
        {
            PlateId = plate, FileName = "report.parquet", FileHash = "h2", ImportTimestamp = new DateTime(2026, 12, 18, 10, 0, 0),
            ColumnMappingJson = "{}",
        });
        var records = await service.GetImportRecordsAsync();
        SqlitePools.Release(project);

        // The stored text, as a reopen and any other reader of the record find it.
        Assert.Equal(
            [
                $"{orion}|Orion|1.0.0.9|" +
                "{\"protein_quantity\":\"protein_group_quantity\",\"exclude_parallax_added\":true,\"precursor_q\":0.005,\"protein_q\":0.01,\"search_q_limit\":0.01}",
                $"{diann}|DIA-NN|null|null",
            ],
            Rows(project, "SELECT import_id, engine, engine_version, import_options FROM parquet_imports ORDER BY import_id"));

        Assert.Equal(["cells.orn", "report.parquet"], records.Select(r => r.FileName));
        Assert.Equal([SearchEngines.Orion, SearchEngines.DiaNn], records.Select(r => r.Engine));
        Assert.Equal(["1.0.0.9", null], records.Select(r => r.EngineVersion));
        Assert.Equal(Options, ImportOptions.FromJson(records[0].ImportOptionsJson));
        Assert.Null(ImportOptions.FromJson(records[1].ImportOptionsJson));
        Assert.Equal([plate, plate], records.Select(r => r.PlateId));
        Assert.Equal(new DateTime(2026, 12, 18, 9, 0, 0), records[0].ImportTimestamp);
    }

    [Fact]
    public async Task ARunRegisteredByTwoImportsIsNamedWithTheSearchResultImportedTwice()
    {
        var (project, plate) = await ProjectAsync("twice");
        var service = new ParquetDataService(project);
        foreach (string file in new[] { "a.orn", "b.orn" })
        {
            int import = await service.InsertParquetImportAsync(new ParquetImportInfo
            {
                PlateId = plate, FileName = file, FileHash = file, ImportTimestamp = DateTime.Now, ColumnMappingJson = "{}",
                Engine = SearchEngines.Orion,
            });
            await service.InsertRawFilesAsync(import, [new RawFileInfo { RawFileName = "Cell_01", PlateId = plate }]);
        }

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => service.GetRawFileNameToIdMappingAsync());
        SqlitePools.Release(project);

        Assert.Equal("1 run name(s) are registered more than once in this project: Cell_01. This happens when the same search " +
                     "result was imported twice. Delete the duplicate import before continuing (Utils ▸ Project Browser ▸ Plate Data, " +
                     "\"Delete import...\" beside it): while it exists, per-run counts " +
                     "and cell-type classifications cannot be attributed to a single run unambiguously.", refused.Message);
    }

    [Fact]
    public void OptionsThatAreNotTheRecordsJsonAreRefused()
    {
        Assert.Null(ImportOptions.FromJson(null));
        Assert.Null(ImportOptions.FromJson(" "));
        Assert.Equal(new ImportOptions(), ImportOptions.FromJson("{}"));
        Assert.ThrowsAny<JsonException>(() => ImportOptions.FromJson("not json"));
    }

    [Fact]
    public async Task AnImportRecordOfTheLastReleaseGainsEngineDiannWhenTheOpenListsItAndKeepsEverythingElse()
    {
        var (fresh, _) = await ProjectAsync("fresh");
        var (project, plate) = await ProjectAsync("older");
        Execute(project, ReleaseImportsTable + $@"
            INSERT INTO parquet_imports (plate_id, file_name, file_hash, import_timestamp, row_count, protein_count, cell_count, column_mapping)
            VALUES ({plate}, 'b.parquet', 'hb', '2025-06-02T10:00:00.0000000', 0, 2900, 40, '{{""RawFileColumn"":""Run""}}'),
                   ({plate}, 'a.xlsx', 'ha', '2025-06-01T10:00:00.0000000', 3008, 3008, 113, '{{""source"":""xlsx-gene-matrix""}}');");
        const string Release = "SELECT import_id, plate_id, file_name, file_hash, import_timestamp, row_count, protein_count, cell_count, column_mapping " +
                               "FROM parquet_imports ORDER BY import_id";
        var before = Rows(project, Release);
        Assert.Empty(EngineColumnDeclarations(project));

        var listed = await new ParquetDataService(project).GetAllImportedParquetFilesAsync();
        SqlitePools.Release(project);

        Assert.Equal(["a.xlsx", "b.parquet"], listed);                       // the open's list, oldest first, as before
        Assert.Equal(before, Rows(project, Release));                         // nothing else changed
        Assert.Equal(["DIA-NN|null|null", "DIA-NN|null|null"],
            Rows(project, "SELECT engine, engine_version, import_options FROM parquet_imports ORDER BY import_id"));
        Assert.Equal(EngineColumnDeclarations(fresh), EngineColumnDeclarations(project));   // declared as a new project declares them
        Assert.Equal(3, EngineColumnDeclarations(project).Count);

        // A second open adds nothing, and an import into the upgraded project records its engine.
        await new ParquetDataService(project).GetAllImportedParquetFilesAsync();
        int orion = await new ParquetDataService(project).InsertParquetImportAsync(new ParquetImportInfo
        {
            PlateId = plate, FileName = "c.orn", FileHash = "hc", ImportTimestamp = DateTime.Now, ColumnMappingJson = "{}",
            Engine = SearchEngines.Orion, EngineVersion = "1.0.0.9", ImportOptionsJson = Options.ToJson(),
        });
        var records = await new ParquetDataService(project).GetImportRecordsAsync();
        SqlitePools.Release(project);
        Assert.Equal(3, EngineColumnDeclarations(project).Count);
        Assert.Equal(["a.xlsx|DIA-NN", "b.parquet|DIA-NN", "c.orn|Orion"], records.Select(r => $"{r.FileName}|{r.Engine}"));
        Assert.Equal(Options, ImportOptions.FromJson(records.Single(r => r.ImportId == orion).ImportOptionsJson));
    }

    [Fact]
    public async Task AnImportWrittenIntoAProjectOfTheLastReleaseRecordsItsEngine()
    {
        // The import write itself brings the record up to date, whichever path reaches it first.
        var (project, plate) = await ProjectAsync("older");
        Execute(project, ReleaseImportsTable);
        int id = await new ParquetDataService(project).InsertParquetImportAsync(new ParquetImportInfo
        {
            PlateId = plate, FileName = "c.orn", FileHash = "hc", ImportTimestamp = DateTime.Now, ColumnMappingJson = "{}",
            Engine = SearchEngines.Orion, EngineVersion = "1.0.0.9",
        });
        SqlitePools.Release(project);
        Assert.Equal([$"{id}|Orion|1.0.0.9|null"], Rows(project, "SELECT import_id, engine, engine_version, import_options FROM parquet_imports"));
    }

    /// <summary>
    /// Copies of the projects release 1.0.0.22 wrote open through the hidden main window: every import is DIA-NN's, the
    /// record keeps its values, and the numbers the release wrote (written.json beside them) are what the project holds.
    /// </summary>
    [ReleaseProjectsFact]
    [Trait(TestCategory.Name, TestCategory.Slow)]
    public async Task ProjectsOfTheLastReleaseOpenWithEngineDiannAndTheirNumbers()
    {
        using var written = JsonDocument.Parse(File.ReadAllText(TestData.RequireFile(ReleaseProjectsFactAttribute.Folder, "written.json")));
        foreach (string name in new[] { "profile", "markers" })
        {
            string source = TestData.PathOf(ReleaseProjectsFactAttribute.Folder, name);
            string copy = Path.Combine(_folder, name);
            foreach (string file in Directory.GetFiles(source, "*", SearchOption.AllDirectories))
            {
                string target = Path.Combine(copy, Path.GetRelativePath(source, file));
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(file, target);
            }
            string project = Path.Combine(copy, "project.db");
            const string Record = "SELECT import_id, plate_id, file_name, file_hash, import_timestamp, row_count, protein_count, cell_count, column_mapping " +
                                  "FROM parquet_imports ORDER BY import_id";
            var recordBefore = Rows(project, Record);
            var storedBefore = OldProjectTests.ReadStored(project);
            Assert.Empty(EngineColumnDeclarations(project));

            int runs = 0, proteins = 0;
            await Sta.RunAsync(async () =>
            {
                MainWindow window = ProjectWindow.Create();
                try
                {
                    await LoadProject.OpenAsync(window, project);
                    var loaded = ProjectWindow.Field<ProjectSession>(window, "_session").Filters.OriginalData;
                    runs = loaded.RawFileNames.Count;
                    proteins = loaded.ProteinQuantMatrix.Count;
                }
                finally
                {
                    window.Close();
                }
            });
            SqlitePools.Release(project);

            Assert.Equal(["DIA-NN|null|null"], Rows(project, "SELECT engine, engine_version, import_options FROM parquet_imports"));
            Assert.Equal(recordBefore, Rows(project, Record));
            var storedAfter = OldProjectTests.ReadStored(project);
            Assert.Equal(storedBefore.LabelRows, storedAfter.LabelRows);
            Assert.Equal(storedBefore.Excluded, storedAfter.Excluded);
            Assert.Equal(storedBefore.ReferenceProfiles, storedAfter.ReferenceProfiles);

            // The release's numbers: 113 runs and 3,008 genes in the record and loaded, and the labels it wrote.
            Assert.Equal(["113|3008"], Rows(project, "SELECT cell_count, protein_count FROM parquet_imports"));
            Assert.Equal((113, 3008), (runs, proteins));
            var labels = storedAfter.Labels.Values.GroupBy(l => l.Label).ToDictionary(g => g.Key, g => g.Count());
            if (name == "profile")
                Assert.Equal(written.RootElement.GetProperty("profile").GetProperty("predictions").GetInt32(), storedAfter.Labels.Count);
            else
            {
                var classes = written.RootElement.GetProperty("markers").GetProperty("classes").EnumerateObject()
                    .ToDictionary(p => p.Name, p => p.Value.GetInt32());
                Assert.Equal(classes.OrderBy(kv => kv.Key), labels.OrderBy(kv => kv.Key));
            }
        }
    }
}
