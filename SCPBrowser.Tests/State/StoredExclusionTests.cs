using SCPBrowser.Services;
using SCPBrowser.Tests.Classification;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.State;

/// <summary>A run the project's database excludes stays out of the filtered data, with the reason recorded for it.</summary>
[Collection(TimingLogCollection.Name)] // serial with the other tests that create the main window
public sealed class StoredExclusionTests : IDisposable
{
    private const string Run = "20230929_yzc_A549_4.raw.dia";
    private readonly string _folder = TestData.NewScratchFolder("storedexcl");

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    [DataFact]
    public async Task FilterPassLeavesOutStoredExclusionsAfterTheContaminantStageAndKeepsTheirReason()
    {
        string project = ProjectWindow.CopyGroundTruth2(_folder);
        var parquet = new ParquetDataService(project);
        await new ProjectDatabaseService(project).EnsureExcludedRunsTableExistsAsync();
        int id = (await parquet.GetRawFileNameToIdMappingAsync())[Run];
        await parquet.ExcludeRunsAsync([id], "excluded by hand for a test");

        var filter = new DataFilterService { SelectedPlateIds = [1] };
        filter.SetOriginalData(GroundTruth2.Data);
        await filter.LoadStoredExclusionsAsync(new ProjectDatabaseService(project));
        await filter.ApplyFiltersAsync(parquet);

        Assert.Equal("excluded by hand for a test", filter.StoredExclusions[Run]);
        Assert.DoesNotContain(Run, filter.FilteredData.RawFileNames);
        Assert.Contains(Run, filter.ProteinCutoffFilteredData.RawFileNames);   // still there for a view to draw grey
        Assert.Equal([Run], filter.StoredExclusionExcludedRuns);
        Assert.Equal(GroundTruth2.Data.RawFileNames.Count - 1, filter.FilteredData.RawFileNames.Count);
        Assert.EndsWith("; 1 run excluded: 1 \"excluded by hand for a test\")", filter.DescribeCohort());
    }

    /// <summary>
    /// A run excluded by hand whose cell is later discarded in the Cell Plate Viewer keeps the reason it was excluded for,
    /// as every writer of the table keeps it; one never excluded gets the new reason.
    /// </summary>
    [Fact]
    public async Task ApplyingDiscardsKeepsTheReasonOfARunAlreadyExcluded()
    {
        string project = Path.Combine(_folder, "reasons.db");
        var database = new ProjectDatabaseService(project);
        await database.CreateProjectAsync("reasons", "");
        await database.EnsureExcludedRunsTableExistsAsync();
        int plate = await new PlateService(project).CreatePlateAsync(new Models.PlateInfo { PlateName = "Plate 1" });
        var runs = await Views.SyntheticReport.StoreImportAsync(project, "report.parquet", plate,
            new Dictionary<string, int> { ["byhand"] = plate, ["discarded"] = plate });
        Assert.True(await database.ExcludeRunAsync("byhand", DataFilterService.ExcludedByHandReason));

        await new ParquetDataService(project).ExcludeRunsAsync(runs.Select(run => run.RawFileId).ToList(), "cellenONE QC: discarded");
        Assert.True(await database.ExcludeRunAsync("discarded", DataFilterService.ExcludedByHandReason));

        var reasons = await database.LoadExcludedRunsAsync();
        SqlitePools.Release(project);
        Assert.Equal(new Dictionary<string, string> { ["byhand"] = "excluded by hand", ["discarded"] = "cellenONE QC: discarded" }, reasons);
    }

    /// <summary>Untick a run in the Explorer's Selected Points grid, open the project again: the run is not in the filtered data.</summary>
    [DataFact]
    public async Task RunExcludedInTheExplorerIsAbsentFromTheFilteredDataAfterReopen()
    {
        string project = ProjectWindow.CopyGroundTruth2(_folder);
        Models.ViewState export = null!;
        await Sta.RunAsync(async () =>
        {
            MainWindow window = ProjectWindow.Create();
            try
            {
                await ProjectWindow.RunActionAsync(window, new ScriptAction { Do = "open", Project = project });
                await ProjectWindow.RunActionAsync(window, new ScriptAction { Do = "showTab", Tab = "Explorer" });
                await ProjectWindow.RunActionAsync(window, new ScriptAction { Do = "excludeRun", Run = Run, From = "explorer" });
                await ProjectWindow.RunActionAsync(window, new ScriptAction { Do = "open", Project = project });
                await ProjectWindow.RunActionAsync(window, new ScriptAction { Do = "openExportPanel" });
                export = window.DescribeViews().Single(v => v.View == "Export");
            }
            finally
            {
                window.Close();
            }
        });

        Assert.Equal(GroundTruth2.Data.RawFileNames.Count - 1, export.RunSets["data"].Count);
        Assert.DoesNotContain(Run, export.RunSets["data"]);
    }
}
