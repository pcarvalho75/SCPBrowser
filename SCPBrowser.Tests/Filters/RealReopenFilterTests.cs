using System.Diagnostics;
using System.Globalization;
using Microsoft.Data.Sqlite;
using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using Xunit.Abstractions;

namespace SCPBrowser.Tests.Filters;

/// <summary>
/// The real files imported at q 0.01, 2 peptides and 3 fragments (opt-in, <see cref="OrionDataFactAttribute"/>): each
/// reopens to the counts its import stored, and its protein coverage index has no peptides for a group removed and has them
/// for the groups kept (the first 100 looked up); the import and
/// reopen times at those values and with every filter off are written to the data folder's test-output/reopen-filters folder.
/// </summary>
public sealed class RealReopenFilterTests(ITestOutputHelper output) : IDisposable
{
    private readonly ScratchFolder _scratch = TestData.Scratch("realreopenfilter");

    public void Dispose() => _scratch.Dispose();

    private async Task<(ProteomicsData Reopened, int StoredGroups, Dictionary<string, (int, int)> StoredRuns, TimeSpan Import, TimeSpan Reopen)> ImportAndReopenAsync(
        string file, string engine, ImportOptions options, string label)
    {
        string folder = Path.Combine(_scratch.Path, Path.GetFileNameWithoutExtension(file) + "-" + label);
        Directory.CreateDirectory(folder);
        string project = Path.Combine(folder, "project.db");
        await new ProjectDatabaseService(project).CreateProjectAsync(label, "");
        int plate = await new PlateService(project).CreatePlateAsync(new PlateInfo { PlateName = "Plate 1" });
        var runs = engine == SearchEngines.Orion
            ? OrionResultReader.Describe(file).Runs
            : (await new ParquetDataService().LoadParquetFileAsync(file, ColumnMapping.CreateDiannDefault())).RawFileNames;
        var clock = Stopwatch.StartNew();
        await new ParquetDataService(project).WriteImportAsync(new ParquetImportInfo
        {
            PlateId = plate, FileName = Path.GetFileName(file), FileHash = label, ImportTimestamp = DateTime.Now, CellCount = runs.Count,
            Engine = engine, ImportOptionsJson = options.ToJson(),
        }, runs.Select(run => new RawFileInfo { RawFileName = run, PlateId = plate }).ToList(), file, replacedImportId: null);
        var import = clock.Elapsed;
        clock.Restart();
        var reopened = await new ParquetDataService(project).LoadMultipleParquetFilesAsync([file], ColumnMapping.CreateDiannDefault());
        var reopen = clock.Elapsed;
        SqlitePools.Release(project);
        using var connection = new SqliteConnection($"Data Source={project};Pooling=False;Mode=ReadOnly");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT protein_count FROM parquet_imports";
        int groups = Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture);
        var stored = new Dictionary<string, (int, int)>();
        command.CommandText = "SELECT raw_file_name, protein_count, peptide_count FROM raw_files";
        using (var reader = command.ExecuteReader())
            while (reader.Read())
                stored[reader.GetString(0)] = (reader.GetInt32(1), reader.GetInt32(2));
        connection.Close();
        SqlitePools.Release(project);

        // The coverage index of the project: none for every group the filters removed, peptides for the groups the reopened
        // data holds (the first 100 in order; each lookup checks the index against the project's records).
        var coverage = new ProteinCoverageService { ProjectDatabasePath = project };
        var unfiltered = engine == SearchEngines.Orion ? OrionResultReader.Read(file) : await new ParquetDataService().LoadParquetFileAsync(file, ColumnMapping.CreateDiannDefault());
        var checkedGroups = unfiltered.ProteinQuantMatrix.Keys.Where(group => !reopened.ProteinQuantMatrix.ContainsKey(group))
            .Concat(reopened.ProteinQuantMatrix.Keys.Order(StringComparer.Ordinal).Take(100));
        foreach (string group in checkedGroups)
            Assert.Equal(reopened.ProteinQuantMatrix.ContainsKey(group), (await coverage.GetPeptidesFromParquetAsync([file], group, null)).Count > 0);
        SqlitePools.Release(project);
        return (reopened, groups, stored, import, reopen);
    }

    [OrionDataTheory]
    [InlineData(OrionData.HelaDiaNn, SearchEngines.DiaNn)]
    [InlineData(OrionData.Hela, SearchEngines.Orion)]
    [InlineData(OrionData.ThirtyCells, SearchEngines.Orion)]
    [Trait(TestCategory.Name, TestCategory.Slow)]
    public async Task AFilteredImportReopensToItsStoredCountsAndItsCoverageIndexHoldsTheSameGroups(string name, string engine)
    {
        string file = OrionData.PathOf(name);
        var on = new ProteinFilterValues(0.01, 2, 3).WriteTo(new ImportOptions { ProteinQuantity = engine == SearchEngines.Orion ? ImportOptions.ProteinGroupQuantity : null }, engine);
        var off = ProteinFilterValues.Off.WriteTo(new ImportOptions { ProteinQuantity = engine == SearchEngines.Orion ? ImportOptions.ProteinGroupQuantity : null }, engine);

        var filtered = await ImportAndReopenAsync(file, engine, on, "on");
        var plain = await ImportAndReopenAsync(file, engine, off, "off");

        foreach (var result in new[] { filtered, plain })
        {
            Assert.Equal(result.Reopened.TotalProteinGroups, result.StoredGroups);
            foreach (string run in result.Reopened.RawFileNames)
                Assert.Equal((result.Reopened.ProteinCountPerFile[run], result.Reopened.PeptideCountPerFile[run]), result.StoredRuns[run]);
        }
        Assert.True(filtered.Reopened.TotalProteinGroups < plain.Reopened.TotalProteinGroups);
        string line = string.Create(CultureInfo.InvariantCulture,
            $"{name}: on (q 0.01, 2 peptides, 3 fragments) {filtered.Reopened.TotalProteinGroups} groups, import {filtered.Import.TotalSeconds:0.00} s, reopen {filtered.Reopen.TotalSeconds:0.00} s; " +
            $"off {plain.Reopened.TotalProteinGroups} groups, import {plain.Import.TotalSeconds:0.00} s, reopen {plain.Reopen.TotalSeconds:0.00} s");
        output.WriteLine(line);
        string folder = TestData.PathOf("test-output", "reopen-filters");
        Directory.CreateDirectory(folder);
        File.AppendAllText(Path.Combine(folder, "reopen.txt"), line + Environment.NewLine);
    }
}
