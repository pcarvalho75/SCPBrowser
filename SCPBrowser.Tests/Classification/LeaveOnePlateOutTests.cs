using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Classification;

/// <summary>
/// Evaluate Classifier leaves each plate out of the reference in turn when every class has cells on two or more plates,
/// and prints that result beside the ones whose reference holds cells of the scored cell's own plate; otherwise it says
/// why it did not.
/// </summary>
public class LeaveOnePlateOutTests
{
    /// <summary>Three classes of eight cells; cells 0 to 3 of each class on plate P1, cells 4 to 7 on plate P2.</summary>
    private static (ProteomicsData data, Dictionary<string, string> plates) TwoPlates()
    {
        var data = TestProjects.ClassData(classes: 3, cellsPerClass: 8, genes: 150, seed: 31);
        var plates = data.RawFileNames.ToDictionary(r => r, r => int.Parse(r[^2..]) < 4 ? "P1" : "P2");
        return (data, plates);
    }

    private static ClassifierEvaluationService.Options Options(IReadOnlyDictionary<string, string> plates) => new()
    {
        Folds = 3, Repeats = 1, RunLoocv = true, LearningCurveSizes = [], RunSubsetStability = false, RunPlates = plates,
    };

    [Fact]
    public void ATwoPlateProjectPrintsBothNumbers()
    {
        var (data, plates) = TwoPlates();

        var report = ClassifierEvaluationService.Run(data, Options(plates));

        Assert.Equal(2, report.PlateCount);
        Assert.Equal(24, report.LeaveOnePlateOutTotal);
        Assert.NotNull(report.LeaveOnePlateOutAccuracy);
        string text = ClassifierEvaluationService.FormatSummary(report);
        Assert.Contains($"  LOOCV          : {report.LoocvAccuracy!.Value:P2}", text);
        Assert.Contains($"  leave plate out: {report.LeaveOnePlateOutAccuracy!.Value:P2}  ({report.LeaveOnePlateOutCorrect}/24)", text);
        Assert.Contains("reference from the other 1 of 2 plates only", text);
        string html = EvaluationReportBuilder.Build(report, "two plates");
        Assert.Contains("Leave-one-out", html);
        Assert.Contains("Leave one plate out", html);
    }

    [Fact]
    public void EachPlatesCellsAreCalledAsAReferenceFromTheOtherPlateAloneCallsThem()
    {
        var (data, plates) = TwoPlates();
        var report = ClassifierEvaluationService.Run(data, Options(plates));

        foreach (string plate in new[] { "P1", "P2" })
        {
            var labels = data.BiologicalConditionPerFile.Where(kv => plates[kv.Key] != plate).ToDictionary(kv => kv.Key, kv => kv.Value);
            var classifier = new QuantitativeClassifier(TranscriptomicDatabase.FromParsed(new ReferenceDataService().BuildProteomicReference(data, labels)));
            foreach (var cell in report.LeaveOnePlateOutPerCell.Where(p => plates[p.RunName] == plate))
            {
                var call = classifier.PredictCellType(CellTypeClassificationManager.ExtractProteinAbundances(data, cell.RunName), null, null, null);
                Assert.Equal(call.TopCellType, cell.PredictedLabel);
            }
        }
    }

    [Fact]
    public void WhenItCannotRunTheReportSaysWhy()
    {
        var (data, plates) = TwoPlates();

        var onePlate = ClassifierEvaluationService.Run(data, Options(plates.ToDictionary(kv => kv.Key, _ => "P1")));
        Assert.Null(onePlate.LeaveOnePlateOutAccuracy);
        Assert.Contains("leave plate out: not run: every cell is on one plate (P1).", ClassifierEvaluationService.FormatSummary(onePlate));

        // Class C1 entirely on P1.
        var c1OnOnePlate = plates.ToDictionary(kv => kv.Key, kv => kv.Key.StartsWith("C1", StringComparison.Ordinal) ? "P1" : kv.Value);
        var oneClass = ClassifierEvaluationService.Run(data, Options(c1OnOnePlate));
        Assert.Contains("not run: C1 has cells on one plate only", ClassifierEvaluationService.FormatSummary(oneClass));

        var missing = plates.Where(kv => kv.Key != "C0_cell00").ToDictionary(kv => kv.Key, kv => kv.Value);
        Assert.Contains("not run: 1 of 24 cells have no plate.", ClassifierEvaluationService.FormatSummary(ClassifierEvaluationService.Run(data, Options(missing))));

        // No plates at all: the report is as it always was.
        var none = ClassifierEvaluationService.Run(data, Options(null));
        Assert.DoesNotContain("plate", ClassifierEvaluationService.FormatSummary(none));
        Assert.DoesNotContain("Leave one plate out", EvaluationReportBuilder.Build(none, "no plates"));
    }

    [Fact]
    public async Task TheEvaluateClassifierDialogPrintsBothNumbersForATwoPlateProject()
    {
        var (data, plates) = TwoPlates();
        var plateIds = plates.ToDictionary(kv => kv.Key, kv => kv.Value == "P1" ? 1 : 2);

        string text = await Sta.RunAsync(async () =>
        {
            // Built and driven on the shared STA thread; never shown.
            var dialog = new ClassifierEvaluationDialog(data, "two plates");
            dialog.SetRunPlates(plateIds, new Dictionary<int, string> { [1] = "Plate A" });
            ((TextBox)dialog.FindName("FoldsBox")).Text = "3";
            ((TextBox)dialog.FindName("RepeatsBox")).Text = "1";
            ((CheckBox)dialog.FindName("StabilityCheck")).IsChecked = false;
            ((CheckBox)dialog.FindName("LoocvCheck")).IsChecked = true;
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

        Assert.Contains("  LOOCV          : ", text);
        Assert.Contains("  leave plate out: ", text);
        Assert.Contains("reference from the other 1 of 2 plates only", text);
    }
}
