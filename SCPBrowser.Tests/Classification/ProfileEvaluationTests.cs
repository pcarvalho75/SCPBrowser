using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using Xunit.Abstractions;

namespace SCPBrowser.Tests.Classification;

/// <summary>
/// Evaluate Classifier knows the Profile method: a Profile project opens the dialog on Profile, the report names it, and
/// the harness scores each cell through the same Profile classifier the app classifies with.
/// </summary>
public class ProfileEvaluationTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData("Profile", "Profile")]
    [InlineData("Standard", "Standard")]
    [InlineData("Quantitative", "Quantitative")]
    [InlineData("Marker", "Quantitative")]
    [InlineData(null, "Quantitative")]
    public void TheDialogOpensOnTheProjectsMethod(string? projectMethod, string selected)
    {
        var data = TestProjects.ClassData(classes: 3, cellsPerClass: 6, genes: 100, seed: 41);

        string chosen = Sta.Run(() =>
        {
            var dialog = new ClassifierEvaluationDialog(data, "methods");   // never shown
            dialog.PreselectScorer(projectMethod!);
            string result = dialog.SelectedScorer;
            dialog.Close();
            return result;
        });

        Assert.Equal(selected, chosen);
    }

    [Fact]
    public async Task ADialogOpenedOnAProfileProjectBenchmarksProfileAndItsReportNamesIt()
    {
        var data = TestProjects.ClassData(classes: 3, cellsPerClass: 6, genes: 100, seed: 41);

        string text = await Sta.RunAsync(async () =>
        {
            var dialog = new ClassifierEvaluationDialog(data, "profile project");
            dialog.PreselectScorer(ClassifierMethods.Profile);
            ((TextBox)dialog.FindName("FoldsBox")).Text = "3";
            ((TextBox)dialog.FindName("RepeatsBox")).Text = "1";
            ((CheckBox)dialog.FindName("StabilityCheck")).IsChecked = false;
            typeof(ClassifierEvaluationDialog).GetMethod("Run_Click", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(dialog, [dialog, new RoutedEventArgs()]);
            var status = (TextBlock)dialog.FindName("StatusText");
            var limit = System.Diagnostics.Stopwatch.StartNew();
            while (status.Text != "Done." && status.Text != "Failed." && limit.Elapsed < TimeSpan.FromSeconds(60))
                await Task.Delay(20);
            string result = ((TextBox)dialog.FindName("ResultsBox")).Text;
            dialog.Close();
            return result;
        });

        Assert.StartsWith("Scorer          : Profile classifier", text);
    }

    /// <summary>Every leave-one-out call of the harness equals the app's Profile classifier on the reference of the other cells.</summary>
    private static int Differences(ProteomicsData data, Dictionary<string, string> labels, ClassifierEvaluationService.Report report)
    {
        int differ = 0;
        foreach (var cell in report.LoocvPerCell)
        {
            // The reference the app builds from the other cells, and the app's own Profile classifier.
            var others = labels.Where(kv => kv.Key != cell.RunName).ToDictionary(kv => kv.Key, kv => kv.Value);
            var classifier = new ProfileMethodClassifier(TranscriptomicDatabase.FromParsed(new ReferenceDataService().BuildProteomicReference(data, others)));
            var call = classifier.PredictCellType(CellTypeClassificationManager.ExtractProteinAbundances(data, cell.RunName), null, null, null);
            if (call.TopCellType != cell.PredictedLabel) differ++;
        }
        return differ;
    }

    [Fact]
    public void LeaveOneOutTheHarnessCallsEveryCellAsTheAppsProfileClassifierDoes()
    {
        var data = TestProjects.ClassData(classes: 3, cellsPerClass: 8, genes: 150, seed: 43);
        var labels = data.BiologicalConditionPerFile.ToDictionary(kv => kv.Key, kv => kv.Value);

        var report = ClassifierEvaluationService.Run(data, new ClassifierEvaluationService.Options
        {
            Folds = 2, Repeats = 1, RunLoocv = true, LearningCurveSizes = [], RunSubsetStability = false, UseProfileMethod = true,
        });

        Assert.Contains("Profile classifier", report.ScorerName);
        Assert.Equal(24, report.LoocvPerCell.Count);
        Assert.Equal(0, Differences(data, labels, report));
    }

    [BenchmarkFact]
    [Trait(TestCategory.Name, TestCategory.Slow)]
    public void OnGroundTruth2LeaveOneOutTheHarnessCallsEveryCellAsTheAppsProfileClassifierDoes()
    {
        var data = GroundTruth2.Data;
        var labels = data.BiologicalConditionPerFile.Where(kv => GroundTruth2.Classes.Contains(kv.Value)).ToDictionary(kv => kv.Key, kv => kv.Value);
        var options = GroundTruth2.LeaveOneOutOptions(quantitative: false);
        options.UseProfileMethod = true;
        options.Folds = 2;

        var report = ClassifierEvaluationService.Run(data, options);

        Assert.Contains("Profile classifier", report.ScorerName);
        Assert.Equal(90, report.LoocvPerCell.Count);
        int differ = Differences(data, labels, report);
        output.WriteLine($"{report.LoocvCorrect}/{report.LoocvTotal} correct; {differ} calls differ from the app's classifier");
        Assert.Equal(0, differ);
    }
}
