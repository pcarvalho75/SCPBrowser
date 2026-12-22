using SCPBrowser.Services;
using SCPBrowser.Tests.Classification;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.State;

/// <summary>The cohort line of a report states the filter exactly as it is applied.</summary>
public sealed class CohortDescriptionTests : IDisposable
{
    private readonly string _folder = TestData.NewScratchFolder("cohort");

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    [DataFact]
    public async Task ContaminantCutoffIsPrintedWithThePrecisionTheFilterCompares()
    {
        // Three GroundTruth2 runs (plate 1 of the copied project), all above the protein cutoff. The slider gives a
        // continuous cutoff: 50.4% keeps a run at 0.503, which "0.50 or less" would wrongly exclude.
        string project = ProjectWindow.CopyGroundTruth2(_folder);
        string[] runs = GroundTruth2.Data.RawFileNames.Take(3).ToArray();
        var data = new ProteomicsData();
        double[] ratios = [0.503, 0.505, 0.1];
        for (int i = 0; i < runs.Length; i++)
        {
            data.RawFileNames.Add(runs[i]);
            data.ProteinCountPerFile[runs[i]] = 1000;
            data.PeptideCountPerFile[runs[i]] = 1000;
            data.TargetProteinRatioPerFile[runs[i]] = ratios[i];
            data.ProteinQuantMatrix[$"P{i}"] = new() { [runs[i]] = 1.0 };
        }

        var filter = new DataFilterService { SelectedPlateIds = [1], ContaminantRatioCutoff = 0.504 };
        filter.SetOriginalData(data);
        await filter.ApplyFiltersAsync(new ParquetDataService(project));

        Assert.Equal([runs[0], runs[2]], filter.FilteredData.RawFileNames);
        Assert.Contains("contaminant ratio 0.504 or less (1 runs above it)", filter.DescribeCohort());
    }

    /// <summary>
    /// The runs the project excludes are counted by the reason recorded for each, and those an earlier filter had already
    /// left out are said to be: image QC never reads as "excluded by hand".
    /// </summary>
    [Fact]
    public async Task ExcludedRunsAreCountedByTheirReasons()
    {
        string project = Path.Combine(_folder, "exclusions.db");
        var database = new ProjectDatabaseService(project);
        await database.CreateProjectAsync("exclusions", "");
        await database.EnsureExcludedRunsTableExistsAsync();
        int plate = await new PlateService(project).CreatePlateAsync(new Models.PlateInfo { PlateName = "Plate 1" });
        string[] runs = ["a", "b", "c", "d", "e"];
        await Views.SyntheticReport.StoreImportAsync(project, "report.parquet", plate, runs.ToDictionary(run => run, _ => plate));
        var data = new ProteomicsData { RawFileNames = [.. runs] };
        foreach (string run in runs)
            data.ProteinCountPerFile[run] = data.PeptideCountPerFile[run] = run == "d" ? 10 : 1000;   // d is below the cutoff
        data.ProteinQuantMatrix["P1"] = runs.ToDictionary(run => run, _ => 1.0);

        async Task<string> DescribeAsync(params (string Run, string Reason)[] excluded)
        {
            await database.ClearExcludedRunsAsync();
            foreach (var (run, reason) in excluded)
                Assert.True(await database.ExcludeRunAsync(run, reason));
            var filter = new DataFilterService { SelectedPlateIds = [plate] };
            filter.SetOriginalData(data);
            await filter.LoadStoredExclusionsAsync(database);
            await filter.ApplyFiltersAsync(new ParquetDataService(project));
            string text = filter.DescribeCohort();
            return text[(text.LastIndexOf("; ", StringComparison.Ordinal) + 2)..^1];
        }

        Assert.Equal("0 runs excluded", await DescribeAsync());
        Assert.Equal("1 run excluded: 1 \"excluded by hand\"", await DescribeAsync(("a", DataFilterService.ExcludedByHandReason)));
        Assert.Equal("4 runs excluded: 2 \"cellenONE QC: discarded\", 1 with no reason recorded, 1 \"excluded by hand\", " +
                     "1 of them already left out by the filters before",
            await DescribeAsync(("a", DataFilterService.ExcludedByHandReason), ("b", "cellenONE QC: discarded"), ("d", "cellenONE QC: discarded"), ("e", null!)));
        SqlitePools.Release(project);
    }
}
