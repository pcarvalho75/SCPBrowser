using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Classification;

/// <summary>
/// The user guide names the controls and texts of a cell unlike the reference as the program shows them, read from
/// where the program defines them: the check box and the panel it sits in, the Explorer's header count, the hover line
/// and the export column. The guide cannot drift from them unnoticed.
/// </summary>
public class HelpGuideStringsTests
{
    private static string GuideText()
    {
        string html = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Help", "SCPBrowserHelp.html"));
        return System.Net.WebUtility.HtmlDecode(Regex.Replace(Regex.Replace(html, "<[^>]+>", " "), @"\s+", " "));
    }

    /// <summary>A Profile result stored as Unassigned, resembling C1 most, at rank 1 of 10 among C1's reference cells.</summary>
    private static CellTypePredictionResult StoredUnlike() => new()
    {
        TopCellType = CellTypePredictionResult.Unassigned,
        ScorerMethod = ClassifierMethods.Profile,
        Confidence = 0.0,
        MarginPercentile = 0.0,
        DecisionMargin = 0.02,
        UnlikeReferenceRank = 1,
        UnlikeReferenceOf = 10,
        Scores = new Dictionary<string, CellTypeScore>
        {
            ["C1"] = new CellTypeScore { SpearmanCorrelation = 0.90 },
            ["C0"] = new CellTypeScore { SpearmanCorrelation = 0.88 },
        },
    };

    private static CellTypePredictionResult Profile(string call, double percentile) => new()
    {
        TopCellType = call,
        ScorerMethod = ClassifierMethods.Profile,
        Confidence = percentile,
        MarginPercentile = percentile,
        DecisionMargin = 0.05,
        Scores = new Dictionary<string, CellTypeScore> { [call] = new CellTypeScore { SpearmanCorrelation = 0.95 } },
    };

    [Fact]
    public async Task TheGuideNamesTheCheckBoxItsPanelAndTheHeaderCountAsTheExplorerShowsThem()
    {
        string guide = GuideText();
        var cells = Plot.SyntheticProject.Create(4, 30, seed: 117);
        var runs = cells.RawFileNames;
        var stored = new Dictionary<string, CellTypePredictionResult>
        {
            [runs[0]] = StoredUnlike(), [runs[1]] = Profile("C0", 0.6), [runs[2]] = Profile("C1", 0.7), [runs[3]] = Profile("C0", 0.8),
        };
        var colours = new Dictionary<string, Color> { ["C0"] = Colors.SteelBlue, ["C1"] = Colors.IndianRed };

        var seen = await Sta.RunAsync(async () =>
        {
            var control = new PeptideTicControl();
            control.Measure(new Size(1400, 900));
            control.Arrange(new Rect(0, 0, 1400, 900));
            control.UpdateLayout();
            control.UpdateChart(cells);
            control.SetCellTypePredictions(stored, colours, selectCellTypeMode: true);
            await control.WhenChartIdleAsync();
            var box = (CheckBox)control.FindName("ShowUnassignedCheckBox");
            string header = ((TextBlock)control.FindName("PlotGroupBoxHeader")).Text;
            return ((string)box.Content, ((FrameworkElement)box.Parent).Name, box.IsChecked, header);
        });

        Assert.Contains(seen.Item1, guide);
        Assert.Equal("Show cells unlike the reference as Unassigned", seen.Item1);
        Assert.Equal("ConfidenceThresholdPanel", seen.Item2);
        Assert.Contains("in the Explorer's confidence panel beside the slider", guide);
        Assert.False(seen.Item3);                                   // off by default
        Assert.Contains("off by default, shows marked cells as Unassigned instead", guide);
        Assert.Contains("1 unlike the reference", seen.Item4);
        Assert.Contains("adds \"N unlike the reference\" after its count of cells with predictions", guide);
    }

    [Fact]
    public void TheGuideQuotesTheHoverLineAsTheLedgerWritesIt()
    {
        string line = EvidenceLedger.DescribeNotInReference(ConfidenceThresholdView.Marked(StoredUnlike())).Trim();

        Assert.Equal("Unlike the reference: its correlation with C1 ranks 1 of 10 among the reference's own C1 cells", line);
        string asTheGuideWritesIt = line.Replace("C1", "class").Replace(" 10 ", " N ").Replace(" 1 ", " r ");
        Assert.Contains(asTheGuideWritesIt, GuideText());
    }

    [Fact]
    public async Task TheGuideNamesTheExportColumnAndItsPlaceAsTheExportWritesThem()
    {
        string path = Path.Combine(TestData.NewScratchFolder("guide-strings"), "project.db");
        await new ProjectDatabaseService(path).CreateProjectAsync("test project", "");
        var data = TestProjects.ClassData(classes: 2, cellsPerClass: 6, genes: 80, seed: 119);
        var service = new ReferenceDataService();
        await service.WriteTranscriptomicDataAsync(path,
            service.BuildProteomicReferenceWithScale(data, data.BiologicalConditionPerFile.ToDictionary(kv => kv.Key, kv => kv.Value)));
        var manager = new CellTypeClassificationManager();
        await manager.LoadDatabaseAsync(path);
        SqlitePools.Release(path);
        var stored = data.RawFileNames.ToDictionary(run => run, run => Profile(data.BiologicalConditionPerFile[run], 0.5));
        stored[data.RawFileNames[0]] = StoredUnlike();

        string export = Path.Combine(TestData.NewScratchFolder("guide-strings-export"), "diagnostics.tsv");
        await manager.ExportClassificationDiagnosticsAsync(export, ConfidenceThresholdView.Apply(stored, ConfidenceThresholds.WithShare(0.1))!, data);
        var rows = File.ReadAllLines(export).Select(line => line.Split('\t')).ToList();
        int column = Array.IndexOf(rows[0], "UnlikeReference");

        Assert.True(column > 0);
        Assert.Equal("MarginPercentile", rows[0][column - 1]);
        Assert.Equal("BestClass", rows[0][column + 1]);
        Assert.Equal("yes", rows.Single(r => r[0] == data.RawFileNames[0])[column]);
        Assert.Equal("", rows.Single(r => r[0] == data.RawFileNames[1])[column]);
        Assert.Contains("writes yes in its UnlikeReference column (between MarginPercentile and BestClass; blank for other cells)", GuideText());
    }
}
