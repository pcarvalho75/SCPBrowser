using System.Reflection;
using SCPBrowser.Services;
using SCPBrowser.Tests.Classification;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.State;

/// <summary>The classifier benchmark runs on the cells the filters keep, and its report says which cells those are.</summary>
[Collection(TimingLogCollection.Name)] // serial with the other tests that open the main window
public sealed class EvaluationCohortTests : IDisposable
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private readonly string _folder = TestData.NewScratchFolder("evalcohort");

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static async Task<(ProteomicsData Data, string? Name)> InputAsync(MainWindow window)
    {
        var tuple = await (Task<(ProteomicsData?, string?)>)typeof(MainWindow).GetMethod("EvaluationInputAsync", Private)!.Invoke(window, null)!;
        return (tuple.Item1 ?? throw new InvalidOperationException("No data to evaluate."), tuple.Item2);
    }

    [DataFact]
    public async Task MovingTheProteinCutoffChangesTheCellsInTheReportAndItsHeaderNamesTheCohort()
    {
        string project = ProjectWindow.CopyGroundTruth2(_folder);
        int runsAtOpen = 0, cutoff = 0, expectedRuns = 0;
        ProteomicsData? cohort = null;
        string? name = null;

        await Sta.RunAsync(async () =>
        {
            MainWindow window = ProjectWindow.Create();
            try
            {
                await ProjectWindow.OpenAsync(window, project);
                ProteomicsData atOpen = (await InputAsync(window)).Data;
                runsAtOpen = atOpen.RawFileNames.Count;

                // A cutoff near the median protein count, so that about half of the runs fall below it.
                List<int> counts = atOpen.ProteinCountPerFile.Values.OrderBy(v => v).ToList();
                cutoff = counts[counts.Count / 2];
                expectedRuns = atOpen.ProteinCountPerFile.Count(kv => kv.Value >= cutoff);

                // The path the Max/Min Proteins spinner takes once its debounce fires.
                await (Task)typeof(MainWindow).GetMethod("ApplyProteinCutoffAsync", Private)!.Invoke(window, [cutoff])!;
                await Task.Delay(100);
                (cohort, name) = await InputAsync(window);
            }
            finally
            {
                window.Close();
            }
        });

        Assert.True(expectedRuns < runsAtOpen, "The chosen cutoff removed no run; the test proved nothing.");
        Assert.Equal(expectedRuns, cohort!.RawFileNames.Count);
        Assert.All(cohort.RawFileNames, r => Assert.True(cohort.ProteinCountPerFile[r] >= cutoff, r));

        Assert.NotNull(name);
        Assert.Contains("filtered cohort", name);
        Assert.Contains($"{expectedRuns} of {runsAtOpen} runs", name);
        Assert.Contains($"protein groups {cutoff} or more", name);

        // The report built from that input counts those cells and carries that header.
        var classes = new HashSet<string>(GroundTruth2.Classes, StringComparer.OrdinalIgnoreCase);
        var options = new ClassifierEvaluationService.Options
        {
            IncludeConditions = classes,
            Folds = 2,
            Repeats = 1,
            RunLoocv = false,
            LearningCurveSizes = [],
            RunSubsetStability = false,
            UseQuantitativeScorer = true,
            CalibrateQuantWeights = false,
        };
        ClassifierEvaluationService.Report report = ClassifierEvaluationService.Run(cohort, options);
        int expectedCells = cohort.RawFileNames.Count(r =>
            cohort.BiologicalConditionPerFile.TryGetValue(r, out string? c) && c != null && classes.Contains(c));
        Assert.Equal(expectedCells, report.TotalCells);

        string html = EvaluationReportBuilder.Build(report, name);
        Assert.Contains($"{report.TotalCells} cells", html);
        Assert.Contains("filtered cohort", html);
        Assert.Contains($"protein groups {cutoff} or more", html);
    }
}
