using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.Plot;

namespace SCPBrowser.Tests.Numerics;

/// <summary>
/// The Explorer's k-means colouring survives a redraw of the points that lands while the clustering is computed (in the
/// app, switching to K-means shows the k selector, which narrows the plot, and the plot redraws itself after its resize
/// delay; whether that comes before or after the fit starts depends on the machine). When the fit ends after such a
/// redraw, the points it was computed on are gone; the clustering must be run again on the points shown, not dropped.
/// The fit is held at the control's fit gate, the test makes the plot's resize redraw itself while it is held and checks
/// at once that it replaced the points, then lets the fit go: the same order on every machine, and no wait on a timer.
/// </summary>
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

        // The first fit waits here until the test lets it go; the fits after it pass straight through.
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int fits = 0;
        IReadOnlyList<DataPoint>? pointsOfTheHeldFit = null;
        var scatter = Sta.Run(() => (ScatterPlotControl)control.FindName("ScatterPlot"));
        var gate = typeof(PeptideTicControl).GetField("_kmeansFitGate", BindingFlags.Instance | BindingFlags.NonPublic)!;
        Sta.Run(() =>
        {
            gate.SetValue(control, new Func<Task>(() =>
            {
                if (Interlocked.Increment(ref fits) > 1)
                    return Task.CompletedTask;
                pointsOfTheHeldFit = scatter.DataPoints;
                reached.TrySetResult();
                return release.Task;
            }));
            var colour = (ComboBox)control.FindName("ColorModeComboBox");
            colour.SelectedItem = colour.Items.OfType<ComboBoxItem>().First(i => (string)i.Tag == "KMeans");
        });

        // The fit is held; while it is, the plot redraws itself as after a resize, which replaces the points the fit
        // was computed on. The hang ceiling only ends a fit that is never reached.
        Assert.Same(reached.Task, await Task.WhenAny(reached.Task, Task.Delay(TimeSpan.FromMinutes(5))));
        var resizeRedraw = typeof(ScatterPlotControl).GetMethod("RedrawAfterResize", BindingFlags.Instance | BindingFlags.NonPublic)!;
        bool redrawn = Sta.Run(() =>
        {
            resizeRedraw.Invoke(scatter, null);
            return !ReferenceEquals(scatter.DataPoints, pointsOfTheHeldFit);
        });
        Assert.True(redrawn, "The points were not redrawn while the fit was held, so the test proved nothing.");

        release.SetResult();
        await Sta.RunAsync(() => control.WhenChartIdleAsync());
        Sta.WaitForIdle();
        await Sta.RunAsync(() => control.WhenChartIdleAsync());

        var (clusters, status) = Sta.Run(() => (
            scatter.DataPoints.Select(p => p.ClusterId).ToList(),
            ((TextBlock)control.FindName("KMeansStatusLabel")).Text));
        Assert.True(fits >= 2, "The held fit's result was not followed by a fit on the redrawn points.");
        Assert.Equal(24, clusters.Count);
        Assert.All(clusters, id => Assert.True(id >= 0, "a point was left without a cluster"));
        Assert.Contains("k=", status);
    }
}
