using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Classification;

/// <summary>
/// Two outcomes are kept apart: Undetermined, a call below the confidence threshold, and Unassigned, a cell no class
/// claims. Raising the threshold moves cells only into Undetermined, in the marker and the profile paths: a Profile
/// result read on its reference's own scale takes the threshold on its margin percentile, one without that scale keeps
/// its class. The Explorer's state dump counts both outcomes and its legend holds both. The Explorer tests move the
/// process's confidence threshold setting, so the class runs alone.
/// </summary>
[Collection(RunsAloneCollection.Name)]
public class OutcomeTests
{
    private static CellTypePredictionResult Result(string call, double confidence, string method = "Quantitative") => new()
    {
        TopCellType = call,
        Confidence = confidence,
        ScorerMethod = method,
        Scores = new Dictionary<string, CellTypeScore> { [call] = new CellTypeScore() },
    };

    /// <summary>
    /// A Profile result: on the reference's own scale when <paramref name="percentile"/> is given (its confidence is
    /// then that percentile), otherwise with its raw decision margin as the confidence.
    /// </summary>
    private static CellTypePredictionResult Profile(string call, double percentile = double.NaN, double margin = 0.05)
    {
        var result = Result(call, double.IsNaN(percentile) ? margin : percentile, ClassifierMethods.Profile);
        result.DecisionMargin = margin;
        result.MarginPercentile = percentile;
        return result;
    }

    /// <summary>
    /// Profile results against a reference with its scale: two cells of C0 at percentiles 0.9 and 0.3, one cell outside
    /// the reference (Unassigned, percentile 0.01); and one result kept from a reference without the scale (raw margin).
    /// </summary>
    private static Dictionary<string, CellTypePredictionResult> StoredProfile() => new()
    {
        ["run1"] = Profile("C0", 0.9),
        ["run2"] = Profile("C1", 0.3),
        ["run3"] = Profile(CellTypePredictionResult.Unassigned, 0.01),
        ["run4"] = Profile("C1"),
    };

    /// <summary>Two classified cells (confidence 0.9 and 0.3) and two Unassigned ones, from the marker panels and a profile method.</summary>
    private static Dictionary<string, CellTypePredictionResult> Stored() => new()
    {
        ["run1"] = Result("A", 0.9),
        ["run2"] = Result("B", 0.3),
        ["run3"] = Result(CellTypePredictionResult.Unassigned, 0.1, MarkerClassificationService.MarkerScorerMethod),
        ["run4"] = Result(CellTypePredictionResult.Unassigned, 0.0),
    };

    private static (int undetermined, int unassigned) Count(Dictionary<string, CellTypePredictionResult> shown) =>
        (shown.Values.Count(p => p.TopCellType == ConfidenceThresholdView.Undetermined),
         shown.Values.Count(p => p.TopCellType == CellTypePredictionResult.Unassigned));

    [Fact]
    public void RaisingTheThresholdMovesCellsOnlyIntoUndetermined()
    {
        var stored = Stored();

        var low = ConfidenceThresholdView.Apply(stored, 0.5)!;
        var high = ConfidenceThresholdView.Apply(stored, 0.95)!;

        Assert.Equal((1, 2), Count(low));
        Assert.Equal((2, 2), Count(high));
        Assert.Equal(CellTypePredictionResult.Unassigned, high["run3"].TopCellType);
        Assert.Equal(CellTypePredictionResult.Unassigned, high["run4"].TopCellType);
        Assert.Equal(["A", "B", CellTypePredictionResult.Unassigned, CellTypePredictionResult.Unassigned],
                     stored.Values.Select(p => p.TopCellType));   // the stored results are not changed
    }

