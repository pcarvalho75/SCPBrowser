using System.Windows;
using System.Windows.Controls;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.Plot;

namespace SCPBrowser.Tests.Numerics;

/// <summary>
/// The Explorer's k-means colouring survives a redraw of the points that lands while the clustering is computed:
/// switching to K-means shows the k selector, which narrows the plot and redraws it after its resize delay. When the fit
/// takes longer than that delay, the points it was computed on are gone; the clustering must be run again on the points
/// shown, not dropped. The fit is made slow by keeping the thread pool busy for a moment, so the class runs alone.
/// </summary>
[Collection(RunsAloneCollection.Name)]
public class KMeansRedrawRaceTests
{
    [Fact]
    public async Task ClustersSurviveARedrawThatLandsDuringTheFit()
    {
        var data = SyntheticProject.Create(24, 10, seed: 271);
        var control = Sta.Run(() =>
        {
            var c = new PeptideTicControl();
            c.Measure(new Size(1400, 900));
            c.Arrange(new Rect(0, 0, 1400, 900));
            c.UpdateLayout();
            c.UpdateChart(data);
            return c;
        });
        await Sta.RunAsync(() => control.WhenChartIdleAsync());

        // Hold every pool thread for a second, so the fit queued by the switch below waits behind them, well past the
        // plot's 100 ms resize delay.
        int busy = 2 * Math.Max(Environment.ProcessorCount, ThreadPool.ThreadCount);
        var hold = Enumerable.Range(0, busy).Select(_ => Task.Run(() => Thread.Sleep(1000))).ToArray();
        Sta.Run(() =>
        {
            var colour = (ComboBox)control.FindName("ColorModeComboBox");
            colour.SelectedItem = colour.Items.OfType<ComboBoxItem>().First(i => (string)i.Tag == "KMeans");
        });
        await Sta.RunAsync(() => control.WhenChartIdleAsync());
        await Task.WhenAll(hold);
        await Sta.RunAsync(() => control.WhenChartIdleAsync());
        Sta.WaitForIdle();

        var (clusters, status) = Sta.Run(() => (
            ((ScatterPlotControl)control.FindName("ScatterPlot")).DataPoints.Select(p => p.ClusterId).ToList(),
            ((TextBlock)control.FindName("KMeansStatusLabel")).Text));
        Assert.Equal(24, clusters.Count);
        Assert.All(clusters, id => Assert.True(id >= 0, "a point was left without a cluster"));
        Assert.Contains("k=", status);
    }
}
