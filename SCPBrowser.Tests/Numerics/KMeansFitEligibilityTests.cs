using System.Windows;
using System.Windows.Controls;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.Plot;

namespace SCPBrowser.Tests.Numerics;

/// <summary>
/// The Explorer's k-means is fitted only on the runs that are neither excluded by hand nor over the contaminant cutoff:
/// an extreme run the user excluded does not decide the clusters of the others, and when no run is eligible there are no
/// clusters and the k box says why, instead of a fit on the excluded runs.
/// </summary>
public class KMeansFitEligibilityTests
{
    [Fact]
    public void AMaskThatSelectsNoPoint_GivesNoClusters()
    {
        var points = new[] { new[] { 0.0, 0.0 }, new[] { 1.0, 1.0 }, new[] { 5.0, 5.0 } };

        var result = KMeansClusteringService.Fit(points, new bool[points.Length], k: 2, seed: 42);

        Assert.Equal(0, result.K);
        Assert.Empty(result.Centroids);
        Assert.All(result.Assignments, a => Assert.Equal(-1, a));
    }

    [Fact]
    public void FitMask_LeavesOutRunsExcludedByHandOrOverTheContaminantCutoff()
    {
        var reasons = new[]
        {
            ExclusionReason.None,
            ExclusionReason.ExcludedByHand,
            ExclusionReason.ContaminantRatio,
            ExclusionReason.ExcludedByHand | ExclusionReason.ContaminantRatio,
            ExclusionReason.UncheckedPlate,
            ExclusionReason.LassoExcluded | ExclusionReason.UncheckedCellType,
        };
        var points = reasons.Select((r, i) => new DataPoint { RunName = $"run{i}", ExclusionReasons = r }).ToList();

        Assert.Equal(new[] { true, false, false, false, true, true }, KMeansDisplayedAxes.FitMask(points));
    }

    [Fact]
    public async Task ExtremeRunsExcludedByHandOrByContaminants_DoNotMoveTheClusters()
    {
        var data = SyntheticProject.Create(24, 10, seed: 281);
        string byHand = data.RawFileNames[23], contaminated = data.RawFileNames[22];
        foreach (var run in new[] { byHand, contaminated })
        {
            data.PeptideCountPerFile[run] = 1_000_000;
            data.TotalIonCurrentPerFile[run] = 1e15;
        }
        var control = await ExplorerInKMeansAsync(data, k: 2,
            excludedByHand: new HashSet<string> { byHand }, overContaminantCutoff: new HashSet<string> { contaminated });

        var (points, viewMode, logLog, status) = Sta.Run(() => (
            ((ScatterPlotControl)control.FindName("ScatterPlot")).DataPoints
                .Select(p => (p.RunName, p.PeptideCount, p.TicValue, p.ClusterId)).ToList(),
            (string)((ComboBoxItem)((ComboBox)control.FindName("ViewModeComboBox")).SelectedItem).Tag,
            ((CheckBox)control.FindName("LogLogCheckBox")).IsChecked == true,
            ((TextBlock)control.FindName("KMeansStatusLabel")).Text));
        Assert.Equal(24, points.Count);
        Assert.Contains("k=2", status);

        // The clusters a fit on the 22 eligible runs alone gives them.
        var eligible = points.Where(p => p.RunName != byHand && p.RunName != contaminated).ToList();
        var alone = KMeansClusteringService.Fit(
            KMeansDisplayedAxes.Coordinates(
                eligible.Select(p => new DataPoint { RunName = p.RunName, PeptideCount = p.PeptideCount, TicValue = p.TicValue }).ToList(),
                viewMode, logLog),
            fitMask: null, k: 2, seed: 42);
        Assert.Equal(2, alone.Assignments.Distinct().Count());

        for (int i = 0; i < eligible.Count; i++)
            for (int j = i + 1; j < eligible.Count; j++)
                Assert.True((eligible[i].ClusterId == eligible[j].ClusterId) == (alone.Assignments[i] == alone.Assignments[j]),
                    $"{eligible[i].RunName} and {eligible[j].RunName} are clustered differently from a fit without the excluded runs");
        // The excluded runs are still assigned, to the nearest cluster fitted without them.
        Assert.All(points, p => Assert.True(p.ClusterId >= 0, $"{p.RunName} was left without a cluster"));
    }

    [Fact]
    public async Task EveryRunExcluded_GivesNoClustersAndSaysWhy()
    {
        var data = SyntheticProject.Create(12, 10, seed: 282);
        var control = await ExplorerInKMeansAsync(data, k: 2,
            excludedByHand: new HashSet<string>(data.RawFileNames.Take(8)),
            overContaminantCutoff: new HashSet<string>(data.RawFileNames.Skip(8)));

        var (clusters, status) = Sta.Run(() => (
            ((ScatterPlotControl)control.FindName("ScatterPlot")).DataPoints.Select(p => p.ClusterId).ToList(),
            ((TextBlock)control.FindName("KMeansStatusLabel")).Text));

        Assert.Equal(12, clusters.Count);
        Assert.All(clusters, id => Assert.Equal(-1, id));
        Assert.Equal(KMeansDisplayedAxes.NoEligibleRuns, status);

        // Drawn again, it still says why.
        Sta.Run(() => control.UpdateChart(data, clearSelections: false));
        await Sta.RunAsync(() => control.WhenChartIdleAsync());
        Assert.Equal(KMeansDisplayedAxes.NoEligibleRuns, Sta.Run(() => ((TextBlock)control.FindName("KMeansStatusLabel")).Text));
    }

    private static async Task<PeptideTicControl> ExplorerInKMeansAsync(
        ProteomicsData data, int k, HashSet<string> excludedByHand, HashSet<string> overContaminantCutoff)
    {
        var control = Sta.Run(() =>
        {
            var c = new PeptideTicControl();
            c.Measure(new Size(1400, 900));
            c.Arrange(new Rect(0, 0, 1400, 900));
            c.UpdateLayout();
            c.SetExcludedRuns(excludedByHand);
            c.SetContaminantRatioExcludedRuns(overContaminantCutoff);
            c.UpdateChart(data);
            return c;
        });
        await Sta.RunAsync(() => control.WhenChartIdleAsync());
        Sta.Run(() =>
        {
            var box = control.FindName("KValueBox");
            box.GetType().GetProperty("Value")!.SetValue(box, (double?)k);
            var colour = (ComboBox)control.FindName("ColorModeComboBox");
            colour.SelectedItem = colour.Items.OfType<ComboBoxItem>().First(i => (string)i.Tag == "KMeans");
        });
        // Showing the k box narrows the plot, which redraws it (and clusters again) after a short resize delay.
        await Sta.RunAsync(() => control.WhenChartIdleAsync());
        Sta.WaitForIdle();
        await Sta.RunAsync(() => control.WhenChartIdleAsync());
        return control;
    }
}