    [Fact]
    public void OnAProfileProjectTheThresholdActsOnTheMarginPercentileAndMovesCellsOnlyIntoUndetermined()
    {
        var stored = StoredProfile();

        Assert.True(ClassifierMethods.ConfidenceThresholdAppliesTo(stored["run1"]));
        Assert.False(ClassifierMethods.ConfidenceThresholdAppliesTo(stored["run4"]));   // the raw margin is not on the scale
        var low = ConfidenceThresholdView.Apply(stored, new ConfidenceThresholds(0.0, 0.5))!;
        var high = ConfidenceThresholdView.Apply(stored, new ConfidenceThresholds(0.0, 0.95))!;

        Assert.Equal((1, 1), Count(low));
        Assert.Equal((2, 1), Count(high));
        Assert.Equal(["C0", ConfidenceThresholdView.Undetermined, CellTypePredictionResult.Unassigned, "C1"], low.Values.Select(p => p.TopCellType));
        Assert.Equal([ConfidenceThresholdView.Undetermined, ConfidenceThresholdView.Undetermined, CellTypePredictionResult.Unassigned, "C1"],
                     high.Values.Select(p => p.TopCellType));
        // An Undetermined cell keeps its percentile and raw margin, and the hover still names them.
        Assert.Equal(0.3, high["run2"].MarginPercentile);
        Assert.Equal(0.05, high["run2"].DecisionMargin);
        Assert.StartsWith("margin percentile 0.300", ClassifierMethods.DescribeConfidence(high["run2"]));
        // Lowered again, every label comes back.
        Assert.Equal(stored.Values.Select(p => p.TopCellType), ConfidenceThresholdView.Apply(stored, new ConfidenceThresholds(0.0, 0.0))!.Values.Select(p => p.TopCellType));
    }

    [Fact]
    public async Task TheProfilePathsLegendHoldsBothOutcomesAndTheStateDumpCountsThem()
    {
        // The colour map the profile path shows its classes with, from a reference of C0 and C1.
        string path = Path.Combine(TestData.NewScratchFolder("outcomes"), "project.db");
        await new ProjectDatabaseService(path).CreateProjectAsync("test project", "");
        var data = TestProjects.ClassData(classes: 2, cellsPerClass: 6, genes: 80, seed: 71);
        var service = new ReferenceDataService();
        await service.WriteTranscriptomicDataAsync(path,
            service.BuildProteomicReferenceWithScale(data, data.BiologicalConditionPerFile.ToDictionary(kv => kv.Key, kv => kv.Value)));
        var manager = new CellTypeClassificationManager();
        await manager.LoadDatabaseAsync(path);
        SqlitePools.Release(path);
        var colours = manager.GenerateCellTypeColorMap();

        Assert.Equal(["C0", "C1", CellTypePredictionResult.Unassigned, ConfidenceThresholdView.Undetermined], colours.Keys.Order());
        Assert.NotEqual(colours[CellTypePredictionResult.Unassigned], colours[ConfidenceThresholdView.Undetermined]);

        // The Explorer showing eight cells classified by the Profile method in Cell Type colours, as the profile path
        // shows them, with the threshold dragged to 0.5: one cell below it, two outside the reference.
        var cells = Plot.SyntheticProject.Create(8, 30, seed: 101);
        var runs = cells.RawFileNames;
        var stored = new Dictionary<string, CellTypePredictionResult>
        {
            [runs[0]] = Profile("C0", 0.9), [runs[1]] = Profile("C1", 0.3),
            [runs[2]] = Profile(CellTypePredictionResult.Unassigned, 0.01), [runs[3]] = Profile("C1", 0.8),
            [runs[4]] = Profile("C0", 0.8), [runs[5]] = Profile("C1", 0.7),
            [runs[6]] = Profile("C0", 0.6), [runs[7]] = Profile(CellTypePredictionResult.Unassigned, 0.02),
        };
        var (facts, legend, thresholds) = await Sta.RunAsync(async () =>
        {
            var control = new PeptideTicControl();
            control.Measure(new Size(1400, 900));
            control.Arrange(new Rect(0, 0, 1400, 900));
            control.UpdateLayout();
            control.UpdateChart(cells);
            control.SetCellTypePredictions(stored, colours, selectCellTypeMode: true);
            var slider = (Slider)control.FindName("ConfidenceThresholdSlider");
            slider.RaiseEvent(new DragStartedEventArgs(0, 0));
            slider.Value = 0.5;
            slider.RaiseEvent(new DragCompletedEventArgs(0, 0, false));
            await control.WhenChartIdleAsync();
            var state = control.DescribeState();
            var entries = ((Panel)control.FindName("BioConditionCheckboxes")).Children.OfType<CheckBox>().Select(c => (string)c.Tag).ToList();
            return ((state.Facts["colourMode"], state.Facts["undetermined"], state.Facts["unassigned"], state.Facts["withPredictions"]), entries,
                    control.ConfidenceThresholds);
        });

        // Every cell still counts as one with a prediction in the header, both outcomes included.
        Assert.Equal(("CellType", "1", "2", "8"), facts);
        Assert.Contains(CellTypePredictionResult.Unassigned, legend);
        Assert.Contains(ConfidenceThresholdView.Undetermined, legend);

        // The pie, given what the Explorer counts there (C0 3, C1 2, Unassigned 2, Undetermined 1) and the same colours,
        // draws each outcome in its own grey. It is drawn alone: inside the Explorer it is laid out only on screen.
        var pie = Sta.Run(() =>
        {
            var chart = new SCPBrowser.Controls.PieChartControl();
            chart.Measure(new Size(300, 300));
            chart.Arrange(new Rect(0, 0, 300, 300));
            chart.UpdateLayout();
            chart.UpdateDistribution(new Dictionary<string, int>
            {
                ["C0"] = 3, ["C1"] = 2, [CellTypePredictionResult.Unassigned] = 2, [ConfidenceThresholdView.Undetermined] = 1,
            }, colours);
            // Each slice by the category its tooltip names, with its colour.
            return ((Canvas)chart.FindName("PieCanvas")).Children.OfType<System.Windows.Shapes.Path>()
                .ToDictionary(slice => ((string)((ToolTip)slice.ToolTip).Content).Split('\n')[0], slice => ((SolidColorBrush)slice.Fill).Color);
        });
        Assert.Equal(4, pie.Count);
        Assert.Equal(colours[CellTypePredictionResult.Unassigned], pie[CellTypePredictionResult.Unassigned]);
        Assert.Equal(colours[ConfidenceThresholdView.Undetermined], pie[ConfidenceThresholdView.Undetermined]);

        // The diagnostics export writes the labels shown under the Explorer's thresholds, as the app passes them: each
        // outcome by name, with the percentile it was read on.
        string export = Path.Combine(TestData.NewScratchFolder("outcomes-export"), "diagnostics.tsv");
        await manager.ExportClassificationDiagnosticsAsync(export, ConfidenceThresholdView.Apply(stored, thresholds)!, cells);
        var rows = File.ReadAllLines(export).Select(line => line.Split('\t')).ToList();
        int label = Array.IndexOf(rows[0], "PredictedCellType"), percentile = Array.IndexOf(rows[0], "MarginPercentile");
        var byRun = rows.Skip(1).ToDictionary(r => r[0]);
        Assert.Equal(ConfidenceThresholdView.Undetermined, byRun[runs[1]][label]);
        Assert.Equal(0.3, double.Parse(byRun[runs[1]][percentile], System.Globalization.CultureInfo.InvariantCulture), 6);
        Assert.Equal(CellTypePredictionResult.Unassigned, byRun[runs[2]][label]);
        Assert.Equal(CellTypePredictionResult.Unassigned, byRun[runs[7]][label]);
        Assert.Equal("C0", byRun[runs[0]][label]);
    }

