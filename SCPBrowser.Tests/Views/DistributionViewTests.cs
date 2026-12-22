using ScottPlot;
using ScottPlot.Plottables;
using ScottPlot.WPF;
using SCPBrowser.Controls;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Views;

/// <summary>
/// The Distribution view of the Protein Groups tab: runs that share one bin are drawn, the runs the analyses leave out are
/// a curve of their own and not among the cells, and neither view keeps a plate or run name of data that is gone.
/// </summary>
public class DistributionViewTests
{
    private static ProteomicsData Data(params int[] counts)
    {
        var data = new ProteomicsData();
        for (int i = 0; i < counts.Length; i++)
        {
            data.RawFileNames.Add($"r{i}");
            data.ProteinCountPerFile[$"r{i}"] = counts[i];
        }
        return data;
    }

    private static Dictionary<string, int> OnePlate(ProteomicsData data) => data.RawFileNames.ToDictionary(run => run, _ => 1);
    private static readonly Dictionary<int, string> Names = new() { [1] = "Plate of the first project" };

    private static ScottPlot.Plot PlotOf(System.Windows.FrameworkElement control, string chart) => ((WpfPlot)control.FindName(chart)).Plot;

    private static List<double> Heights(Scatter curve) => curve.Data.GetScatterPoints().Select(point => point.Y).ToList();

    [Fact]
    public void RunsThatShareOneBinAreDrawnFromTheAxisUp()
    {
        var curve = Sta.Run(() =>
        {
            var view = new ProteinDistributionControl();
            var data = Data(1210, 1250, 1280);
            view.UpdateChart(data, OnePlate(data), Names);
            return PlotOf(view, "DistributionChart").GetPlottables<Scatter>().Single().Data.GetScatterPoints().Select(p => (p.X, p.Y)).ToList();
        });

        Assert.Equal([(1200.0, 0.0), (1250.0, 3.0), (1300.0, 0.0)], curve);
    }

    [Fact]
    public void TheRunsTheAnalysesLeaveOutAreACurveOfTheirOwn()
    {
        var (curves, legend, axis) = Sta.Run(() =>
        {
            var main = new MainControl();
            var data = Data(120, 130, 1210, 1250, 1410, 2210);
            main.ProteinCutoff = 800;
            main.SetExcludedRuns(["r4"]);
            main.SetContaminantExclusions(["r5"], 0.2);
            main.UpdateChart(data, OnePlate(data), Names);
            var plot = PlotOf((ProteinDistributionControl)main.FindName("ProteinDistribution"), "DistributionChart");
            return (plot.GetPlottables<Scatter>().Select(c => Heights(c).Sum()).ToList(), plot.Legend.ManualItems.Select(i => i.LabelText).ToList(), plot.Axes.Left.Label.Text);
        });

        Assert.Equal([4.0, 2.0], curves);   // the four left out, then the plate's two
        Assert.Contains("Left out of the analyses (4)", legend);
        Assert.Equal("Number of Runs", axis);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void NoNameOfDataThatIsGoneStaysOnEitherChart(bool cleared)
    {
        var (names, ticks, visible) = Sta.Run(() =>
        {
            var histogram = new ProteinHistogramControl();
            var distribution = new ProteinDistributionControl();
            var data = Data(900, 1000, 1100);
            histogram.UpdateChart(data, 0, OnePlate(data), Names);
            distribution.UpdateChart(data, OnePlate(data), Names);
            if (cleared) { histogram.Clear(); distribution.Clear(); }
            else { histogram.UpdateChart(new ProteomicsData()); distribution.UpdateChart(new ProteomicsData()); }
            var plots = new[] { PlotOf(histogram, "ProteinChart"), PlotOf(distribution, "DistributionChart") };
            return (plots.SelectMany(p => p.Legend.ManualItems.Select(i => i.LabelText)).ToList(),
                    ((ScottPlot.TickGenerators.NumericManual)plots[0].Axes.Bottom.TickGenerator).Ticks.Length,
                    plots.Any(p => p.Legend.IsVisible));
        });

        Assert.Empty(names);
        Assert.Equal(0, ticks);
        Assert.False(visible);
    }
}
