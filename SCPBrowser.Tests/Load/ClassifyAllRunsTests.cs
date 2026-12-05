using System.Reflection;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.State;

namespace SCPBrowser.Tests.Load;

/// <summary>
/// Cells are classified on every loaded run, whatever plates are ticked: the plate filter decides which classified runs
/// the Explorer draws, never which runs are classified or stored.
/// </summary>
[Collection(TimingLogCollection.Name)] // serial with the other tests that open the main window
public sealed class ClassifyAllRunsTests : IDisposable
{
    private readonly string _folder = TestData.NewScratchFolder("classifyall");

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private sealed class NoProgress : IProgressReporter
    {
        public void ReportMessage(string message) { }
        public void ReportProgress(string progressDetail) { }
    }

    [Fact]
    public async Task ReclassifyWithAPlateUntickedClassifiesAndStoresEveryLoadedRun()
    {
        string project = await LoadProject.CreateTwoPlateProjectAsync(_folder);

        string[] loadedRuns = [];
        int plateFilteredRunsWhileUnticked = 0;
        int reclassified = 0;
        HashSet<string> storedAfterReclassify = [];
        string[] explorerRunsAfterRetick = [];
        Dictionary<string, CellTypePredictionResult> explorerPredictionsAfterRetick = [];

        await Sta.RunAsync(async () =>
        {
            MainWindow window = ProjectWindow.Create();
            try
            {
                await ProjectWindow.OpenAsync(window, project);
                var main = ProjectWindow.Field<MainControl>(window, "MainControlTab");
                var explorer = ProjectWindow.Field<PeptideTicControl>(window, "PeptideTicTab");
                loadedRuns = main.LoadedData!.RawFileNames.ToArray();

                await LoadProject.SetPlateTickedAsync(window, LoadProject.SecondPlate, ticked: false);
                plateFilteredRunsWhileUnticked = LoadProject.Filters(window).PlateFilteredData.RawFileNames.Count;

                // Reclassify, as the reference browser's Reclassify button does, without its closing message.
                MethodInfo reclassify = typeof(MainWindow).GetMethod("ReclassifyAllRunsAsync",
                    BindingFlags.Instance | BindingFlags.NonPublic)!;
                var predictions = await (Task<Dictionary<string, CellTypePredictionResult>?>)reclassify.Invoke(window,
                    ["Quantitative", null, null, null, new NoProgress()])!;
                reclassified = predictions?.Count ?? 0;
                storedAfterReclassify = LoadProject.StoredLabelRuns(project);

                await LoadProject.SetPlateTickedAsync(window, LoadProject.SecondPlate, ticked: true);
                explorerRunsAfterRetick = explorer.GetCurrentData().RawFileNames.ToArray();
                explorerPredictionsAfterRetick = explorer.GetCellTypePredictions() ?? [];
            }
            finally
            {
                window.Close();
            }
        });

        // The setup did what the test needs: unticking the second plate left half of the runs in the filtered data.
        Assert.Equal(LoadProject.Runs, loadedRuns.Length);
        Assert.Equal(LoadProject.Runs / 2, plateFilteredRunsWhileUnticked);

        // Every loaded run was classified and stored, not only the runs of the ticked plate.
        Assert.Equal(loadedRuns.Length, reclassified);
        Assert.Equal(loadedRuns.OrderBy(r => r, StringComparer.Ordinal),
                     storedAfterReclassify.OrderBy(r => r, StringComparer.Ordinal));

        // With the plate ticked again, every run the Explorer shows, and every loaded run, has a class.
        Assert.NotEmpty(explorerRunsAfterRetick);
        string[] unclassified = loadedRuns.Concat(explorerRunsAfterRetick).Distinct()
            .Where(r => !explorerPredictionsAfterRetick.TryGetValue(r, out var p) || string.IsNullOrEmpty(p.TopCellType))
            .ToArray();
        Assert.True(unclassified.Length == 0,
            $"{unclassified.Length} runs have no class after the plate was ticked again, e.g. {string.Join(", ", unclassified.Take(3))}.");
    }

    /// <summary>The rows of a tab-separated export, each keyed by its first column, as column name to value.</summary>
    private static Dictionary<string, Dictionary<string, string>> ReadTsv(string path)
    {
        string[] lines = File.ReadAllLines(path);
        string[] header = lines[0].Split('\t');
        return lines.Skip(1).Select(l => l.Split('\t'))
            .ToDictionary(cells => cells[0], cells => header.Zip(cells).ToDictionary(p => p.First, p => p.Second));
    }

    [Fact]
    public async Task DiagnosticsExportsWithAPlateUntickedDescribeEveryRunAsWithEveryPlateTicked()
    {
        string project = await LoadProject.CreateTwoPlateProjectAsync(_folder);

        string allTicked = Path.Combine(_folder, "all_plates.tsv");
        string unticked = Path.Combine(_folder, "one_plate_unticked.tsv");
        string allTickedPresence = "", untickedPresence = "";
        HashSet<string> measuredRuns = [];
        int loadedRunCount = 0;

        await Sta.RunAsync(async () =>
        {
            MainWindow window = ProjectWindow.Create();
            try
            {
                await ProjectWindow.OpenAsync(window, project);
                var main = ProjectWindow.Field<MainControl>(window, "MainControlTab");
                ProteomicsData loaded = main.AnalysisData!;
                loadedRunCount = loaded.RawFileNames.Count;
                measuredRuns = loaded.ProteinQuantMatrix.Values
                    .SelectMany(perRun => perRun.Where(v => v.Value > 0).Select(v => v.Key))
                    .ToHashSet(StringComparer.Ordinal);

                // The two exports, as the Explorer's Export Diagnostics button writes them, without its dialogs.
                MethodInfo export = typeof(MainWindow).GetMethod("ExportDiagnosticsFilesAsync",
                    BindingFlags.Instance | BindingFlags.NonPublic)!;
                allTickedPresence = await (Task<string>)export.Invoke(window, [allTicked, new NoProgress()])!;

                await LoadProject.SetPlateTickedAsync(window, LoadProject.SecondPlate, ticked: false);
                MethodInfo reclassify = typeof(MainWindow).GetMethod("ReclassifyAllRunsAsync",
                    BindingFlags.Instance | BindingFlags.NonPublic)!;
                await (Task<Dictionary<string, CellTypePredictionResult>?>)reclassify.Invoke(window,
                    ["Quantitative", null, null, null, new NoProgress()])!;
                untickedPresence = await (Task<string>)export.Invoke(window, [unticked, new NoProgress()])!;
            }
            finally
            {
                window.Close();
            }
        });

        var before = ReadTsv(allTicked);
        var after = ReadTsv(unticked);
        Assert.Equal(loadedRunCount, after.Count);
        Assert.True(measuredRuns.Count > 0, "No loaded run has a measured value.");

        // Each run is described by its own measurements, whatever plates are ticked.
        foreach (var (run, row) in after)
        {
            Assert.True(before.ContainsKey(run), $"{run} is exported only with a plate unticked.");
            Assert.Equal(before[run]["ProteinsDetected"], row["ProteinsDetected"]);
            Assert.Equal(before[run]["GenesMatched"], row["GenesMatched"]);
            if (measuredRuns.Contains(run))
                Assert.True(int.Parse(row["ProteinsDetected"]) > 0, $"{run} has measured proteins but is exported with none.");
        }

        // The gene presence fractions count the same cells in numerator and denominator in both states.
        Assert.Equal(File.ReadAllText(allTickedPresence), File.ReadAllText(untickedPresence));
    }
}
