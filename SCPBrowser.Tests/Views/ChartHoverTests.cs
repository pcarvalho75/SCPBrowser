using System.Diagnostics;
using System.Reflection;
using System.Windows;
using System.Windows.Media;
using SCPBrowser.Tests.Infrastructure;
using Xunit.Abstractions;

namespace SCPBrowser.Tests.Views;

/// <summary>
/// The identification box plot and bar chart draw the hover in a layer of its own: moving the mouse over a dot or bar
/// does not draw the figure again. The box plot's dot spread is computed once per distinct value, with the same result
/// as over every pair of runs.
/// </summary>
public class ChartHoverTests(ITestOutputHelper output)
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    /// <summary>A box plot that counts how often its figure is drawn.</summary>
    private sealed class CountingBoxPlot : IdentificationBoxPlot
    {
        public int Renders;
        protected override void OnRender(DrawingContext dc) { Renders++; base.OnRender(dc); }
    }

    private sealed class CountingBarChart : RunBarChart
    {
        public int Renders;
        protected override void OnRender(DrawingContext dc) { Renders++; base.OnRender(dc); }
    }

    /// <summary><paramref name="n"/> runs with whole-number values between 1000 and 1199, so many repeat.</summary>
    private static List<BoxPlotRun> Runs(int n) =>
        Enumerable.Range(0, n).Select(i => new BoxPlotRun
        {
            RunName = $"run{i:D4}",
            Value = 1000 + (i * 37 % 200),
            Color = Colors.SteelBlue,
        }).ToList();

    private static BoxPlotCategory[] OneBox(int n) => new[]
    {
        new BoxPlotCategory { Key = "c", Label = "Condition", Boxes = new[] { new BoxPlotBox { Label = "Condition", Color = Colors.SteelBlue, Runs = Runs(n) } } },
    };

    private static void LayOut(FrameworkElement element)
    {
        element.Measure(new Size(900, 520));
        element.Arrange(new Rect(0, 0, 900, 520));
        element.UpdateLayout();
    }

    /// <summary>A field of a value tuple held as an object (the hit lists hold tuples of private types).</summary>
    private static T Item<T>(object tuple, int index) => (T)tuple.GetType().GetField($"Item{index}")!.GetValue(tuple)!;

    private static List<string> HoverTexts(Visual element)
    {
        var layer = (DrawingVisual)VisualTreeHelper.GetChild(element, 0);
        var texts = new List<string>();
        void Walk(Drawing? d)
        {
            if (d is DrawingGroup g) foreach (var c in g.Children) Walk(c);
            else if (d is GlyphRunDrawing glyphs && glyphs.GlyphRun.Characters is { } chars) texts.Add(new string(chars.ToArray()));
        }
        Walk(layer.Drawing);
        return texts;
    }

    [Fact]
    public void HoveringADotDrawsOnlyTheHoverLayer()
    {
        var result = Sta.Run(() =>
        {
            var plot = new CountingBoxPlot { Categories = OneBox(40) };
            LayOut(plot);
            int rendersBefore = plot.Renders;
            var hits = (System.Collections.IList)typeof(IdentificationBoxPlot).GetField("_dotHits", Private)!.GetValue(plot)!;
            Point center = Item<Point>(hits[0]!, 1);
            string runName = Item<BoxPlotRun>(hits[0]!, 4).RunName;
            typeof(IdentificationBoxPlot).GetMethod("HoverAt", Private)!.Invoke(plot, [center]);
            plot.UpdateLayout();
            return (Renders: plot.Renders - rendersBefore, Texts: HoverTexts(plot), RunName: runName);
        });

        Assert.Equal(0, result.Renders);
        Assert.Contains(result.RunName, result.Texts);
    }

    [Fact]
    public void HoveringABarDrawsOnlyTheHoverLayer()
    {
        var result = Sta.Run(() =>
        {
            var chart = new CountingBarChart
            {
                Groups = new[]
                {
                    new RunBarGroup { Key = "c", Label = "Condition", Bars = Enumerable.Range(0, 20).Select(i => new RunBar { RunName = $"run{i:D2}", Total = 1000 + 10 * i, Kept = 1000 + 10 * i, Color = Colors.SteelBlue }).ToList() },
                },
            };
            LayOut(chart);
            int rendersBefore = chart.Renders;
            var hits = (System.Collections.IList)typeof(RunBarChart).GetField("_barHits", Private)!.GetValue(chart)!;
            Rect bar = Item<Rect>(hits[0]!, 1);
            string runName = Item<RunBar>(hits[0]!, 3).RunName;
            var hover = typeof(RunBarChart).GetMethod("HoverAt", Private)!;
            hover.Invoke(chart, [new Point(bar.X + bar.Width / 2, bar.Bottom - 2)]);
            hover.Invoke(chart, [new Point(bar.X + bar.Width / 2, bar.Bottom - 4)]);   // the label follows the mouse
            chart.UpdateLayout();
            return (Renders: chart.Renders - rendersBefore, Texts: HoverTexts(chart), RunName: runName);
        });

        Assert.Equal(0, result.Renders);
        Assert.Contains(result.RunName, result.Texts);
    }

    [Fact]
    public void TheDotSpreadIsTheSameAsOverEveryPairOfRuns()
    {
        var runs = Runs(300);
        var jitter = (double[])typeof(IdentificationBoxPlot).GetMethod("ComputeJitter", BindingFlags.Static | BindingFlags.NonPublic)!
            .Invoke(null, [runs])!;

        // The spread as computed over every pair of runs.
        int n = runs.Count;
        var order = Enumerable.Range(0, n).OrderBy(i => runs[i].Value).ThenBy(i => runs[i].RunName, StringComparer.Ordinal).ToArray();
        var expected = new double[n];
        for (int rank = 0; rank < n; rank++)
            expected[order[rank]] = (0.5 + rank * 0.6180339887498949) % 1.0 * 2.0 - 1.0;
        var values = runs.Select(r => r.Value).ToArray();
        double mean = values.Average();
        double sd = Math.Sqrt(values.Sum(v => (v - mean) * (v - mean)) / (n - 1));
        var sorted = values.OrderBy(v => v).ToArray();
        double Quantile(double q) { double pos = q * (n - 1); int lo = (int)Math.Floor(pos); int hi = Math.Min(lo + 1, n - 1); return sorted[lo] + (pos - lo) * (sorted[hi] - sorted[lo]); }
        double iqr = Quantile(0.75) - Quantile(0.25);
        double bandwidth = 0.9 * (iqr > 0 ? Math.Min(sd, iqr / 1.34) : sd) * Math.Pow(n, -0.2);
        var density = values.Select(vi => values.Sum(vj => Math.Exp(-0.5 * Math.Pow((vi - vj) / bandwidth, 2)))).ToArray();
        double max = density.Max();
        for (int i = 0; i < n; i++)
            expected[i] *= 0.15 + 0.85 * density[i] / max;

        for (int i = 0; i < n; i++)
            Assert.Equal(expected[i], jitter[i], 12);
    }

    /// <summary>
    /// Opt-in timings for the largest condition: drawing the figure after an option click (new boxes) and one mouse
    /// move over a dot, each followed by the layout pass that draws.
    /// </summary>
    [BenchmarkFact]
    public void OptionClickAndHoverTimes()
    {
        foreach (int n in new[] { 1000, 3000 })
        {
            var (click, hover) = Sta.Run(() =>
            {
                var plot = new CountingBoxPlot { Categories = OneBox(n) };
                LayOut(plot);
                var watch = Stopwatch.StartNew();
                for (int i = 0; i < 5; i++)
                {
                    plot.Categories = OneBox(n);
                    plot.UpdateLayout();
                }
                double clickMs = watch.Elapsed.TotalMilliseconds / 5;

                var hits = (System.Collections.IList)typeof(IdentificationBoxPlot).GetField("_dotHits", Private)!.GetValue(plot)!;
                var hoverAt = typeof(IdentificationBoxPlot).GetMethod("HoverAt", Private)!;
                watch.Restart();
                for (int i = 0; i < 20; i++)
                {
                    hoverAt.Invoke(plot, [Item<Point>(hits[i * 7 % hits.Count]!, 1)]);
                    plot.UpdateLayout();
                }
                return (clickMs, watch.Elapsed.TotalMilliseconds / 20);
            });
            output.WriteLine($"{n} runs in one box: option click {click:F1} ms, hover move {hover:F2} ms");
        }
    }
}
