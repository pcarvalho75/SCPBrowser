using System.Reflection;
using System.Windows.Controls;
using Microsoft.Data.Sqlite;
using SCPBrowser.Controls;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.State;

namespace SCPBrowser.Tests.Load;

/// <summary>
/// The runs of a project are the ones its database registers: a run its report file still holds after its condition was
/// deleted reaches neither the analysis data, the summary cards nor the classification input.
/// </summary>
[Collection(TimingLogCollection.Name)] // serial with the other tests that open the main window
public sealed class RegisteredRunsTests : IDisposable
{
    private readonly string _folder = TestData.NewScratchFolder("registeredruns");

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public async Task ARunOfADeletedConditionStaysOutOfTheAnalysesTheCardsAndTheClassification()
    {
        // The two-plate project with conditions A (even runs) and B (odd runs) in one report; A deleted as the Project
        // Browser deletes it: B's runs keep the import, so the report file stays and still holds A's runs.
        string project = await LoadProject.CreateTwoPlateProjectAsync(_folder);
        using (var connection = new SqliteConnection($"Data Source={project};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE raw_files SET biological_condition = CASE WHEN raw_file_id % 2 = 0 THEN 'A' ELSE 'B' END";
            command.ExecuteNonQuery();
        }
        await new ParquetDataService(project).DeleteConditionCascadeAsync("A");
        var registered = await new ParquetDataService(project).GetAllRawFileNamesAsync();
        SqlitePools.Release(project);
        Assert.Equal(LoadProject.Runs / 2, registered.Count);

        List<string> analysis = [], loaded = [], classification = [], explorer = [];
        string runsCard = "", proteinsCard = "";
        int proteins = -1;
        await Sta.RunAsync(async () =>
        {
            MainWindow window = ProjectWindow.Create();
            try
            {
                await LoadProject.OpenAsync(window, project);
                await ProjectWindow.Field<PeptideTicControl>(window, "PeptideTicTab").WhenChartIdleAsync();
                var main = ProjectWindow.Field<MainControl>(window, "MainControlTab");
                analysis = main.AnalysisData!.RawFileNames.ToList();
                loaded = main.LoadedData!.RawFileNames.ToList();
                proteins = main.AnalysisData.TotalProteinGroups;
                runsCard = ProjectWindow.Field<TextBlock>(main, "TotalRunsText").Text;
                proteinsCard = ProjectWindow.Field<TextBlock>(main, "TotalProteinsText").Text;
                var input = (ProteomicsData?)typeof(MainWindow).GetProperty("ClassificationData", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(window);
                classification = input!.RawFileNames.ToList();
                explorer = ProjectWindow.Field<PeptideTicControl>(window, "PeptideTicTab").GetCurrentData().RawFileNames.ToList();
            }
            finally
            {
                window.Close();
            }
        });
        SqlitePools.Release(project);

        Assert.Equal(registered.Order(StringComparer.Ordinal), analysis.Order(StringComparer.Ordinal));
        Assert.Equal(registered.Order(StringComparer.Ordinal), loaded.Order(StringComparer.Ordinal));
        Assert.Equal(registered.Order(StringComparer.Ordinal), classification.Order(StringComparer.Ordinal));
        Assert.Equal(registered.Order(StringComparer.Ordinal), explorer.Order(StringComparer.Ordinal));
        Assert.Equal((LoadProject.Runs / 2).ToString(), runsCard);
        Assert.Equal(proteins.ToString(), proteinsCard);
    }

    /// <summary>
    /// A project whose import file was replaced by another of the same name (what importing "report.parquet" over
    /// "Report.parquet" did): the open says which registered runs the file does not hold, and the title keeps saying the
    /// data are partial.
    /// </summary>
    [Fact]
    public async Task RunsTheirImportFileDoesNotHoldAreReported()
    {
        string project = await LoadProject.CreateTwoPlateProjectAsync(_folder);
        var service = new ParquetDataService(project);
        int import = (await service.GetMostRecentImportIdAsync())!.Value;
        int plate = (await new PlateService(project).GetPlatesAsync())[0].PlateId;
        await service.InsertRawFilesAsync(import, [new() { RawFileName = "lost_1", PlateId = plate }, new() { RawFileName = "lost_2", PlateId = plate }]);
        SqlitePools.Release(project);

        using var messages = TestMessages.Start();
        string? note = null;
        int loaded = 0;
        await Sta.RunAsync(async () =>
        {
            MainWindow window = ProjectWindow.Create();
            try
            {
                await ProjectWindow.OpenAsync(window, project);
                note = (string?)typeof(MainWindow).GetField("_partialDataNote", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(window);
                loaded = ProjectWindow.Field<MainControl>(window, "MainControlTab").LoadedData!.RawFileNames.Count;
            }
            finally
            {
                window.Close();
            }
        });
        SqlitePools.Release(project);

        Assert.Equal(LoadProject.Runs, loaded);
        var message = Assert.Single(messages, m => m.IsProblem);
        Assert.Equal("Partial Data - Runs Not Found", message.Caption);
        Assert.Contains("lost_1  (import report.parquet)", message.Text);
        Assert.Contains("lost_2", message.Text);
        Assert.Equal("PARTIAL DATA (2 registered runs are not in the import files)", note);
    }

    /// <summary>Three runs: r1 and r2 see P1 and P2, r3 alone sees P3; peptides by run.</summary>
    private static ProteomicsData ThreeRuns() => new()
    {
        RawFileNames = ["r1", "r2", "r3"],
        ProteinCountPerFile = new() { ["r1"] = 2, ["r2"] = 2, ["r3"] = 1 },
        PeptideCountPerFile = new() { ["r1"] = 2, ["r2"] = 1, ["r3"] = 1 },
        TotalIonCurrentPerFile = new() { ["r1"] = 30, ["r2"] = 20, ["r3"] = 5 },
        TargetProteinRatioPerFile = new() { ["r1"] = 0.1, ["r2"] = 0.2, ["r3"] = 0.3 },
        BiologicalConditionPerFile = new() { ["r1"] = "A", ["r2"] = "B", ["r3"] = "A" },
        ProteinQuantMatrix = new()
        {
            ["P1"] = new() { ["r1"] = 10, ["r2"] = 15 },
            ["P2"] = new() { ["r1"] = 20, ["r2"] = 5 },
            ["P3"] = new() { ["r3"] = 5 },
        },
        ProteinToGeneMap = new() { ["P1"] = "G1", ["P2"] = "G2", ["P3"] = "G3" },
        ProteinsPerFile = new() { ["r1"] = ["P1", "P2"], ["r2"] = ["P1", "P2"], ["r3"] = ["P3"] },
        PeptidesPerFile = new() { ["r1"] = ["AAK", "CCK"], ["r2"] = ["AAK"], ["r3"] = ["DDK"] },
        AllPeptideSequences = ["AAK", "CCK", "DDK"],
        TotalRawFiles = 3,
        TotalProteinGroups = 3,
        TotalPeptides = 3,
    };

    [Fact]
    public void DataWhoseRunsAreAllRegisteredIsLeftAsLoaded()
    {
        var data = ThreeRuns();
        var matrix = data.ProteinQuantMatrix;

        var removed = RegisteredRuns.KeepOnly(data, new HashSet<string>(["r1", "r2", "r3", "r9"], StringComparer.Ordinal));

        Assert.Empty(removed);
        Assert.Same(matrix, data.ProteinQuantMatrix);
        Assert.Equal(["r1", "r2", "r3"], data.RawFileNames);
        Assert.Equal((3, 3, 3), (data.TotalRawFiles, data.TotalProteinGroups, data.TotalPeptides));
    }

    [Fact]
    public void AnUnregisteredRunLeavesEveryMapAndTheCountsAreMadeAgain()
    {
        var data = ThreeRuns();

        var removed = RegisteredRuns.KeepOnly(data, new HashSet<string>(["r2", "r3"], StringComparer.Ordinal));

        Assert.Equal(["r1"], removed);
        Assert.Equal(["r2", "r3"], data.RawFileNames);
        foreach (var map in new System.Collections.IDictionary[] { data.ProteinCountPerFile, data.PeptideCountPerFile,
                     data.TotalIonCurrentPerFile, data.TargetProteinRatioPerFile, data.BiologicalConditionPerFile,
                     data.ProteinsPerFile, data.PeptidesPerFile })
            Assert.False(map.Contains("r1"));
        Assert.Equal(15.0, data.ProteinQuantMatrix["P1"]["r2"]);
        Assert.False(data.ProteinQuantMatrix["P1"].ContainsKey("r1"));
        Assert.Equal((2, 3, 2), (data.TotalRawFiles, data.TotalProteinGroups, data.TotalPeptides));   // CCK was r1's alone
        Assert.Equal(["AAK", "DDK"], data.AllPeptideSequences.Order());

        // A protein seen only in runs taken out goes with them.
        RegisteredRuns.KeepOnly(data, new HashSet<string>(["r2"], StringComparer.Ordinal));
        Assert.Equal(["P1", "P2"], data.ProteinQuantMatrix.Keys.Order());
        Assert.Equal((1, 2, 1), (data.TotalRawFiles, data.TotalProteinGroups, data.TotalPeptides));
    }

    /// <summary>
    /// The three runs with two groups Orion identifies without a protein quantity: P4 in r2 and r3, P5 in r1 alone. The
    /// reader counts both, each with an empty row.
    /// </summary>
    private static ProteomicsData ThreeRunsWithUnquantifiedGroups()
    {
        var data = ThreeRuns();
        data.ProteinQuantMatrix["P4"] = new();
        data.ProteinQuantMatrix["P5"] = new();
        data.ProteinsPerFile = new() { ["r1"] = ["P1", "P2", "P5"], ["r2"] = ["P1", "P2", "P4"], ["r3"] = ["P3", "P4"] };
        data.ProteinCountPerFile = new() { ["r1"] = 3, ["r2"] = 3, ["r3"] = 2 };
        data.TotalProteinGroups = 5;
        return data;
    }

    [Fact]
    public void ARemovedRunTakesOnlyTheProteinsNoRunLeftHolds()
    {
        var data = ThreeRunsWithUnquantifiedGroups();

        RegisteredRuns.KeepOnly(data, new HashSet<string>(["r2", "r3"], StringComparer.Ordinal));

        Assert.Equal(["P1", "P2", "P3", "P4"], data.ProteinQuantMatrix.Keys);   // P5 was r1's alone; P4 has no value anywhere
        Assert.Equal(4, data.TotalProteinGroups);
        Assert.Equal(data.CountDistinctAcrossRuns(data.RawFileNames).Proteins, data.TotalProteinGroups);
    }

    [Fact]
    public void AFilteredCopyHoldsTheProteinsItsRunsHoldWithAValueOrWithout()
    {
        var data = ThreeRunsWithUnquantifiedGroups();

        var copy = new DataFilterService().SubsetRuns(data, ["r2", "r3"]);

        Assert.Equal(["P1", "P2", "P3", "P4"], copy.ProteinQuantMatrix.Keys);
        Assert.Equal(4, copy.TotalProteinGroups);
        Assert.Empty(copy.ProteinQuantMatrix["P4"]);
        // A run that holds neither P3 nor P4 leaves both, and P1's value of the run left out is not in the copy.
        var one = new DataFilterService().SubsetRuns(data, ["r1"]);
        Assert.Equal(["P1", "P2", "P5"], one.ProteinQuantMatrix.Keys);
        Assert.Equal(["r1"], one.ProteinQuantMatrix["P1"].Keys);
    }
}
