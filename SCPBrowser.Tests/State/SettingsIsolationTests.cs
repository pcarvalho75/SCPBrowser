using System.Reflection;
using System.Windows.Controls;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.State;

/// <summary>
/// No test hands its user settings to the next one: the guard around every test puts them back after a test of a
/// collection that runs alone, and fails any other test that changes one. The guard is driven here by hand around
/// stand-in tests, in the order xUnit uses, so the order of two tests is forced rather than left to the runner.
/// </summary>
[Collection(RunsAloneCollection.Name)]
public sealed class SettingsIsolationTests
{
    private const string Threshold = "ClassificationConfidenceThreshold";

    /// <summary>A stand-in for a test of the collection that runs alone.</summary>
    [Collection(RunsAloneCollection.Name)]
    private sealed class AloneTest { public void Run() { } }

    /// <summary>A stand-in for a test that runs beside others.</summary>
    private sealed class ParallelTest { public void Run() { } }

    /// <summary>A second stand-in, so two tests beside the runs-alone collection can be in flight together.</summary>
    private sealed class NeighbourTest { public void Run() { } }

    private static MethodInfo Method<T>() => typeof(T).GetMethod("Run")!;

    private static Dictionary<string, CellTypePredictionResult> TwoPredictions() => new()
    {
        ["r1"] = new CellTypePredictionResult { TopCellType = "A", Confidence = 0.9 },
        ["r2"] = new CellTypePredictionResult { TopCellType = "B", Confidence = 0.9 },
    };

    /// <summary>
    /// One test moves an Explorer's confidence slider to 0.95 (the slider saves it); when it ends, the next test's new
    /// Explorer starts at the threshold it would have started at without the first: the setting does not pass on.
    /// </summary>
    [Fact]
    public void ASliderMovedInOneTestDoesNotReachTheNextTestsExplorer()
    {
        var guard = new UserSettingsKeptPerTestAttribute();
        double before = (double)UserSettingsKeptPerTestAttribute.Settings[Threshold];
        double neighbourStarts = double.NaN, writerSaved = double.NaN;

        guard.Before(Method<AloneTest>());
        Sta.Run(() =>
        {
            var writer = new PeptideTicControl();
            writer.SetCellTypePredictions(TwoPredictions(), new Dictionary<string, System.Windows.Media.Color>());
            ((Slider)writer.FindName("ConfidenceThresholdSlider")).Value = 0.95;
            typeof(PeptideTicControl).GetMethod("CommitConfidenceThreshold", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(writer, null);
        });
        writerSaved = (double)UserSettingsKeptPerTestAttribute.Settings[Threshold];
        guard.After(Method<AloneTest>());

        Sta.Run(() =>
        {
            var neighbour = new PeptideTicControl();
            neighbourStarts = ((Slider)neighbour.FindName("ConfidenceThresholdSlider")).Value;
        });

        Assert.Equal(0.95, writerSaved);   // the first test did write it
        Assert.Equal(before, neighbourStarts);
        Assert.Equal(before, (double)UserSettingsKeptPerTestAttribute.Settings[Threshold]);
    }

    /// <summary>A test outside the collections that run alone that saves a setting fails, and the setting is put back.</summary>
    [Fact]
    public void ATestBesideOthersThatSavesASettingFails()
    {
        var guard = new UserSettingsKeptPerTestAttribute();
        var settings = UserSettingsKeptPerTestAttribute.Settings;
        string before = (string)settings["IdentificationPlotStyle"];

        guard.Before(Method<ParallelTest>());
        settings["IdentificationPlotStyle"] = before + " changed";
        settings.Save();
        var failure = Assert.Throws<InvalidOperationException>(() => guard.After(Method<ParallelTest>()));

        Assert.Contains("IdentificationPlotStyle", failure.Message);
        Assert.Equal(before, (string)settings["IdentificationPlotStyle"]);
    }

    /// <summary>
    /// Two tests beside the runs-alone collection, in the order an overlap takes. The neighbour's snapshot is taken
    /// after the first test has saved the threshold, and the neighbour ends after the first test has restored.
    /// The threshold must be the value from before either test.
    /// </summary>
    [Fact]
    public void AnOverlappingSaveIsNotWrittenBackByTheNeighbourThatSawIt()
    {
        var guard = new UserSettingsKeptPerTestAttribute();
        var settings = UserSettingsKeptPerTestAttribute.Settings;
        double before = (double)settings[Threshold];
        double written = before == 0.95 ? 0.5 : 0.95;

        guard.Before(Method<ParallelTest>());
        settings[Threshold] = written;
        settings.Save();
        Assert.Equal(written, (double)settings[Threshold]);
        guard.Before(Method<NeighbourTest>());
        try { guard.After(Method<ParallelTest>()); }
        catch (InvalidOperationException) { }
        try { guard.After(Method<NeighbourTest>()); }
        catch (InvalidOperationException) { }

        Assert.Equal(before, (double)settings[Threshold]);
    }

    /// <summary>Which classes may write: those of the two collections that run alone, not the others.</summary>
    [Fact]
    public void OnlyTheCollectionsThatRunAloneMayWrite()
    {
        Assert.True(UserSettingsKeptPerTestAttribute.RunsAlone(typeof(AloneTest)));
        Assert.True(UserSettingsKeptPerTestAttribute.RunsAlone(typeof(PerfLogTests)));
        Assert.False(UserSettingsKeptPerTestAttribute.RunsAlone(typeof(ParallelTest)));
        Assert.False(UserSettingsKeptPerTestAttribute.RunsAlone(typeof(SCPBrowser.Tests.Plot.EmbeddingSnapshotTests)));
    }
}
