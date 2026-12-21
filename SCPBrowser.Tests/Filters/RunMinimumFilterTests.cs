using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Filters;

/// <summary>
/// The run minimum counts after the protein filters: a run the filters push below the minimum protein groups leaves the
/// analysis like any other run below it, the import dialog's count of runs pushed below names the same run, and the same
/// report imported without filters keeps the run.
/// </summary>
public sealed class RunMinimumFilterTests : IDisposable
{
    private readonly ScratchFolder _scratch = TestData.Scratch("runminimumfilter");

    public void Dispose() => _scratch.Dispose();

    // CELL_1 has three groups, one of them (DROP) at 0.02; CELL_2 has three that pass.
    private static readonly FilterRow[] Report =
    [
        new("CELL_1", "G1", "A1", 10, 0.002f),
        new("CELL_1", "G2", "A2", 10, 0.002f),
        new("CELL_1", "DROP", "D1", 10, 0.02f),
        new("CELL_2", "G1", "B1", 10, 0.002f),
        new("CELL_2", "G2", "B2", 10, 0.002f),
        new("CELL_2", "G3", "B3", 10, 0.002f),
    ];

    private async Task<(string Project, string File, int Plate)> ProjectAsync(string name, ImportOptions? options)
    {
        string folder = Path.Combine(_scratch.Path, name);
        Directory.CreateDirectory(folder);
        string project = Path.Combine(folder, "project.db"), file = Path.Combine(folder, "report.parquet");
        await FilterReport.WriteAsync(file, Report);
        await new ProjectDatabaseService(project).CreateProjectAsync(name, "");
        int plate = await new PlateService(project).CreatePlateAsync(new PlateInfo { PlateName = "Plate 1" });
        await new ParquetDataService(project).WriteImportAsync(new ParquetImportInfo
        {
            PlateId = plate, FileName = "report.parquet", FileHash = name, ImportTimestamp = DateTime.Now, CellCount = 2,
            Engine = SearchEngines.DiaNn, ImportOptionsJson = options?.ToJson(),
        }, [new RawFileInfo { RawFileName = "CELL_1", PlateId = plate }, new RawFileInfo { RawFileName = "CELL_2", PlateId = plate }],
            file, replacedImportId: null);
        SqlitePools.Release(project);
        return (project, file, plate);
    }

    private static async Task<List<string>> AnalysedRunsAsync(string project, string file, int plate, int minimum)
    {
        var parquet = new ParquetDataService(project);
        var data = await parquet.LoadMultipleParquetFilesAsync([file], ColumnMapping.CreateDiannDefault());
        var filter = new DataFilterService { SelectedPlateIds = [plate], ProteinCutoff = minimum };
        filter.SetOriginalData(data);
        await filter.ApplyFiltersAsync(parquet);
        SqlitePools.Release(project);
        return filter.FilteredData!.RawFileNames;
    }

    [Fact]
    public async Task ARunTheFiltersPushBelowTheMinimumLeavesTheAnalysis()
    {
        var options = new ImportOptions { ProteinGroupQ = 0.01, MinimumPeptides = 1 };
        var (filtered, file, plate) = await ProjectAsync("filtered", options);
        var (plain, plainFile, plainPlate) = await ProjectAsync("plain", null);

        Assert.Equal(["CELL_2"], await AnalysedRunsAsync(filtered, file, plate, minimum: 3));   // CELL_1 is left with 2 groups
        Assert.Equal(["CELL_1", "CELL_2"], await AnalysedRunsAsync(plain, plainFile, plainPlate, minimum: 3));
        Assert.Equal(["CELL_1", "CELL_2"], await AnalysedRunsAsync(filtered, file, plate, minimum: 2));

        // The import dialog's count of runs pushed below the minimum names the same run, before the import.
        var preview = await new ParquetDataService().ReadImportPreviewAsync(file, SearchEngines.DiaNn, options);
        Assert.Equal(["CELL_1"], preview.ProteinFilter!.Summarize(ProteinFilterValues.From(options), runMinimum: 3).RunsBelowMinimum);
    }
}
