using System.Text.Json;
using Microsoft.Data.Sqlite;
using OrionMS.OrnReading;
using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using Xunit.Abstractions;

namespace SCPBrowser.Tests.Orion;

/// <summary>
/// The real Orion files (opt-in, <see cref="OrionData"/>) through SCPBrowser's own paths: each is imported into a new
/// project by the import write and read again by the project's load, and gives the counts PatternLab measured with the
/// package's Identified mode; the DIA-NN report of the same RAW file imports beside it with its own counts. The files are
/// read in place, read only.
/// </summary>
public sealed class RealOrionFilesTests(ITestOutputHelper output) : IDisposable
{
    private readonly ScratchFolder _scratch = TestData.Scratch("realorion");

    public void Dispose() => _scratch.Dispose();

    /// <summary>What an import wrote and its project's load read back.</summary>
    private sealed record Imported(ParquetImportInfo Record, ProteomicsData Reopened, long StoredRuns, long StoredCells);

    /// <summary>
    /// <paramref name="file"/> imported into a new project as the import dialog writes it (the runs as its reader lists
    /// them, then the record, the runs and the quantities in one transaction), then loaded as the project open loads it.
    /// </summary>
    private async Task<Imported> ImportAndReopenAsync(string file, string engine, ImportOptions? options = null)
    {
        string folder = Path.Combine(_scratch.Path, Path.GetFileNameWithoutExtension(file) + (options == null ? "" : "-options"));
        Directory.CreateDirectory(folder);
        string project = Path.Combine(folder, "project.db");
        await new ProjectDatabaseService(project).CreateProjectAsync(Path.GetFileName(file), "");
        int plate = await new PlateService(project).CreatePlateAsync(new PlateInfo { PlateName = "Plate 1" });
        var service = new ParquetDataService(project);
        var runs = engine == SearchEngines.Orion
            ? OrionResultReader.Describe(file).Runs
            : (await new ParquetDataService().LoadParquetFileAsync(file, ColumnMapping.CreateDiannDefault())).RawFileNames;
        await service.WriteImportAsync(new ParquetImportInfo
            {
                PlateId = plate, FileName = Path.GetFileName(file), FileHash = Path.GetFileName(file), ImportTimestamp = DateTime.Now,
                CellCount = runs.Count, Engine = engine, ImportOptionsJson = options?.ToJson(),
                ColumnMappingJson = engine == SearchEngines.Orion ? "{}" : JsonSerializer.Serialize(ColumnMapping.CreateDiannDefault()),
            },
            runs.Select(run => new RawFileInfo { RawFileName = run, PlateId = plate, BiologicalCondition = "sample" }).ToList(),
            file, replacedImportId: null);
        var reopened = await service.LoadMultipleParquetFilesAsync([file], ColumnMapping.CreateDiannDefault());
        var record = (await service.GetImportRecordsAsync()).Single();
        long storedRuns, storedCells;
        using (var connection = new SqliteConnection(ParquetDataServiceConnection(project)))
        {
            connection.Open();
            storedRuns = Scalar(connection, "SELECT COUNT(*) FROM raw_files");
            storedCells = Scalar(connection, "SELECT COUNT(*) FROM protein_quant_summary");
        }
        SqlitePools.Release(project);
        return new Imported(record, reopened, storedRuns, storedCells);
    }

    private static string ParquetDataServiceConnection(string project) =>
        DatabaseServiceBase.ConnectionStringFor(project, SqliteOpenMode.ReadOnly, pooling: false);

    private static long Scalar(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return (long)command.ExecuteScalar()!;
    }

    /// <summary>The identifications SCPBrowser's Orion reader counts (every row it passes on), with the given options.</summary>
    private static int Identifications(string file, ImportOptions? options = null)
    {
        int rows = 0;
        OrionResultReader.ReadCountedRows(file, options, (_, _, _, _, _) => rows++);
        return rows;
    }

    /// <summary>The protein groups the package's Identified mode lists with group_q at or under the file's own limit.</summary>
    private static int GroupsAtTheFilesLimit(string file)
    {
        using var orn = OrnFile.Open(file);
        double limit = orn.IdentificationQ!.Value;
        var groups = new HashSet<string>(StringComparer.Ordinal);
        foreach (var group in orn.ReadRowGroups([OrnColumnCatalog.ProteinGroup.Id, OrnColumnCatalog.GroupQ.Id], OrnRowMode.Identified, CancellationToken.None))
            for (int i = 0; i < group.StoredRowOrdinals.Length; i++)
                if (group.Columns[0].Flat.Text(i) is { Length: > 0 } name && group.Columns[1].Flat.Number(i) <= limit)
                    groups.Add(name);
        return groups.Count;
    }

    private void Report(string label, Imported imported)
    {
        var data = imported.Reopened;
        output.WriteLine($"{label}: engine {imported.Record.Engine} {imported.Record.EngineVersion}, {data.RawFileNames.Count} runs, " +
                         $"{data.TotalProteinGroups:N0} protein groups, {data.TotalPeptides:N0} peptides, " +
                         $"{imported.StoredCells:N0} stored protein values; filter: {data.DescribeIdentifications()}");
        foreach (string run in data.RawFileNames)
            output.WriteLine($"  {run}: {data.ProteinCountPerFile[run]:N0} proteins, {data.PeptideCountPerFile[run]:N0} peptides");
    }

