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

    [DataFact]
    public async Task ReclassifyWithAPlateUntickedClassifiesAndStoresEveryLoadedRun()
    {
        string project = ProjectWindow.CopyGroundTruth2(_folder);
        await LoadProject.WriteGroundTruth2ReferenceAsync(_folder, project);
        int moved = LoadProject.SplitIntoTwoPlates(project);

        string[] loadedRuns = [];
        int plateFilteredRunsWhileUnticked = 0;
        int reclassified = 0;
        HashSet<string> storedAfterReclassify = [];
        string[] explorerRunsAfterRetick = [];
        Dictionary<string, CellTypePredictionResult> explorerPredictionsAfterRetick = [];

        await Sta.RunAsync(async () =>
        {
            MainWindow window = ProjectWindow.Show();
            try
            {
                await ProjectWindow.OpenAsync(window, project);
                var main = LoadProject.Field<MainControl>(window, "MainControlTab");
                var explorer = LoadProject.Field<PeptideTicControl>(window, "PeptideTicTab");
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

        // The setup did what the test needs: two plates, and unticking one left fewer runs in the filtered data.
        Assert.True(moved > 0 && moved < loadedRuns.Length, $"{moved} of {loadedRuns.Length} runs moved to the second plate.");
        Assert.Equal(loadedRuns.Length - moved, plateFilteredRunsWhileUnticked);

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
}
