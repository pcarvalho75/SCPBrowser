using System.Reflection;
using SCPBrowser.Controls;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.State;

namespace SCPBrowser.Tests.Load;

/// <summary>
/// The analysis report states the confidence threshold that acted on the labels it exports, with its scale: the
/// margin percentile for Profile labels read on their reference's scale, the share across classes for the other
/// methods. The labels handed to the export panel and the threshold in its report are the same snapshot.
/// </summary>
[Collection(TimingLogCollection.Name)] // serial with the other tests that open the main window
public sealed class ThresholdReportTests : IDisposable
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private readonly string _folder = TestData.NewScratchFolder("thresholdreport");

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static CellTypePredictionResult Label(string call, string method, double confidence, double percentile = double.NaN) => new()
    {
        TopCellType = call,
        Confidence = confidence,
        ScorerMethod = method,
        MarginPercentile = percentile,
        DecisionMargin = method == ClassifierMethods.Profile ? 0.05 : double.NaN,
        Scores = new Dictionary<string, CellTypeScore> { [call] = new CellTypeScore() },
    };

    /// <summary>
    /// Opens the project, shows <paramref name="label"/> for each run as the classifier's labels, opens the export
    /// panel as the menu does, and returns its analysis report, the Explorer's thresholds and the labels the panel got.
    /// </summary>
    private static async Task<(string Report, ConfidenceThresholds Thresholds, Dictionary<string, string> Exported)> ReportAsync(
        string project, Func<int, CellTypePredictionResult> label)
    {
        (string, ConfidenceThresholds, Dictionary<string, string>) result = default;
        await Sta.RunAsync(async () =>
        {
            MainWindow window = ProjectWindow.Create();
            try
            {
                await LoadProject.OpenAsync(window, project);
                var session = ProjectWindow.Field<ProjectSession>(window, "_session");
                var predictions = Enumerable.Range(0, LoadProject.Runs).ToDictionary(r => $"run{r:D2}", label);
                typeof(MainWindow).GetMethod("ShowPredictions", Private)!.Invoke(window, [session, predictions, null, false]);
                await ProjectWindow.RunActionAsync(window, new ScriptAction { Do = "openExportPanel" });

                var export = ProjectWindow.Field<ExportPLPControl>(window, "ExportPLPControl");
                string report = await (Task<string>)typeof(ExportPLPControl)
                    .GetMethod("BuildAnalysisReportAsync", Private)!.Invoke(export, null)!;
                var exported = ProjectWindow.Field<Dictionary<string, CellTypePredictionResult>>(export, "_cellTypePredictions")
                    .ToDictionary(kv => kv.Key, kv => kv.Value.TopCellType);
                result = (report, ProjectWindow.Field<PeptideTicControl>(window, "PeptideTicTab").ConfidenceThresholds, exported);
            }
            finally
            {
                window.Close();
            }
        });
        SqlitePools.Release(project);
        return result;
    }

    private static List<string> ThresholdReportLines(string report) =>
        report.Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.StartsWith("Confidence threshold", StringComparison.Ordinal)).ToList();

    [Fact]
    public async Task AProfileProjectsReportNamesTheMarginPercentileThatMadeItsLabels()
    {
        // The share threshold stays the user's (0.1 unless a test moved it); the project's percentile is set to 0.25.
        // No reference: no classification at open, so the labels shown are the ones given below.
        string project = await LoadProject.CreateTwoPlateProjectAsync(_folder, withReference: false);
        await new ProjectDatabaseService(project).SetSettingAsync(ConfidenceThresholds.PercentileKey, "0.25");

        // Even runs called A at percentile 0.6; odd runs called B at 0.2, below the project's 0.25.
        var (report, thresholds, exported) = await ReportAsync(project,
            r => r % 2 == 0 ? Label("A", ClassifierMethods.Profile, 0.6, 0.6) : Label("B", ClassifierMethods.Profile, 0.2, 0.2));

        Assert.Equal(0.25, thresholds.Percentile);
        var lines = ThresholdReportLines(report);
        var line = Assert.Single(lines);
        Assert.EndsWith("0.25 on the margin percentile (Profile labels, read on their reference's scale)", line);
        // The labels exported are the ones that threshold made.
        Assert.All(exported, kv => Assert.Equal(int.Parse(kv.Key[^2..]) % 2 == 0 ? "A" : ConfidenceThresholdView.Undetermined, kv.Value));
    }

    [Fact]
    public async Task AQScoreProjectsReportNamesTheShareThreshold()
    {
        string project = await LoadProject.CreateTwoPlateProjectAsync(_folder, withReference: false);
        await new ProjectDatabaseService(project).SetSettingAsync(ConfidenceThresholds.PercentileKey, "0.25");

        var (report, thresholds, _) = await ReportAsync(project, r => Label(r % 2 == 0 ? "A" : "B", ClassifierMethods.QScore, 0.9));

        var line = Assert.Single(ThresholdReportLines(report));
        Assert.EndsWith(thresholds.Share.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)
            + " as a share across classes (QScore, Standard and marker labels)", line);
    }

    [Fact]
    public void EachScaleAmongTheLabelsGetsItsLineOnce()
    {
        var thresholds = new ConfidenceThresholds(0.1, 0.25);
        CellTypePredictionResult?[] mixed =
        [
            Label("A", ClassifierMethods.Profile, 0.6, 0.6),
            Label("B", ClassifierMethods.Profile, 0.7, 0.7),
            Label("C", ClassifierMethods.QScore, 0.9),
            Label("D", MarkerClassificationService.MarkerScorerMethod, 1.0),
            Label("E", ClassifierMethods.Profile, 0.02),        // its raw margin: no scale
            null,
        ];

        Assert.Equal(
            ["0.25 on the margin percentile (Profile labels, read on their reference's scale)",
             "0.1 as a share across classes (QScore, Standard and marker labels)",
             "none (Profile labels that keep their raw decision margin)"],
            ExportPLPControl.ThresholdLines(thresholds, mixed));
        Assert.Equal(
            ["0 (off) on the margin percentile (Profile labels, read on their reference's scale)",
             "0.1 as a share across classes (QScore, Standard and marker labels)"],
            ExportPLPControl.ThresholdLines(new ConfidenceThresholds(0.1, 0), []));
    }

    [Fact]
    public void TheSettingsThresholdBoxNamesTheMethodsItActsOn()
    {
        string help = Sta.Run(() =>
        {
            var settings = new SettingsControl();
            IEnumerable<System.Windows.DependencyObject> Walk(System.Windows.DependencyObject node) =>
                new[] { node }.Concat(System.Windows.LogicalTreeHelper.GetChildren(node).OfType<System.Windows.DependencyObject>().SelectMany(Walk));
            return Walk(settings).OfType<System.Windows.Controls.TextBlock>()
                .Select(t => t.Text).Single(t => t.Contains("marked Undetermined", StringComparison.Ordinal));
        });

        Assert.StartsWith("QScore, Standard and marker labels below this confidence", help);
        Assert.Contains("Profile labels have their own margin-percentile threshold", help);
        Assert.Contains("(default 10%)", help);
    }
}
