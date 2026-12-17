using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Classification;

/// <summary>
/// A Profile result read on its reference's own scale takes a threshold of its own, on the margin percentile, off by
/// default: the confidence threshold of the other methods never acts on it. The Explorer's slider shows and saves the
/// threshold of the scale the labels are read on and names it, and its state lists both. A run with nothing to score
/// keeps no label through a save and a reopen. The Explorer tests move the process's confidence threshold setting, so
/// the class runs alone.
/// </summary>
[Collection(RunsAloneCollection.Name)]
public class ProfileThresholdTests
{
    private static CellTypePredictionResult Result(string call, double confidence, string method, double percentile = double.NaN) => new()
    {
        TopCellType = call,
        Confidence = confidence,
        ScorerMethod = method,
        MarginPercentile = percentile,
        DecisionMargin = method == ClassifierMethods.Profile ? 0.05 : double.NaN,
        Scores = new Dictionary<string, CellTypeScore> { [call] = new CellTypeScore() },
    };

    private static CellTypePredictionResult Profile(string call, double percentile) => Result(call, percentile, ClassifierMethods.Profile, percentile);

    /// <summary>The user's saved share threshold (the application's internal settings class, read by name).</summary>
    private static double UserShareThreshold()
    {
        object settings = typeof(MainWindow).Assembly.GetType("SCPBrowser.Settings")!
            .GetProperty("Default", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public)!.GetValue(null)!;
        return (double)settings.GetType().GetProperty("ClassificationConfidenceThreshold")!.GetValue(settings)!;
    }

    /// <summary>Sets the user's share threshold in memory, as the Settings dialog does before it raises its event (not saved to disk).</summary>
    private static void SetUserShareThreshold(double value)
    {
        object settings = typeof(MainWindow).Assembly.GetType("SCPBrowser.Settings")!
            .GetProperty("Default", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public)!.GetValue(null)!;
        settings.GetType().GetProperty("ClassificationConfidenceThreshold")!.SetValue(settings, value);
    }

    private static string[] Labels(Dictionary<string, CellTypePredictionResult> shown, params string[] runs) =>
        runs.Select(run => shown[run].TopCellType).ToArray();

    [Fact]
    public void TheShareThresholdActsOnTheOtherMethodsAndThePercentileThresholdOnProfileAlone()
    {
        var stored = new Dictionary<string, CellTypePredictionResult>
        {
            ["q-low"] = Result("A", 0.05, ClassifierMethods.QScore),
            ["q-high"] = Result("B", 0.9, ClassifierMethods.QScore),
            ["p-low"] = Profile("C0", 0.05),
            ["p-high"] = Profile("C1", 0.9),
            ["p-raw"] = Result("C1", 0.02, ClassifierMethods.Profile),               // the raw margin: no scale
            ["p-out"] = Profile(CellTypePredictionResult.Unassigned, 0.01),
        };
        string[] runs = ["q-low", "q-high", "p-low", "p-high", "p-raw", "p-out"];
        const string U = ConfidenceThresholdView.Undetermined, X = CellTypePredictionResult.Unassigned;

        // A saved 0.1 for the other methods, the Profile threshold at its default: only the QScore cell moves.
        Assert.Equal(0.0, ConfidenceThresholds.WithShare(0.1).Percentile);
        Assert.Equal([U, "B", "C0", "C1", "C1", X], Labels(ConfidenceThresholdView.Apply(stored, ConfidenceThresholds.WithShare(0.1))!, runs));
        // The one-number form is that same share threshold.
        Assert.Equal([U, "B", "C0", "C1", "C1", X], Labels(ConfidenceThresholdView.Apply(stored, 0.1)!, runs));
        // The Profile threshold alone: only the Profile cell on the scale below it moves; raw margin and Unassigned stay.
        Assert.Equal(["A", "B", U, "C1", "C1", X], Labels(ConfidenceThresholdView.Apply(stored, new ConfidenceThresholds(0.0, 0.1))!, runs));
        Assert.Equal([U, "B", U, "C1", "C1", X], Labels(ConfidenceThresholdView.Apply(stored, new ConfidenceThresholds(0.1, 0.1))!, runs));

        Assert.True(ConfidenceThresholds.OnPercentileScale([stored["p-high"]]));
        Assert.False(ConfidenceThresholds.OnPercentileScale([stored["p-raw"], stored["q-low"]]));
    }