    /// <summary>
    /// r90-12743 (timsTOF, 250 pg HeLa, one run): 4,864 identifications, 1,083 protein groups, 905 at group_q 0.01, as
    /// PatternLab's O9 table has them; DIA-NN 2.5.1's report of the same RAW file imports with its own counts and names
    /// the run as Orion does.
    /// </summary>
    [OrionDataFact]
    [Trait(TestCategory.Name, TestCategory.Slow)]
    public async Task TheHelaResultGivesPatternLabsCountsAndItsDiannReportImportsBesideIt()
    {
        string orn = OrionData.PathOf(OrionData.Hela), report = OrionData.PathOf(OrionData.HelaDiaNn);

        var orion = await ImportAndReopenAsync(orn, SearchEngines.Orion);
        var diann = await ImportAndReopenAsync(report, SearchEngines.DiaNn);
        Report("Orion r90-12743", orion);
        Report("DIA-NN 12743", diann);

        Assert.Equal(4_864, Identifications(orn));
        Assert.Equal(1_083, orion.Reopened.TotalProteinGroups);
        Assert.Equal(905, GroupsAtTheFilesLimit(orn));
        Assert.Equal((SearchEngines.Orion, "1.0.0.9"), (orion.Record.Engine, orion.Record.EngineVersion));
        Assert.Equal(1, orion.StoredRuns);
        Assert.True(orion.StoredCells > 0);

        Assert.Equal(SearchEngines.DiaNn, diann.Record.Engine);
        Assert.Equal(1, diann.StoredRuns);
        Assert.True(diann.Reopened.TotalProteinGroups > 0);
        Assert.Equal(orion.Reopened.RawFileNames, diann.Reopened.RawFileNames);   // one RAW file, one run name in both
    }

    /// <summary>
    /// r90-f1 (Waters Xevo, 500 ng K562, one run): 70,143 identifications, 6,029 protein groups, 5,573 at group_q 0.01,
    /// as PatternLab's O9 table has them; DIA-NN 2.5.1's report of the same RAW file imports beside it with its own counts.
    /// </summary>
    [OrionDataFact]
    [Trait(TestCategory.Name, TestCategory.Slow)]
    public async Task TheK562ResultGivesPatternLabsCountsAndItsDiannReportImportsBesideIt()
    {
        string orn = OrionData.PathOf(OrionData.K562), report = OrionData.PathOf(OrionData.K562DiaNn);

        var orion = await ImportAndReopenAsync(orn, SearchEngines.Orion);
        var diann = await ImportAndReopenAsync(report, SearchEngines.DiaNn);
        Report("Orion r90-f1", orion);
        Report("DIA-NN f1", diann);

        Assert.Equal(70_143, Identifications(orn));
        Assert.Equal(6_029, orion.Reopened.TotalProteinGroups);
        Assert.Equal(5_573, GroupsAtTheFilesLimit(orn));
        Assert.Equal(SearchEngines.Orion, orion.Record.Engine);
        Assert.Equal(1, orion.StoredRuns);

        Assert.Equal(SearchEngines.DiaNn, diann.Record.Engine);
        Assert.Equal(1, diann.StoredRuns);
        Assert.True(diann.Reopened.TotalProteinGroups > 0);
        Assert.Equal(orion.Reopened.RawFileNames, diann.Reopened.RawFileNames);
    }

    /// <summary>
    /// The 30-cell Parallax result: 30 runs, 334,292 identifications of which 17,582 were added by Parallax, 5,310
    /// protein groups; with "Exclude IDs added by Parallax" stored on the import, the project's load reads 316,710.
    /// Each run is named by its stem, its own cleaned name.
    /// </summary>
    [OrionDataFact]
    [Trait(TestCategory.Name, TestCategory.Slow)]
    public async Task TheThirtyCellResultGivesPatternLabsCountsWithAndWithoutTheIdsParallaxAdded()
    {
        string orn = OrionData.PathOf(OrionData.ThirtyCells);
        var exclude = new ImportOptions { ExcludeParallaxAdded = true };

        var kept = await ImportAndReopenAsync(orn, SearchEngines.Orion);
        var excluded = await ImportAndReopenAsync(orn, SearchEngines.Orion, exclude);
        Report("Orion r89-p669, IDs added by Parallax kept", kept);
        Report("Orion r89-p669, IDs added by Parallax excluded", excluded);
        output.WriteLine(kept.Reopened.DescribeParallax());
        output.WriteLine(excluded.Reopened.DescribeParallax());

        Assert.Equal(30, kept.Reopened.RawFileNames.Count);
        Assert.Equal(30, kept.StoredRuns);
        Assert.All(kept.Reopened.RawFileNames, run => Assert.Equal(run, RunIdentity.CleanName(run)));
        Assert.Equal(334_292, Identifications(orn));
        Assert.Equal(17_582, kept.Reopened.ParallaxAddedPerFile.Values.Sum());
        Assert.Equal("17,582 IDs added by Parallax (included)", kept.Reopened.DescribeParallax());
        Assert.Equal(5_310, kept.Reopened.TotalProteinGroups);

        Assert.Equal(316_710, Identifications(orn, exclude));
        Assert.True(ImportOptions.FromJson(excluded.Record.ImportOptionsJson)!.ExcludeParallaxAdded);
        Assert.Equal("17,582 IDs added by Parallax (excluded)", excluded.Reopened.DescribeParallax());
        Assert.All(kept.Reopened.RawFileNames, run =>
            Assert.True(excluded.Reopened.PeptideCountPerFile[run] <= kept.Reopened.PeptideCountPerFile[run]));
    }
}
