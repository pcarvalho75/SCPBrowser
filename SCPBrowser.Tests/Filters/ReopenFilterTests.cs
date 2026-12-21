using System.Globalization;
using Microsoft.Data.Sqlite;
using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Filters;

/// <summary>
/// An import read with protein filters stores the counts of its own filtered read (each run's protein groups, peptides
/// and signal, the file's protein groups and its quantities), reopens with the values its record holds to the same
/// counts, and its protein coverage index holds the same protein groups; an import that records no filters reopens and
/// indexes as before.
/// </summary>
public sealed class ReopenFilterTests : IDisposable
{
    private readonly ScratchFolder _scratch = TestData.Scratch("reopenfilter");

    public void Dispose() => _scratch.Dispose();

    // KEEP: two peptides at 0.002. ONE: one peptide. DROP: two peptides at 0.02.
    private static readonly FilterRow[] Report =
    [
        new("CELL_1", "KEEP", "KA", 10, 0.002f),
        new("CELL_1", "KEEP", "KB", 20, 0.002f),
        new("CELL_1", "ONE", "OA", 30, 0.002f),
        new("CELL_1", "DROP", "DA", 40, 0.02f),
        new("CELL_1", "DROP", "DB", 50, 0.02f),
        new("CELL_2", "KEEP", "KA", 60, 0.002f),
        new("CELL_2", "DROP", "DA", 70, 0.02f),
    ];

    private static ImportOptions Filters(string engine) =>
        new ProteinFilterValues(0.01, 2, 3).WriteTo(new ImportOptions { ProteinQuantity = engine == SearchEngines.Orion ? ImportOptions.ProteinGroupQuantity : null }, engine);

    private sealed record Stored(int FileGroups, Dictionary<string, (int Proteins, int Peptides, double Signal)> Runs, List<string> QuantityGroups);

    /// <summary>A project with one import of <paramref name="file"/>, written with <paramref name="options"/>; the runs come with counts the write must not keep.</summary>
    private async Task<(string Project, string File)> ImportAsync(string name, Func<string, Task> write, string engine, ImportOptions? options)
    {
        string folder = Path.Combine(_scratch.Path, name);
        Directory.CreateDirectory(folder);
        string project = Path.Combine(folder, "project.db"), file = Path.Combine(folder, engine == SearchEngines.Orion ? "cells.orn" : "report.parquet");
        await write(file);
        await new ProjectDatabaseService(project).CreateProjectAsync(name, "");
        int plate = await new PlateService(project).CreatePlateAsync(new PlateInfo { PlateName = "Plate 1" });
        var runs = engine == SearchEngines.Orion
            ? OrionResultReader.Describe(file).Runs
            : (await new ParquetDataService().LoadParquetFileAsync(file, ColumnMapping.CreateDiannDefault())).RawFileNames;
        await new ParquetDataService(project).WriteImportAsync(new ParquetImportInfo
        {
            PlateId = plate, FileName = Path.GetFileName(file), FileHash = name, ImportTimestamp = new DateTime(2026, 12, 20, 21, 0, 0),
            ProteinCount = 999, CellCount = runs.Count, Engine = engine, ImportOptionsJson = options?.ToJson(),
        }, runs.Select(run => new RawFileInfo { RawFileName = run, PlateId = plate, ProteinCount = 999, PeptideCount = 999, TotalIonCurrent = 999 }).ToList(),
            file, replacedImportId: null);
        SqlitePools.Release(project);
        return (project, file);
    }

