using System.Diagnostics;
using ScottPlot.Plottables;
using ScottPlot.TickGenerators;
using ScottPlot.WPF;
using SCPBrowser.Controls;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using Xunit.Abstractions;

namespace SCPBrowser.Tests.Views;

/// <summary>
/// The protein histogram names its bars only while the names can be read (up to 80 bars), and a cutoff move, or a
/// filter pass that leaves the runs and their counts as they were, updates the drawn plot in place.
/// </summary>
public class HistogramUpdateTests(ITestOutputHelper output)
{
    /// <summary><paramref name="runs"/> runs with 1000 to 1000 + 10 (runs - 1) proteins, a new object each call.</summary>
    private static ProteomicsData Runs(int runs)
    {
        var data = new ProteomicsData();
        for (int i = 0; i < runs; i++)
        {
            string run = $"run{i:D4}";
            data.RawFileNames.Add(run);
            data.ProteinCountPerFile[run] = 1000 + 10 * i;
        }
        return data;
    }

    private static WpfPlot Chart(ProteinHistogramControl histogram) => (WpfPlot)histogram.FindName("ProteinChart");

    [Theory]
    [InlineData(80, 80)]
    [InlineData(81, 0)]
    public void BarsAreNamedOnlyUpTo80(int runs, int expectedLabels)
    {
        int labels = Sta.Run(() =>
        {
            var histogram = new ProteinHistogramControl();
            histogram.UpdateChart(Runs(runs), cutoff: 0);
            Chart(histogram).Plot.GetImage(1200, 500);   // ticks are laid out when the plot is drawn
            return ((NumericManual)Chart(histogram).Plot.Axes.Bottom.TickGenerator).Ticks.Length;
        });

        Assert.Equal(expectedLabels, labels);
    }

    [Fact]
    public void ACutoffMoveUpdatesTheLineAndColoursInPlace()
    {
        var plates = Runs(10).RawFileNames.ToDictionary(r => r, _ => 1);
        var names = new Dictionary<int, string> { [1] = "Plate 1" };

        var result = Sta.Run(() =>
        {
            var histogram = new ProteinHistogramControl();
            histogram.UpdateChart(Runs(10), cutoff: 1000, rawFileToPlateId: plates, plateIdToName: names);
            var plot = Chart(histogram).Plot;
            var before = plot.GetPlottables().ToList();

            // The spinner moves the cutoff; then the filter pass hands the same runs and counts in a new object.
            histogram.UpdateChart(Runs(10), cutoff: 1045, rawFileToPlateId: plates, plateIdToName: names);
            var after = plot.GetPlottables().ToList();
            var bars = after.OfType<BarPlot>().Single().Bars;
            return (SamePlottables: before.SequenceEqual(after),
                    Line: after.OfType<HorizontalLine>().Single().Position,
                    Shaded: after.OfType<ScottPlot.Plottables.Rectangle>().Single().Y2,
                    Grey: bars.Count(b => b.FillColor == ProteinHistogramControl.CutoffExcludedGrey));
        });

        Assert.True(result.SamePlottables);
        Assert.Equal(1045, result.Line);
        Assert.Equal(1045, result.Shaded);
        Assert.Equal(5, result.Grey);   // 1000, 1010, 1020, 1030 and 1040 are below 1045
    }

    [Fact]
    public void OtherCountsBuildThePlotAgain()
    {
        bool rebuilt = Sta.Run(() =>
        {
            var histogram = new ProteinHistogramControl();
            histogram.UpdateChart(Runs(10), cutoff: 1000);
            var before = Chart(histogram).Plot.GetPlottables().OfType<BarPlot>().Single();
            histogram.UpdateChart(Runs(11), cutoff: 1000);
            return !ReferenceEquals(before, Chart(histogram).Plot.GetPlottables().OfType<BarPlot>().Single());
        });

        Assert.True(rebuilt);
    }

    /// <summary>
    /// Time of one protein cutoff spinner tick as the app makes it: the histogram is updated with the new cutoff
    /// (MainControl), then again after the filter pass with the same runs in a new data object (MainWindow). Opt-in.
    /// </summary>
    [BenchmarkFact]
    public void SpinnerTickTime()
    {
        foreach (int runs in new[] { 90, 1000, 3000 })
        {
            double ms = Sta.Run(() =>
            {
                var histogram = new ProteinHistogramControl();
                histogram.Measure(new System.Windows.Size(1200, 500));
                histogram.Arrange(new System.Windows.Rect(0, 0, 1200, 500));
                var data = Runs(runs);
                histogram.UpdateChart(data, cutoff: 1000);
                var watch = Stopwatch.StartNew();
                const int ticks = 20;
                for (int t = 1; t <= ticks; t++)
                {
                    // Each update is drawn, as the screen draws it after Refresh.
                    histogram.UpdateChart(data, cutoff: 1000 + 10 * t);
                    Chart(histogram).Plot.GetImage(1200, 500);
                    histogram.UpdateChart(Runs(runs), cutoff: 1000 + 10 * t);
                    Chart(histogram).Plot.GetImage(1200, 500);
                }
                return watch.Elapsed.TotalMilliseconds / ticks;
            });
            output.WriteLine($"{runs} runs: {ms:F2} ms per spinner tick");
        }
    }
}
