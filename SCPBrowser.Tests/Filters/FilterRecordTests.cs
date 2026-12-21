using System.Reflection;
using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.Load;
using SCPBrowser.Tests.State;

namespace SCPBrowser.Tests.Filters;

/// <summary>
/// Each run carries the protein filters its import was read with (file, engine, values, the q-value column found,
/// peptide lists, fragment counts) when the import records them, explicit off included, and none when it records none;
/// the record travels through the merge of several files and every copy of the data for some runs (the filter pass, the
/// negative-control cleaning, the registered runs, the Protein Matrix's data) without reading a file again.
/// </summary>
[Collection(TimingLogCollection.Name)] // one test opens the main window
public sealed class FilterRecordTests : IDisposable
{
    private readonly ScratchFolder _scratch = TestData.Scratch("filterrecord");

    public void Dispose() => _scratch.Dispose();

    private static readonly FilterRow[] First =
    [
        new("CELL_1", "KEEP", "KA", 10, 0.002f),
        new("CELL_1", "DROP", "DA", 20, 0.02f),
        new("CELL_2", "KEEP", "KB", 30, 0.002f),
    ];

    private static readonly FilterRow[] Second = [new("CELL_3", "KEEP", "KC", 40, 0.002f)];

    private static ImportOptions Diann(double q, int peptides) => new() { ProteinGroupQ = q, MinimumPeptides = peptides };

    private async Task<string> ReportAsync(string name, FilterRow[] rows)
    {
        string imports = Path.Combine(_scratch.Path, "imports");   // where a project beside them finds its files
        Directory.CreateDirectory(imports);
        string path = Path.Combine(imports, name);
        await FilterReport.WriteAsync(path, rows);
        return path;
    }

    /// <summary>A project with one import per (file, options), each written as the import dialog writes it.</summary>
    private async Task<string> ProjectAsync(params (string File, ImportOptions? Options)[] imports)
    {
        string project = Path.Combine(_scratch.Path, "project.db");
        await new ProjectDatabaseService(project).CreateProjectAsync("filter records", "");
        await new ProjectDatabaseService(project).SetSettingAsync("ProteinCutoff", "0");   // planted runs hold a few groups
        int plate = await new PlateService(project).CreatePlateAsync(new PlateInfo { PlateName = "Plate 1" });
        foreach (var (file, options) in imports)
        {
            var runs = (await new ParquetDataService().LoadParquetFileAsync(file, ColumnMapping.CreateDiannDefault())).RawFileNames;
            await new ParquetDataService(project).WriteImportAsync(new ParquetImportInfo
            {
                PlateId = plate, FileName = Path.GetFileName(file), FileHash = Path.GetFileName(file), ImportTimestamp = DateTime.Now,
                CellCount = runs.Count, Engine = SearchEngines.DiaNn, ImportOptionsJson = options?.ToJson(),
            }, runs.Select(run => new RawFileInfo { RawFileName = run, PlateId = plate, BiologicalCondition = "Cell" }).ToList(),
                file, replacedImportId: null);
        }
        SqlitePools.Release(project);
        return project;
    }

    [Fact]
    public async Task EachRunOfARecordedDiannImportCarriesItsFiltersAndAnUnrecordedImportNone()
    {
        string first = await ReportAsync("first.parquet", First), second = await ReportAsync("second.parquet", Second);
        string project = await ProjectAsync((first, Diann(0.01, 2)), (second, null));

        var merged = await new ParquetDataService(project).LoadMultipleParquetFilesAsync([first, second], ColumnMapping.CreateDiannDefault());
        SqlitePools.Release(project);

        var expected = new ImportFilterRecord("first.parquet", SearchEngines.DiaNn, new ProteinFilterValues(0.01, 2, 0), "Global.PG.Q.Value",
            HasPeptideLists: true, HasFragmentCounts: false);
        Assert.Equal(expected, merged.FilterRecordPerFile["CELL_1"]);
        Assert.Equal(expected, merged.FilterRecordPerFile["CELL_2"]);
        Assert.False(merged.FilterRecordPerFile.ContainsKey("CELL_3"));   // an import that records no filter
        Assert.Equal([expected], merged.FilterRecords());
        Assert.Empty(merged.FilterRecords(["CELL_3"]));
    }

    [Fact]
    public async Task AnImportThatRecordsEveryFilterOffCarriesTheOffValues()
    {
        string file = await ReportAsync("off.parquet", First);
        var preview = await new ParquetDataService().ReadImportPreviewAsync(file, SearchEngines.DiaNn,
            ProteinFilterValues.Off.WriteTo(new ImportOptions(), SearchEngines.DiaNn));
        var none = await new ParquetDataService().ReadImportPreviewAsync(file, SearchEngines.DiaNn, null);

        Assert.Equal(ProteinFilterValues.Off, preview.FilterRecordPerFile["CELL_1"].Values);
        Assert.Equal("Global.PG.Q.Value", preview.FilterRecordPerFile["CELL_1"].QColumn);
        Assert.Empty(none.FilterRecordPerFile);
        Assert.True(ProteinFilterValues.IsRecordedIn(new ImportOptions { MinimumFragments = 0 }));
        Assert.False(ProteinFilterValues.IsRecordedIn(new ImportOptions { PrecursorQ = 0.01 }));
        Assert.False(ProteinFilterValues.IsRecordedIn(null));
    }

