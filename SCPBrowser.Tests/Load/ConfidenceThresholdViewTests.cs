using System.Reflection;
using System.Windows.Controls;
using SCPBrowser.Controls;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.Plot;

namespace SCPBrowser.Tests.Load;

/// <summary>
/// The confidence threshold is a view of the stored labels: cells under it are shown as Undetermined, the stored
/// results are never relabelled, and a lower threshold shows every cell with its classified type again.
/// </summary>
[Collection(RunsAloneCollection.Name)] // it writes user settings; they are put back after it
public sealed class ConfidenceThresholdViewTests
{
    /// <summary>
    /// Three results whose scores are kept in an order that does not start with the top class (so the first score
    /// names the wrong class), one of them from the marker classifier, which keeps no other score.
    /// </summary>
    private static Dictionary<string, CellTypePredictionResult> Stored() => new()
    {
        ["run_A"] = new CellTypePredictionResult
        {
            TopCellType = "TypeA", Confidence = 0.3, ScorerMethod = ClassifierMethods.QScore,
            Scores = new Dictionary<string, CellTypeScore> { ["TypeB"] = new(), ["TypeA"] = new() },
        },
        ["run_B"] = new CellTypePredictionResult
        {
            TopCellType = "TypeB", Confidence = 0.9, ScorerMethod = ClassifierMethods.QScore,
            Scores = new Dictionary<string, CellTypeScore> { ["TypeA"] = new(), ["TypeB"] = new() },
        },
        ["run_C"] = new CellTypePredictionResult
        {
            TopCellType = "Alpha", Confidence = 0.2, ScorerMethod = MarkerClassificationService.MarkerScorerMethod,
            Scores = new Dictionary<string, CellTypeScore>(),
        },
    };

    private static Dictionary<string, string> LabelsOf(Dictionary<string, CellTypePredictionResult>? predictions) =>
        predictions?.ToDictionary(p => p.Key, p => p.Value.TopCellType) ?? [];

    [Fact]
    public void RaisingThenLoweringTheSliderGivesEveryCellItsClassifiedTypeBack()
    {
        var stored = Stored();
        var original = LabelsOf(stored);

        var (control, slider, debouncer) = Sta.Run(() =>
        {
            var explorer = new PeptideTicControl();
            explorer.SetCellTypePredictions(stored, new Dictionary<string, System.Windows.Media.Color>());
            var s = (Slider)explorer.FindName("ConfidenceThresholdSlider");
            var d = typeof(PeptideTicControl).GetFields(BindingFlags.Instance | BindingFlags.NonPublic)
                .Where(f => f.FieldType == typeof(SliderDebouncer)).Select(f => f.GetValue(explorer)).OfType<SliderDebouncer>().Single();
            return (explorer, s, d);
        });

        Dictionary<string, string> ShownAt(double threshold)
        {
            Sta.Run(() => slider.Value = threshold);
            Eventually.Until(() => !debouncer.IsPending, $"the threshold {threshold} to be applied");
            Sta.WaitForIdle();
            return Sta.Run(() => LabelsOf(control.GetCellTypePredictions()));
        }

        var high = ShownAt(0.95);
        Assert.All(high.Values, label => Assert.Equal("Undetermined", label));
        Assert.Equal(original, LabelsOf(stored)); // the stored results are not relabelled

        var middle = ShownAt(0.5);
        Assert.Equal("Undetermined", middle["run_A"]);
        Assert.Equal("TypeB", middle["run_B"]);
        Assert.Equal("Undetermined", middle["run_C"]);

        var low = ShownAt(0.0);
        Assert.Equal(original, low);
        Assert.Equal(original, LabelsOf(stored));
    }

    [Fact]
    public void AProfileResultIsNeverShownUndetermined()
    {
        var stored = new Dictionary<string, CellTypePredictionResult>
        {
            ["run_P"] = new() { TopCellType = "TypeA", Confidence = 0.01, ScorerMethod = ClassifierMethods.Profile },
        };

        Assert.Equal("TypeA", ConfidenceThresholdView.Apply(stored, 0.99)!["run_P"].TopCellType);
    }

    [Fact]
    public void AResultShownUndeterminedKeepsEveryOtherProperty()
    {
        var result = Stored()["run_A"];
        result.TopScore = new CellTypeScore { CompositeScore = 1.5 };

        var shown = ConfidenceThresholdView.Relabelled(result, "Undetermined");

        Assert.Equal("Undetermined", shown.TopCellType);
        Assert.Equal("TypeA", result.TopCellType);
        // A property added to the result later must be copied too, or the Undetermined copy would lose it.
        foreach (PropertyInfo property in typeof(CellTypePredictionResult).GetProperties().Where(p => p.Name != nameof(CellTypePredictionResult.TopCellType)))
            Assert.Equal(property.GetValue(result), property.GetValue(shown));
    }
}