    [Theory]
    [InlineData(ClassifierMethods.QScore)]
    [InlineData(ClassifierMethods.Standard)]
    public void AResultWithNoCallIsNotAnUndeterminedCall(string method)
    {
        var noCall = new CellTypePredictionResult { ScorerMethod = method, Confidence = 0.0 };
        var stored = new Dictionary<string, CellTypePredictionResult> { ["no_call"] = noCall };

        var shown = ConfidenceThresholdView.Apply(stored, new ConfidenceThresholds(0.1, 0.1))!;

        Assert.Same(noCall, shown["no_call"]);
        Assert.Null(shown["no_call"].TopCellType);
    }

    [Fact]
    public async Task TheExplorerShowsARunWithoutACallWithoutALabelAtAnyThreshold()
    {
        // Three QScore cells, one without a call (confidence 0), under a share threshold above every confidence.
        var cells = Plot.SyntheticProject.Create(3, 30, seed: 113);
        var runs = cells.RawFileNames;
        var stored = new Dictionary<string, CellTypePredictionResult>
        {
            [runs[0]] = Result("A", 0.4, ClassifierMethods.QScore),
            [runs[1]] = Result("B", 0.5, ClassifierMethods.QScore),
            [runs[2]] = new CellTypePredictionResult { ScorerMethod = ClassifierMethods.QScore, Confidence = 0.0 },
        };
        var colours = new Dictionary<string, Color>
        {
            ["A"] = Colors.SeaGreen, ["B"] = Colors.Peru, [ConfidenceThresholdView.Undetermined] = Color.FromRgb(180, 180, 180),
        };
        double userShare = UserShareThreshold();

        var facts = await Sta.RunAsync(async () =>
        {
            var control = new PeptideTicControl();
            control.Measure(new Size(1400, 900));
            control.Arrange(new Rect(0, 0, 1400, 900));
            control.UpdateLayout();
            control.UpdateChart(cells);
            try
            {
                SetUserShareThreshold(0.9);
                control.ApplyConfidenceThresholdFromSettings();
                control.SetCellTypePredictions(stored, colours, selectCellTypeMode: true);
                var state = control.DescribeState().Facts;
                var legend = ((Panel)control.FindName("BioConditionCheckboxes")).Children.OfType<CheckBox>().Select(c => (string)c.Tag).ToList();
                await control.WhenChartIdleAsync();
                return (state["undetermined"], state["withPredictions"], legend.Count(tag => tag == ConfidenceThresholdView.Undetermined));
            }
            finally { SetUserShareThreshold(userShare); }
        });

        // The two calls are Undetermined; the run without a call is neither Undetermined nor counted as a prediction.
        Assert.Equal(("2", "2", 1), facts);
    }

    /// <summary>
    /// Waits on the STA thread, letting it run, until <paramref name="done"/> holds: the control does not await its
    /// database reads and exposes no event for them. It leaves as soon as the condition holds; five minutes is a ceiling
    /// for a saturated machine, not a wait the test normally makes.
    /// </summary>
    private static async Task UntilAsync(Func<bool> done)
    {
        var limit = System.Diagnostics.Stopwatch.StartNew();
        while (!done() && limit.Elapsed < TimeSpan.FromMinutes(5))
            await Task.Delay(20);
        Assert.True(done());
    }