    [Fact]
    public async Task TheExplorersStateDumpCountsBothOutcomes()
    {
        // Four runs on the Explorer and two predictions for runs it does not show: only the four are counted, as the
        // header counts them.
        var facts = await Sta.RunAsync(async () =>
        {
            var control = new PeptideTicControl();
            var data = Plot.SyntheticProject.Create(4, 30, seed: 103);
            var stored = Stored().Values.Zip(data.RawFileNames, (prediction, run) => (run, prediction))
                .ToDictionary(pair => pair.run, pair => pair.prediction);
            stored["outside1"] = Result(CellTypePredictionResult.Unassigned, 0.0);
            stored["outside2"] = Result("A", 0.3);
            control.UpdateChart(data);
            control.SetCellTypePredictions(stored, new Dictionary<string, Color> { ["A"] = Colors.SteelBlue, ["B"] = Colors.IndianRed });
            var slider = (Slider)control.FindName("ConfidenceThresholdSlider");

            (string, string, string) Dump(double threshold)
            {
                // A drag of the confidence slider, as a user makes it.
                slider.RaiseEvent(new DragStartedEventArgs(0, 0));
                slider.Value = threshold;
                slider.RaiseEvent(new DragCompletedEventArgs(0, 0, false));
                var state = control.DescribeState();
                return (state.Facts["undetermined"], state.Facts["unassigned"], state.Facts["withPredictions"]);
            }

            var dumps = (low: Dump(0.5), high: Dump(0.95));
            await control.WhenChartIdleAsync();
            return dumps;
        });

        Assert.Equal(("1", "2", "4"), facts.low);
        Assert.Equal(("2", "2", "4"), facts.high);
    }
}
