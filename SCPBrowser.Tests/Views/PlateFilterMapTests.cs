using Microsoft.Data.Sqlite;
using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.Load;
using SCPBrowser.Tests.State;

namespace SCPBrowser.Tests.Views;

/// <summary>
/// The plate stage of a filter pass reads the run-to-plate map loaded with the data instead of querying the database
/// once per plate, and the map the host reloads after every load holds runs imported after the project was opened.
/// The timing log is one file for the process, so these tests run with the others that start it.
/// </summary>
[Collection(TimingLogCollection.Name)]
public class PlateFilterMapTests
{
    private static ProteomicsData Data(params string[] runs)
    {
        var data = new ProteomicsData();
        foreach (string run in runs)
        {
            data.RawFileNames.Add(run);
            data.ProteinCountPerFile[run] = 1000;
            data.PeptideCountPerFile[run] = 1000;
            data.TargetProteinRatioPerFile[run] = 0.1;
            data.ProteinQuantMatrix[$"P_{run}"] = new() { [run] = 1.0 };
        }
        return data;
    }

    private static async Task<(string Project, int Plate1, int Plate2)> ProjectAsync()
    {
        string project = Path.Combine(TestData.NewScratchFolder("platemap"), "project.db");
        await new ProjectDatabaseService(project).CreateProjectAsync("test project", "");
        var plates = new PlateService(project);
        int plate1 = await plates.CreatePlateAsync(new PlateInfo { PlateName = "Plate 1" });
        int plate2 = await plates.CreatePlateAsync(new PlateInfo { PlateName = "Plate 2" });
        await SyntheticReport.StoreImportAsync(project, "first.parquet", plate1,
            new Dictionary<string, int> { ["r1"] = plate1, ["r2"] = plate1, ["r3"] = plate2 });
        SqliteConnection.ClearAllPools();
        return (project, plate1, plate2);
    }

    [Fact]
    public async Task AFilterPassMakesNoDatabaseQueryOnceTheMapIsLoaded()
    {
        var (project, plate1, plate2) = await ProjectAsync();
        var filter = new DataFilterService { SelectedPlateIds = [plate2], ProteinCutoff = 0 };
        filter.SetOriginalData(Data("r1", "r2", "r3"));
        await filter.LoadPlateMappingAsync(new ParquetDataService(project), new PlateService(project));

        // With the project's database gone, any query in the pass would fail.
        string elsewhere = Path.Combine(TestData.NewScratchFolder("gone"), "missing.db");
        await filter.ApplyFiltersAsync(new ParquetDataService(elsewhere));
        Assert.Equal(new[] { "r3" }, filter.PlateFilteredData.RawFileNames);

        filter.SelectedPlateIds = [plate1, plate2];
        await filter.ApplyFiltersAsync(new ParquetDataService(elsewhere));
        Assert.Equal(new[] { "r1", "r2", "r3" }, filter.PlateFilteredData.RawFileNames);
    }

    [Fact]
    public async Task ARunImportedAfterTheProjectWasOpenedPassesThePlateFilter()
    {
        var (project, _, plate2) = await ProjectAsync();
        var parquet = new ParquetDataService(project);
        var plates = new PlateService(project);
        var filter = new DataFilterService { SelectedPlateIds = [plate2], ProteinCutoff = 0 };

        // At open: the map, then the data.
        await filter.LoadPlateMappingAsync(parquet, plates);
        filter.SetOriginalData(Data("r1", "r2", "r3"));
        await filter.ApplyFiltersAsync(parquet);
        Assert.Equal(new[] { "r3" }, filter.PlateFilteredData.RawFileNames);

        // A second report is imported onto plate 2, and the host's load completion runs: the new data, then the map
        // read again (the two calls MainWindow makes after SetOriginalData).
        await SyntheticReport.StoreImportAsync(project, "second.parquet", plate2, new Dictionary<string, int> { ["r4"] = plate2 });
        SqliteConnection.ClearAllPools();
        filter.SetOriginalData(Data("r1", "r2", "r3", "r4"));
        filter.InvalidatePlateMappingCache();
        await filter.LoadPlateMappingAsync(parquet, plates);
        await filter.ApplyFiltersAsync(parquet);

        Assert.Equal(new[] { "r3", "r4" }, filter.PlateFilteredData.RawFileNames);
        Assert.Equal(plate2, filter.RawFileToPlateId["r4"]);
    }

    [Fact]
    public async Task APassWithNoMapLoadedReadsItOnceAndSaysSo()
    {
        var (project, plate1, _) = await ProjectAsync();
        string log = Path.Combine(TestData.NewScratchFolder("perf"), "perf.log");
        var filter = new DataFilterService { SelectedPlateIds = [plate1], ProteinCutoff = 0 };
        filter.SetOriginalData(Data("r1", "r2", "r3"));

        PerfLog.Start(log);
        try
        {
            await filter.ApplyFiltersAsync(new ParquetDataService(project));
            await filter.ApplyFiltersAsync(new ParquetDataService(project));
        }
        finally { PerfLog.Stop(); }

        Assert.Equal(new[] { "r1", "r2" }, filter.PlateFilteredData.RawFileNames);
        var plateLines = File.ReadAllLines(log).Where(l => !l.StartsWith('#') && l.Split('\t') is { Length: 4 } f && f[1] == "plates")
            .Select(l => l.Split('\t')[3]).ToList();
        Assert.Equal(new[] { "db-queries=1 runs mapped=3 of 3", "db-queries=0 runs mapped=3 of 3" }, plateLines);
    }

    [Fact]
    public async Task AReportAddedAfterTheOpenReachesThePlateFilterOnTheNextLoad()
    {
        string folder = TestData.NewScratchFolder("reload");
        string project = await LoadProject.CreateTwoPlateProjectAsync(folder);

        // A second report, its run on the second plate, registered after the project is open; then the reload every
        // import ends with.
        var rows = Enumerable.Range(0, 20).Select(g => new ReportRow("late01", $"P{g:D4}", $"PEPTIDE{g:D4}K", 1000.0 * (20 - g))).ToList();
        string[] mapped = [], plateFiltered = [];
        await Sta.RunAsync(async () =>
        {
            MainWindow window = ProjectWindow.Create();
            try
            {
                await ProjectWindow.OpenAsync(window, project);
                await SyntheticReport.WriteAsync(Path.Combine(folder, "imports", "second.parquet"), rows);
                int plate2 = (await new PlateService(project).GetPlatesAsync()).Single(p => p.PlateName == LoadProject.SecondPlate).PlateId;
                await SyntheticReport.StoreImportAsync(project, "second.parquet", plate2, new Dictionary<string, int> { ["late01"] = plate2 });
                await window.ReloadProjectDataAsync();
                var filters = LoadProject.Filters(window);
                mapped = filters.RawFileToPlateId.Keys.ToArray();
                plateFiltered = filters.PlateFilteredData.RawFileNames.ToArray();
            }
            finally
            {
                window.Close();
            }
        });

        Assert.Contains("late01", mapped);
        Assert.Contains("late01", plateFiltered);
        Assert.Equal(LoadProject.Runs + 1, plateFiltered.Length);
    }
}
