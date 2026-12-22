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
    // The protein filters set off, as every import made before them reads, and at a new import's defaults (q 0.01,
    // 3 fragments): the counts of today and what moves at the defaults.
    private static readonly ImportOptions FiltersOff = ProteinFilterValues.Off.WriteTo(new ImportOptions(), SearchEngines.Orion);
    private static readonly ImportOptions FiltersAtDefaults = ProteinFilterValues.NewImportDefaults.WriteTo(new ImportOptions(), SearchEngines.Orion);

    private static int Identifications(string file, ImportOptions? options = null)
    {
        int rows = 0;
        OrionResultReader.ReadCountedRows(file, options, _ => rows++);
        return rows;
    }

    /// <summary>
    /// The package's own check, as PatternLab measured it: the rows Identified mode returns, their distinct protein
    /// groups, those with group_q at or under the file's own limit, and the rows Parallax added, counted through the
    /// package alone.
    /// </summary>
    private static (int Rows, int Groups, int GroupsAtTheLimit, int AddedByParallax) IdentifiedMode(string file)
    {
        using var orn = OrnFile.Open(file);
        double limit = orn.IdentificationQ!.Value;
        bool provenance = orn.Columns.Any(c => c.Name == OrnColumnCatalog.Provenance.Id);
        string[] columns = provenance
            ? [OrnColumnCatalog.ProteinGroup.Id, OrnColumnCatalog.GroupQ.Id, OrnColumnCatalog.Provenance.Id]
            : [OrnColumnCatalog.ProteinGroup.Id, OrnColumnCatalog.GroupQ.Id];
        int rows = 0, added = 0;
        var groups = new HashSet<string>(StringComparer.Ordinal);
        var atLimit = new HashSet<string>(StringComparer.Ordinal);
        foreach (var group in orn.ReadRowGroups(columns, OrnRowMode.Identified, CancellationToken.None))
            for (int i = 0; i < group.StoredRowOrdinals.Length; i++)
            {
                rows++;
                if (provenance && OrnProvenance.IsAddedByParallax(group.Columns[2].Flat.Text(i)))
                    added++;
                if (group.Columns[0].Flat.Text(i) is not { Length: > 0 } name)
                    continue;
                groups.Add(name);
                if (group.Columns[1].Flat.Number(i) <= limit)
                    atLimit.Add(name);
            }
        return (rows, groups.Count, atLimit.Count, added);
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
    /// r90-12743 (timsTOF, 250 pg HeLa, one run): the package's Identified mode gives PatternLab's O9 numbers (4,864
    /// identifications, 1,083 protein groups, 905 at group_q 0.01); SCPBrowser, which reads Orion's matrix rows and
    /// rules (OrionMS.OrnReader 3.1.0), counts the Orion desk's 4,685 rows and 885 protein groups. DIA-NN 2.5.1's report
    /// of the same RAW file imports with its own counts and names the run as Orion does.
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

        var identified = IdentifiedMode(orn);
        Assert.Equal((4_864, 1_083, 905), (identified.Rows, identified.Groups, identified.GroupsAtTheLimit));
        Assert.Equal(4_685, Identifications(orn, FiltersOff));
        Assert.Equal(4_666, Identifications(orn, FiltersAtDefaults));   // 19 rows of groups whose group q never reaches 0.01
        Assert.Equal(885, orion.Reopened.TotalProteinGroups);
        Assert.Equal(883, orion.StoredCells);                                     // the protein cells (OrnMatrix.ProteinCell)
        Assert.Equal((SearchEngines.Orion, "1.0.0.9"), (orion.Record.Engine, orion.Record.EngineVersion));
        Assert.Equal(1, orion.StoredRuns);
        Assert.True(orion.StoredCells > 0);

        Assert.Equal(SearchEngines.DiaNn, diann.Record.Engine);
        Assert.Equal(1, diann.StoredRuns);
        Assert.True(diann.Reopened.TotalProteinGroups > 0);
        Assert.Equal(orion.Reopened.RawFileNames, diann.Reopened.RawFileNames);   // one RAW file, one run name in both
    }

    /// <summary>
    /// r90-f1 (Waters Xevo, 500 ng K562, one run): Identified mode gives PatternLab's 70,143 identifications, 6,029 protein
    /// groups and 5,573 at group_q 0.01; SCPBrowser counts the Orion desk's 69,635 rows and 5,506 groups. DIA-NN 2.5.1's
    /// report of the same RAW file imports beside it with its own counts.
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

        var identified = IdentifiedMode(orn);
        Assert.Equal((70_143, 6_029, 5_573), (identified.Rows, identified.Groups, identified.GroupsAtTheLimit));
        Assert.Equal(69_635, Identifications(orn, FiltersOff));
        Assert.Equal(69_616, Identifications(orn, FiltersAtDefaults));
        Assert.Equal(5_506, orion.Reopened.TotalProteinGroups);
        Assert.Equal(5_453, orion.StoredCells);
        Assert.Equal(SearchEngines.Orion, orion.Record.Engine);
        Assert.Equal(1, orion.StoredRuns);

        Assert.Equal(SearchEngines.DiaNn, diann.Record.Engine);
        Assert.Equal(1, diann.StoredRuns);
        Assert.True(diann.Reopened.TotalProteinGroups > 0);
        Assert.Equal(orion.Reopened.RawFileNames, diann.Reopened.RawFileNames);
    }

    /// <summary>
    /// Every one of the 30 cells against the Orion desk's own run of OrionMS.OrnReader 3.1.0's matrix rules
    /// (ornreader-3.1.0-reference-counts.txt in the data folder's orion folder): the rows SCPBrowser counts in the run,
    /// the protein groups that count there (OrnMatrix.IncludesGroupRow) and the protein cells it fills
    /// (OrnMatrix.ProteinCell); and the 32,343 distinct precursors over the rows the package lists for the matrices.
    /// </summary>
    [OrionDataFact]
    [Trait(TestCategory.Name, TestCategory.Slow)]
    public void EachOfTheThirtyCellsHasTheOrionDesksCountsUnderTheMatrixRules()
    {
        string orn = OrionData.PathOf(OrionData.ThirtyCells);
        var expected = new Dictionary<string, (int Rows, int Groups, int Cells)>(StringComparer.Ordinal);
        foreach (string line in File.ReadLines(TestData.RequireFile(OrionData.Folder, "ornreader-3.1.0-reference-counts.txt")))
        {
            var match = System.Text.RegularExpressions.Regex.Match(line, @"^\s*RUN (\S+): rows (\d+), groups (\d+), protein cells (\d+)");
            if (match.Success)
                expected[match.Groups[1].Value] = (int.Parse(match.Groups[2].Value), int.Parse(match.Groups[3].Value), int.Parse(match.Groups[4].Value));
        }

        var rows = new Dictionary<string, int>(StringComparer.Ordinal);
        OrionResultReader.ReadCountedRows(orn, FiltersOff, row => rows[row.Run] = rows.GetValueOrDefault(row.Run) + 1);
        var data = OrionResultReader.Read(orn, FiltersOff);
        var actual = data.RawFileNames.ToDictionary(run => run,
            run => (rows.GetValueOrDefault(run), data.ProteinCountPerFile[run], data.ProteinQuantMatrix.Values.Count(cells => cells.ContainsKey(run))),
            StringComparer.Ordinal);
        foreach (var (run, counts) in actual.OrderBy(kv => kv.Key, StringComparer.Ordinal))
            output.WriteLine($"{run}: rows {counts.Item1:N0}, groups {counts.Item2:N0}, protein cells {counts.Item3:N0}");

        Assert.Equal(30, expected.Count);
        Assert.Equal(expected.OrderBy(kv => kv.Key, StringComparer.Ordinal), actual.OrderBy(kv => kv.Key, StringComparer.Ordinal));
        Assert.Equal((331_929, 61_491), (actual.Values.Sum(c => c.Item1), actual.Values.Sum(c => c.Item3)));
        // At the defaults 91 rows go (groups whose group q never reaches 0.01); the protein groups and cells stay.
        var atDefaults = OrionResultReader.Read(orn, FiltersAtDefaults);
        Assert.Equal(331_838, Identifications(orn, FiltersAtDefaults));
        Assert.Equal((4_008, 61_491), (atDefaults.TotalProteinGroups, atDefaults.ProteinQuantMatrix.Values.Sum(cells => cells.Count)));

        using var file = OrnFile.Open(orn);
        var precursors = new HashSet<string>(StringComparer.Ordinal);
        foreach (var group in file.ReadRowGroups([OrnColumnCatalog.Precursor.Id], OrnRowMode.Matrix, CancellationToken.None))
            for (int i = 0; i < group.StoredRowOrdinals.Length; i++)
                precursors.Add(group.Columns[0].Flat.Text(i) ?? "");
        Assert.Equal(32_343, precursors.Count);
    }

    /// <summary>
    /// One run taken out of the 30-cell result: the total falls by the protein groups only that run holds, not also by the
    /// 301 groups Orion lists without a quantity; the copy the filters make of the same 29 runs counts the same groups.
    /// </summary>
    [OrionDataFact]
    [Trait(TestCategory.Name, TestCategory.Slow)]
    public void OneRunLessTakesOnlyItsOwnProteinGroupsFromTheTotal()
    {
        var data = OrionResultReader.Read(OrionData.PathOf(OrionData.ThirtyCells));
        int before = data.TotalProteinGroups, withValue = data.ProteinQuantMatrix.Count(row => row.Value.Count > 0);
        string gone = data.RawFileNames[0];
        var others = data.RawFileNames.Skip(1).ToHashSet(StringComparer.Ordinal);
        int itsOwn = data.ProteinsPerFile[gone].Except(others.SelectMany(run => data.ProteinsPerFile[run]).ToHashSet()).Count();

        var copy = new DataFilterService().SubsetRuns(data, others);
        RegisteredRuns.KeepOnly(data, others);

        output.WriteLine($"30 runs: {before} groups, {withValue} with a value; {itsOwn} only in {gone}; 29 runs: {data.TotalProteinGroups}, filtered copy {copy.TotalProteinGroups}");
        Assert.Equal((4_008, 3_707), (before, withValue));
        Assert.Equal(before - itsOwn, data.TotalProteinGroups);
        Assert.Equal(data.TotalProteinGroups, copy.TotalProteinGroups);
        Assert.Equal(data.CountDistinctAcrossRuns(data.RawFileNames).Proteins, data.TotalProteinGroups);
    }

    /// <summary>
    /// The 30-cell Parallax result: Identified mode gives PatternLab's 334,292 identifications, 17,582 of them added by
    /// Parallax, and 5,310 protein groups; SCPBrowser counts the Orion desk's 331,929 rows and 4,008 groups (run 14533:
    /// 11,517 rows, 1,973 groups), of which Parallax added 17,458; with "Exclude IDs added by Parallax" stored on the
    /// import, the project's load reads 314,471. Each run is named by its stem, its own cleaned name.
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
        var identified = IdentifiedMode(orn);
        Assert.Equal((334_292, 5_310, 17_582), (identified.Rows, identified.Groups, identified.AddedByParallax));
        Assert.Equal(331_929, Identifications(orn, FiltersOff));
        Assert.Equal(331_838, Identifications(orn, FiltersAtDefaults));
        Assert.Equal(17_458, kept.Reopened.ParallaxAddedPerFile.Values.Sum());
        Assert.Equal("17,458 IDs added by Parallax (included)", kept.Reopened.DescribeParallax());
        Assert.Equal(4_008, kept.Reopened.TotalProteinGroups);
        Assert.Equal(61_491, kept.StoredCells);
        Assert.Equal(1_920, kept.Reopened.ProteinQuantMatrix.Values.Count(cells => cells.ContainsKey("20240425_6cmJYR_HY_MCF7_DIA_noreduction_B1_1_14533")));
        const string FirstCell = "20240425_6cmJYR_HY_MCF7_DIA_noreduction_B1_1_14533";
        Assert.Equal(1_973, kept.Reopened.ProteinCountPerFile[FirstCell]);
        int firstCellRows = 0;
        OrionResultReader.ReadCountedRows(orn, FiltersOff, row => { if (row.Run == FirstCell) firstCellRows++; });
        Assert.Equal(11_517, firstCellRows);
        int firstCellRowsAtDefaults = 0;
        OrionResultReader.ReadCountedRows(orn, FiltersAtDefaults, row => { if (row.Run == FirstCell) firstCellRowsAtDefaults++; });
        Assert.Equal(11_515, firstCellRowsAtDefaults);

        Assert.Equal(314_471, Identifications(orn, exclude));
        Assert.True(ImportOptions.FromJson(excluded.Record.ImportOptionsJson)!.ExcludeParallaxAdded);
        Assert.Equal("17,458 IDs added by Parallax (excluded)", excluded.Reopened.DescribeParallax());
        Assert.All(kept.Reopened.RawFileNames, run =>
            Assert.True(excluded.Reopened.PeptideCountPerFile[run] <= kept.Reopened.PeptideCountPerFile[run]));
    }
}
