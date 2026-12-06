using System.Globalization;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using SCPBrowser.Services;
using SCPBrowser.Tests.Classification;
using SCPBrowser.Tests.Infrastructure;
using Xunit.Abstractions;

namespace SCPBrowser.Tests.Model;

/// <summary>
/// The confidence threshold and the evidence ledger together. A Profile result read on its reference's own scale takes
/// the threshold on its margin percentile. A cell the threshold moves to Undetermined is shown through a relabelled copy
/// of its stored result. That copy must keep what the hover and the diagnostics export read: the raw decision margin
/// and the marker lines, so that its ledger stays complete.
/// </summary>
public class ThresholdLedgerTests(ITestOutputHelper output)
{
    /// <summary>
    /// A project whose reference is built, with its own scale as the import from labelled runs builds it, from half of
    /// its cells, and a key marker declared Strong. Every cell is classified by the Profile method, stored and reopened,
    /// then shown at a threshold the Explorer's slider can set (0.75; its maximum is 1). The cells held out of the
    /// reference reach their percentiles by themselves, and one with a counted marker falls below it. Every moved cell
    /// keeps its stored percentile, decision margin and marker lines. Its ledger is complete and equals the stored
    /// result's, in the export row and in the hover, under the Undetermined label. Threshold 0 moves nothing.
    /// </summary>
    [Fact]
    public async Task ACellTheThresholdMovesToUndeterminedKeepsItsMarginItsMarkerLinesAndACompleteLedger()
    {
        var data = TestProjects.ClassData(classes: 3, cellsPerClass: 8, genes: 100, seed: 131);
        // The reference and its scale from cells 0 to 3 of each class; cells 4 to 7 are scored without being in it.
        var labels = data.BiologicalConditionPerFile.Where(kv => int.Parse(kv.Key[^2..]) < 4).ToDictionary(kv => kv.Key, kv => kv.Value);
        var heldOut = data.RawFileNames.Where(run => !labels.ContainsKey(run)).ToHashSet();
        var parsed = new ReferenceDataService().BuildProteomicReferenceWithScale(data, labels);
        Assert.NotEmpty(parsed.HeldOutCells!);
        string path = Path.Combine(TestData.NewScratchFolder("project"), "project.db");
        await new ProjectDatabaseService(path).CreateProjectAsync("test project", "");
        await new ReferenceDataService().WriteTranscriptomicDataAsync(path, parsed);
        SqlitePools.Release(path);
        await TestProjects.AddRunsAsync(path, data.RawFileNames, "Profile");
        string gene = TestProjects.Gene(0);
        var markers = new Dictionary<string, HashSet<string>> { ["C0"] = new([gene]) };
        var options = new Dictionary<string, Dictionary<string, MarkerDeclaration>>
        {
            ["C0"] = new() { [gene] = new MarkerDeclaration(gene, "C0", MarkerDirection.High, MarkerStrength.Strong) },
        };
        string folder = Path.GetDirectoryName(path)!;

        await Task.Run(async () =>
        {
            var manager = new CellTypeClassificationManager();
            await manager.LoadDatabaseAsync(path);
            await manager.GetOrComputePredictionsAsync(data, path, importId: 1, keyMarkers: markers, forceRecompute: true, markerOptions: options);
        });
        SqlitePools.Release(path);
        var stored = await new CellTypeClassificationService(path).LoadCellTypeClassificationsAsync();
        SqlitePools.Release(path);

        Assert.Same(stored[data.RawFileNames[0]], ConfidenceThresholdView.Apply(stored, 0.0)![data.RawFileNames[0]]);
        Assert.DoesNotContain(ConfidenceThresholdView.Apply(stored, 0.0)!.Values, r => r.TopCellType == ConfidenceThresholdView.Undetermined);

        // The threshold as the Explorer applies it to Profile results: the margin-percentile threshold, the Profile
        // method's own, with the share threshold of the other methods left at 0.
        const double threshold = 0.75;
        var shown = ConfidenceThresholdView.Apply(stored, new ConfidenceThresholds(Share: 0.0, Percentile: threshold))!;
        var moved = shown.Where(kv => kv.Value.TopCellType == ConfidenceThresholdView.Undetermined).Select(kv => kv.Key).ToList();
        Assert.NotEmpty(moved);
        static bool Counted(CellTypePredictionResult r) => r.MarkerTerms?.Any(t => t.Outcome == MarkerOutcome.Counted && t.Contribution != 0.0) == true;
        string hoverRun = moved.Where(run => heldOut.Contains(run) && Counted(stored[run])).OrderBy(run => run, StringComparer.Ordinal).First();
        Assert.True(stored[hoverRun].MarginPercentile < threshold);

        string export = Path.Combine(folder, "diagnostics.tsv");
        await Task.Run(async () =>
        {
            var manager = new CellTypeClassificationManager();
            await manager.LoadDatabaseAsync(path);
            await manager.ExportClassificationDiagnosticsAsync(export, shown, data);
        });
        SqlitePools.Release(path);
        var lines = File.ReadAllLines(export);
        var header = lines[0].Split('\t');
        int predicted = Array.IndexOf(header, "PredictedCellType"), margin = Array.IndexOf(header, "DecisionMargin"),
            profile = Array.IndexOf(header, "ProfileMargin"), marker = Array.IndexOf(header, "MarkerEvidence"), ledgerColumn = Array.IndexOf(header, "Ledger");
        var rows = lines.Skip(1).Select(l => l.Split('\t')).ToDictionary(r => r[0], r => r);

        foreach (string run in moved)
        {
            var before = stored[run];
            var after = shown[run];
            Assert.NotSame(before, after);
            Assert.False(double.IsNaN(before.DecisionMargin));
            Assert.Equal(before.DecisionMargin, after.DecisionMargin);
            Assert.Equal(before.MarginPercentile, after.MarginPercentile);
            Assert.Equal(before.MarkerTerms!, after.MarkerTerms!);
            var ledger = EvidenceLedger.For(after)!;
            Assert.True(ledger.IsComplete, run + ": " + ledger.OneLine());
            Assert.Equal(EvidenceLedger.For(before)!.OneLine(), ledger.OneLine());
            Assert.Equal(before.TopCellType, ledger.Call);

            var row = rows[run];
            Assert.Equal(ConfidenceThresholdView.Undetermined, row[predicted]);
            Assert.Equal(before.DecisionMargin, double.Parse(row[margin], CultureInfo.InvariantCulture), 4);
            Assert.Equal(before.DecisionMargin,
                double.Parse(row[profile], CultureInfo.InvariantCulture) + double.Parse(row[marker], CultureInfo.InvariantCulture), 12);
            Assert.Equal(ledger.OneLine(), row[ledgerColumn]);
            Assert.Contains("; decision margin +", row[ledgerColumn]);
        }

        // The hover over a held-out moved cell with a counted marker: the label, the percentile, the raw margin and the
        // complete ledger.
        var hovered = shown[hoverRun];
        var plotData = SCPBrowser.Tests.Plot.SyntheticProject.Create(10, 10, seed: 223);
        string text = Sta.Run(() =>
        {
            var plot = new ScatterPlotControl();
            plot.Measure(new Size(800, 600));
            plot.Arrange(new Rect(0, 0, 800, 600));
            plot.UpdateLayout();
            plot.UpdatePlot(plotData, new ScatterPlotOptions());
            plot.UpdateLayout();
            var point = plot.DataPoints[3];
            point.PredictedCellType = hovered.TopCellType;
            point.PredictionScore = hovered.TopScore;
            point.FullPrediction = hovered;
            typeof(ScatterPlotControl).GetMethod("ShowHoverEffectAndTooltip", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(plot, [point, new Point(point.XScreen, point.YScreen)]);
            return ((TextBlock)plot.FindName("TooltipText")).Text;
        });
        output.WriteLine(text);
        Assert.Contains("Cell Type: Undetermined", text);
        Assert.Contains("margin percentile " + hovered.MarginPercentile.ToString("F3", CultureInfo.InvariantCulture), text);
        Assert.Contains("decision margin " + hovered.DecisionMargin.ToString("F3", CultureInfo.InvariantCulture) + " (", text);
        Assert.Contains(EvidenceLedger.Describe(stored[hoverRun]), text);
        Assert.Contains("\n   decision margin +", text);
        Assert.DoesNotContain("incomplete", text);
        output.WriteLine($"{moved.Count} of {stored.Count} cells moved to Undetermined at {threshold}; hovered {hoverRun} at percentile {hovered.MarginPercentile}");
    }
}