    private static Stored Read(string project)
    {
        using var connection = new SqliteConnection($"Data Source={project};Pooling=False;Mode=ReadOnly");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT protein_count FROM parquet_imports";
        int groups = Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture);
        var runs = new Dictionary<string, (int, int, double)>();
        command.CommandText = "SELECT raw_file_name, protein_count, peptide_count, total_ion_current FROM raw_files";
        using (var reader = command.ExecuteReader())
            while (reader.Read())
                runs[reader.GetString(0)] = (reader.GetInt32(1), reader.GetInt32(2), reader.GetDouble(3));
        var quantities = new List<string>();
        command.CommandText = "SELECT DISTINCT protein_id FROM protein_quant_summary ORDER BY protein_id";
        using (var reader = command.ExecuteReader())
            while (reader.Read())
                quantities.Add(reader.GetString(0));
        return new Stored(groups, runs, quantities);
    }

    /// <summary>The reopened data, the stored counts, and the groups the coverage index has peptides for, among <paramref name="groups"/>.</summary>
    private static async Task<(ProteomicsData Data, Stored Stored, List<string> Indexed)> ReopenAsync(string project, string file, IEnumerable<string> groups)
    {
        var data = await new ParquetDataService(project).LoadMultipleParquetFilesAsync([file], ColumnMapping.CreateDiannDefault());
        var coverage = new ProteinCoverageService { ProjectDatabasePath = project };
        var indexed = new List<string>();
        foreach (string group in groups)
            if ((await coverage.GetPeptidesFromParquetAsync([file], group, null)).Count > 0)
                indexed.Add(group);
        SqlitePools.Release(project);
        return (data, Read(project), indexed);
    }

    private static void AssertStoredIsReopened(ProteomicsData data, Stored stored)
    {
        Assert.Equal(data.TotalProteinGroups, stored.FileGroups);
        Assert.Equal(data.ProteinQuantMatrix.Keys.Order(StringComparer.Ordinal), stored.QuantityGroups);
        foreach (string run in data.RawFileNames)
            Assert.Equal((data.ProteinCountPerFile[run], data.PeptideCountPerFile[run], data.TotalIonCurrentPerFile[run]), stored.Runs[run]);
    }

    [Fact]
    public async Task AFilteredDiannImportStoresReopensAndIndexesTheSameGroups()
    {
        var (project, file) = await ImportAsync("diann", path => FilterReport.WriteAsync(path, Report), SearchEngines.DiaNn, Filters(SearchEngines.DiaNn));

        var (data, stored, indexed) = await ReopenAsync(project, file, ["KEEP", "ONE", "DROP"]);

        Assert.Equal(["KEEP"], data.ProteinQuantMatrix.Keys);   // ONE by peptides, DROP by q
        Assert.Equal((1, 2, 30.0), stored.Runs["CELL_1"]);
        Assert.Equal((1, 1, 60.0), stored.Runs["CELL_2"]);
        AssertStoredIsReopened(data, stored);
        Assert.Equal(["KEEP"], indexed);
    }

    [Fact]
    public async Task AFilteredOrionImportStoresReopensAndIndexesTheSameGroups()
    {
        var (project, file) = await ImportAsync("orion", path =>
        {
            OrnFixture.Write(path, new OrnFixture.Options { Rows = OrionProteinFilterTests.Planted });
            return Task.CompletedTask;
        }, SearchEngines.Orion, Filters(SearchEngines.Orion));

        var (data, stored, indexed) = await ReopenAsync(project, file,
            [OrionProteinFilterTests.A, OrionProteinFilterTests.One, OrionProteinFilterTests.Split, OrionProteinFilterTests.Hidden, OrionProteinFilterTests.Px]);

        Assert.Equal([OrionProteinFilterTests.A, OrionProteinFilterTests.Split, OrionProteinFilterTests.Px], data.ProteinQuantMatrix.Keys.Order(StringComparer.Ordinal));
        Assert.DoesNotContain("HHHK", data.PeptidesPerFile[OrnFixture.Run1]);   // HIDDEN's rows went with it
        AssertStoredIsReopened(data, stored);
        Assert.Equal(data.ProteinQuantMatrix.Keys.Order(StringComparer.Ordinal), indexed.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task AnImportThatRecordsNoFiltersStoresReopensAndIndexesAsBefore()
    {
        var (project, file) = await ImportAsync("old", path => FilterReport.WriteAsync(path, Report), SearchEngines.DiaNn, options: null);

        var (data, stored, indexed) = await ReopenAsync(project, file, ["KEEP", "ONE", "DROP"]);

        Assert.Equal(["DROP", "KEEP", "ONE"], data.ProteinQuantMatrix.Keys.Order(StringComparer.Ordinal));
        Assert.Equal((3, 5, 150.0), stored.Runs["CELL_1"]);
        AssertStoredIsReopened(data, stored);
        Assert.Equal(["KEEP", "ONE", "DROP"], indexed);
    }
}