    [Fact]
    public void EachRunOfARecordedOrionImportCarriesItsFilters()
    {
        string orn = Path.Combine(_scratch.Path, "cells.orn");
        OrnFixture.Write(orn);
        var options = ProteinFilterValues.NewImportDefaults.WriteTo(new ImportOptions { ProteinQuantity = ImportOptions.ProteinGroupQuantity }, SearchEngines.Orion);

        var data = OrionResultReader.Read(orn, options);

        Assert.Equal(OrnFixture.Runs, data.FilterRecordPerFile.Keys.Order());
        Assert.Equal(new ImportFilterRecord("cells.orn", SearchEngines.Orion, ProteinFilterValues.NewImportDefaults, "group_q",
            HasPeptideLists: true, HasFragmentCounts: false), data.FilterRecordPerFile[OrnFixture.Run1]);   // the fixture has no evidence_fragments
        Assert.Empty(OrionResultReader.Read(orn, new ImportOptions { ProteinQuantity = ImportOptions.ProteinGroupQuantity }).FilterRecordPerFile);
    }

    private static ProteomicsData Recorded(params string[] runs)
    {
        var data = new ProteomicsData();
        var record = new ImportFilterRecord("a.parquet", SearchEngines.DiaNn, ProteinFilterValues.NewImportDefaults, "PG.Q.Value", true, false);
        foreach (string run in runs)
        {
            data.RawFileNames.Add(run);
            data.ProteinCountPerFile[run] = 1;
            data.ProteinsPerFile[run] = ["P"];
            data.FilterRecordPerFile[run] = record;
        }
        data.ProteinQuantMatrix["P"] = runs.ToDictionary(run => run, _ => 1.0);
        return data;
    }

    [Fact]
    public void TheFilterPassesCopyKeepsTheRecordsOfItsRuns()
    {
        var data = Recorded("CELL_1", "CELL_2");

        var subset = new DataFilterService().SubsetRuns(data, ["CELL_2"]);

        Assert.Equal(["CELL_2"], subset.FilterRecordPerFile.Keys);
        Assert.Equal(data.FilterRecordPerFile["CELL_2"], subset.FilterRecordPerFile["CELL_2"]);
    }

    [Fact]
    public void TheNegativeControlCleaningKeepsTheRecordsOfTheRunsItKeeps()
    {
        var data = Recorded("blank1", "blank2", "cell1");
        foreach (string run in data.RawFileNames)
            data.BiologicalConditionPerFile[run] = run.StartsWith("blank", StringComparison.Ordinal) ? "Blank" : "Cell";
        var settings = new NegativeControlSettings { RemovalEnabled = true, PerPlate = false };
        settings.Conditions.Add("Blank");

        var cleaned = BackgroundRemovalService.Apply(data, BackgroundRemovalService.BuildPlan(data, settings, null, null)).Cleaned!;

        Assert.Equal(["cell1"], cleaned.RawFileNames);   // blank runs leave the analyses
        Assert.Equal(["cell1"], cleaned.FilterRecordPerFile.Keys);
    }

    [Fact]
    public void TheRegisteredRunsDropTheRecordsOfTheRunsTheyRemove()
    {
        var data = Recorded("CELL_1", "CELL_2");

        RegisteredRuns.KeepOnly(data, new HashSet<string>(["CELL_1"], StringComparer.Ordinal));

        Assert.Equal(["CELL_1"], data.FilterRecordPerFile.Keys);
    }

    [Fact]
    public async Task TheProteinMatrixDataOfAnOpenProjectCarriesTheRecords()
    {
        string file = await ReportAsync("first.parquet", First);
        string project = await ProjectAsync((file, Diann(0.01, 1)));

        var (filtered, matrix) = await Sta.RunAsync(async () =>
        {
            MainWindow window = ProjectWindow.Create();
            try
            {
                await LoadProject.OpenAsync(window, project);
                var filters = LoadProject.Filters(window);
                var data = (ProteomicsData)typeof(MainWindow).GetMethod("ProteinMatrixData", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(window, null)!;
                return (filters.FilteredData!, data);
            }
            finally
            {
                window.Close();
            }
        });
        SqlitePools.Release(project);

        Assert.Equal(["CELL_1", "CELL_2"], filtered.FilterRecordPerFile.Keys.Order());
        Assert.Equal(["CELL_1", "CELL_2"], matrix.FilterRecordPerFile.Keys.Order());
        Assert.Equal(new ProteinFilterValues(0.01, 1, 0), matrix.FilterRecords().Single().Values);
        Assert.Equal(["KEEP"], matrix.ProteinQuantMatrix.Keys);   // DROP went at the import's q 0.01
    }
}