    [Fact]
    public async Task TheSliderShowsAndSavesTheThresholdOfTheScaleTheLabelsAreOn()
    {
        string path = Path.Combine(TestData.NewScratchFolder("profile-threshold"), "project.db");
        var db = new ProjectDatabaseService(path);
        await db.CreateProjectAsync("test project", "");
        await db.SetSettingAsync(ConfidenceThresholds.ShareKey, PersistedNumber.Write(0.25));
        double userShare = UserShareThreshold();

        var cells = Plot.SyntheticProject.Create(6, 30, seed: 107);
        var runs = cells.RawFileNames;
        double[] percentiles = [0.05, 0.3, 0.6, 0.08, 0.9, 0.5];
        var profile = runs.Select((run, i) => (run, result: Profile(i % 2 == 0 ? "C0" : "C1", percentiles[i])))
            .ToDictionary(p => p.run, p => p.result);
        double[] shares = [0.2, 0.9, 0.3, 0.1, 0.8, 0.95];
        var qscore = runs.Select((run, i) => (run, result: Result(i % 2 == 0 ? "A" : "B", shares[i], ClassifierMethods.QScore)))
            .ToDictionary(p => p.run, p => p.result);
        var colours = new Dictionary<string, Color>
        {
            ["C0"] = Colors.SteelBlue, ["C1"] = Colors.IndianRed, ["A"] = Colors.SeaGreen, ["B"] = Colors.Peru,
            [ConfidenceThresholdView.Undetermined] = Color.FromRgb(180, 180, 180),
        };

        var seen = await Sta.RunAsync(async () =>
        {
            var control = new PeptideTicControl();
            control.Measure(new Size(1400, 900));
            control.Arrange(new Rect(0, 0, 1400, 900));
            control.UpdateLayout();
            await control.SetDatabaseService(db);
            await UntilAsync(() => control.DescribeState().Facts["confidenceThreshold"] == "0.25");
            control.UpdateChart(cells);
            var slider = (Slider)control.FindName("ConfidenceThresholdSlider");
            var caption = (TextBlock)control.FindName("ConfidenceThresholdCaption");
            var label = (TextBlock)control.FindName("ConfidenceThresholdLabel");
            (string Scale, string Share, string Percentile, string Undetermined, string Caption, string Label, double Slider) Look()
            {
                var facts = control.DescribeState().Facts;
                return (facts["thresholdScale"], facts["confidenceThreshold"], facts["percentileThreshold"], facts["undetermined"],
                        caption.Text, label.Text, slider.Value);
            }
            void Drag(double value)
            {
                slider.RaiseEvent(new DragStartedEventArgs(0, 0));
                slider.Value = value;
                slider.RaiseEvent(new DragCompletedEventArgs(0, 0, false));
            }

            // Profile results on the scale: the slider shows the percentile threshold, 0 by default, and nothing is
            // Undetermined although the project's share threshold is 0.25.
            control.SetCellTypePredictions(profile, colours, selectCellTypeMode: true);
            var profileAtDefault = Look();
            // Dragged to 0.1: the two cells below it (0.05 and 0.08) are Undetermined; the percentile threshold is saved
            // with the project and the share threshold is left as it was.
            Drag(0.1);
            var profileAtTenth = Look();
            // QScore results: the slider shows the share threshold the project saved, which acts on them.
            control.SetCellTypePredictions(qscore, colours);
            var qscoreAtShare = Look();
            try
            {
                // The Settings dialog sets the share threshold: on the share scale the slider follows it (0.2, 0.3 and
                // 0.1 below 0.4).
                SetUserShareThreshold(0.4);
                control.ApplyConfidenceThresholdFromSettings();
                var settingsOnShare = Look();
                // Back on Profile results the slider shows the percentile threshold, and a share set in the dialog
                // does not move it.
                control.SetCellTypePredictions(profile, colours);
                SetUserShareThreshold(0.45);
                control.ApplyConfidenceThresholdFromSettings();
                var settingsOnPercentile = Look();
                // Profile results with their raw margin only (a project classified before the scale existed): no
                // threshold can act on them, so the slider is off and says so. A value forced onto it from code and a
                // drag's end (a user cannot drag a disabled slider) save nothing and change neither threshold.
                var rawProfile = runs.ToDictionary(run => run, _ => Result("C0", 0.05, ClassifierMethods.Profile));
                control.SetCellTypePredictions(rawProfile, colours);
                bool rawProfileSliderEnabled = slider.IsEnabled;
                var rawProfileLook = Look();
                Drag(0.6);
                var rawProfileForced = Look();
                // A project switch: the user's share threshold and the percentile threshold off, on the share scale.
                control.ResetForNewProject();
                var reset = Look();
                await control.WhenChartIdleAsync();
                return (profileAtDefault, profileAtTenth, qscoreAtShare, settingsOnShare, settingsOnPercentile, rawProfileSliderEnabled,
                        rawProfileLook, rawProfileForced, reset);
            }
            finally { SetUserShareThreshold(userShare); }
        });

        Assert.Equal(("percentile", "0.25", "0", "0", "Min margin percentile:", "0.00", 0.0), seen.profileAtDefault);
        Assert.Equal(("percentile", "0.25", "0.1", "2", "Min margin percentile:", "0.10", 0.1), seen.profileAtTenth);
        Assert.Equal("share", seen.qscoreAtShare.Scale);
        Assert.Equal(("0.25", "0.1", "2", "Min Confidence:", 0.25), (seen.qscoreAtShare.Share, seen.qscoreAtShare.Percentile,
            seen.qscoreAtShare.Undetermined, seen.qscoreAtShare.Caption, seen.qscoreAtShare.Slider));   // 0.2 and 0.1 are below 0.25

        Assert.Equal(("share", "0.4", "0.1", "3", "Min Confidence:", 0.4),
            (seen.settingsOnShare.Scale, seen.settingsOnShare.Share, seen.settingsOnShare.Percentile, seen.settingsOnShare.Undetermined,
             seen.settingsOnShare.Caption, seen.settingsOnShare.Slider));
        Assert.Equal(("percentile", "0.45", "0.1", "2", "Min margin percentile:", 0.1),
            (seen.settingsOnPercentile.Scale, seen.settingsOnPercentile.Share, seen.settingsOnPercentile.Percentile,
             seen.settingsOnPercentile.Undetermined, seen.settingsOnPercentile.Caption, seen.settingsOnPercentile.Slider));
        Assert.False(seen.rawProfileSliderEnabled);
        Assert.Equal(("none", "0.45", "0.1", "0", "Min margin percentile:", "Unavailable"),
            (seen.rawProfileLook.Scale, seen.rawProfileLook.Share, seen.rawProfileLook.Percentile, seen.rawProfileLook.Undetermined,
             seen.rawProfileLook.Caption, seen.rawProfileLook.Label));
        Assert.Equal(("none", "0.45", "0.1"), (seen.rawProfileForced.Scale, seen.rawProfileForced.Share, seen.rawProfileForced.Percentile));
        Assert.Equal(("share", "0.45", "0", "Min Confidence:", 0.45),
            (seen.reset.Scale, seen.reset.Share, seen.reset.Percentile, seen.reset.Caption, seen.reset.Slider));

        Assert.Equal("0.1", await db.GetSettingAsync(ConfidenceThresholds.PercentileKey));
        Assert.Equal("0.25", await db.GetSettingAsync(ConfidenceThresholds.ShareKey));
        Assert.Equal(userShare, UserShareThreshold());

        // Reopened: the project's two thresholds are read back.
        var reopened = await Sta.RunAsync(async () =>
        {
            var control = new PeptideTicControl();
            await control.SetDatabaseService(db);
            await UntilAsync(() => control.DescribeState().Facts["percentileThreshold"] == "0.1");
            return control.DescribeState().Facts["confidenceThreshold"];
        });
        SqlitePools.Release(path);
        Assert.Equal("0.25", reopened);
    }

    [Fact]
    public async Task ARunWithNothingToScoreHasNoLabelBeforeAndAfterAReopenAndARowStoredBeforeKeepsItsLabel()
    {
        // Three classes of cells, and one run that shares no gene with the reference.
        var data = TestProjects.ClassData(classes: 3, cellsPerClass: 6, genes: 120, seed: 109);
        const string empty = "nothing_to_score";
        data.RawFileNames.Add(empty);
        data.ProteinQuantMatrix["PX"] = new Dictionary<string, double> { [empty] = 1000.0 };
        data.ProteinToGeneMap["PX"] = "NOTINREFERENCE";
        data.TotalRawFiles = data.RawFileNames.Count;
        var labels = data.BiologicalConditionPerFile.ToDictionary(kv => kv.Key, kv => kv.Value);
        string path = await TestProjects.CreateWithReferenceAsync(
            TranscriptomicDatabase.FromParsed(new ReferenceDataService().BuildProteomicReference(data, labels)));
        await TestProjects.AddRunsAsync(path, data.RawFileNames, ClassifierMethods.Profile);

        var manager = new CellTypeClassificationManager();
        await manager.LoadDatabaseAsync(path);
        var session = await manager.GetOrComputePredictionsAsync(data, path, importId: 1, forceRecompute: true);
        Assert.Null(session[empty].TopCellType);
        SqlitePools.Release(path);

        var reopened = new CellTypeClassificationManager();
        await reopened.LoadDatabaseAsync(path);
        var loaded = await reopened.GetOrComputePredictionsAsync(data, path, importId: 1);
        Assert.Null(loaded[empty].TopCellType);
        Assert.Equal(session.Where(kv => kv.Key != empty).Select(kv => kv.Value.TopCellType),
                     session.Where(kv => kv.Key != empty).Select(kv => loaded[kv.Key].TopCellType));
        // Shown at both thresholds as it is: no label, never Undetermined.
        Assert.Null(ConfidenceThresholdView.Apply(loaded, new ConfidenceThresholds(0.9, 0.9))![empty].TopCellType);

        // A row an earlier version stored as "Undetermined" reads back as it was stored.
        var service = new CellTypeClassificationService(path);
        var old = await service.LoadCellTypeClassificationsAsync();
        old[empty] = new CellTypePredictionResult { TopCellType = ConfidenceThresholdView.Undetermined, ScorerMethod = ClassifierMethods.Profile };
        await service.SaveCellTypeClassificationsAsync(old, ClassifierMethods.Profile);
        var again = await service.LoadCellTypeClassificationsAsync();
        SqlitePools.Release(path);
        Assert.Equal(ConfidenceThresholdView.Undetermined, again[empty].TopCellType);
    }
}
