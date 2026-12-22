using System.Globalization;
using System.Reflection;
using System.Windows;
using System.Windows.Media;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Views;

/// <summary>
/// The identification figures: an axis line is where its label says, whatever the range of the counts, and the title and
/// the legend of a saved bar chart do not cover each other.
/// </summary>
public class PlotAxisAndHeaderTests
{
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    [Fact]
    public void EveryTickOfTheBoxPlotIsWhereItsLabelSays()
    {
        var wrong = Sta.Run(() =>
        {
            var found = new List<string>();
            var layoutType = typeof(IdentificationBoxPlot).GetNestedType("Layout", Any)!;
            foreach (int range in Enumerable.Range(1, 400).Concat([700, 1500, 9000, 26000]))
                foreach (double height in new[] { 180.0, 300, 500 })
                {
                    var plot = new IdentificationBoxPlot
                    {
                        Categories = [new BoxPlotCategory { Key = "a", Label = "a", Boxes = [new BoxPlotBox { Runs = [new BoxPlotRun { RunName = "x", Value = 7001 }, new BoxPlotRun { RunName = "y", Value = 7001 + range }] }] }],
                    };
                    object layout = Activator.CreateInstance(layoutType, nonPublic: true)!;
                    typeof(IdentificationBoxPlot).GetMethod("ComputeYScale", Any)!.Invoke(plot, [layout, height]);
                    var ticks = (List<double>)layoutType.GetField("Ticks")!.GetValue(layout)!;
                    foreach (double tick in ticks)
                    {
                        string label = (string)typeof(IdentificationBoxPlot).GetMethod("FormatTick", Any)!.Invoke(null, [layout, tick])!;
                        if (Math.Abs(double.Parse(label, NumberStyles.Number, CultureInfo.CurrentCulture) - tick) > 1e-6)
                            found.Add($"range {range}, height {height}: {tick} labelled {label}");
                    }
                    if (ticks.Count is < 1 or > 13)   // about 40 px apart at the densest
                        found.Add($"range {range}, height {height}: {ticks.Count} ticks");
                }
            return found;
        });

        Assert.Empty(wrong);
    }

    [Fact]
    public void EveryTickOfTheBarChartIsAWholeNumber()
    {
        var scale = typeof(RunBarChart).GetMethod("NiceScale", Any)!;
        foreach (double max in Enumerable.Range(1, 300).Select(i => (double)i).Concat([1234, 9999, 25000]))
        {
            var (top, step) = ((double, double))scale.Invoke(null, [max])!;
            Assert.True(step == Math.Floor(step) && step >= 1, $"max {max}: step {step}");
            Assert.True(top >= max && top / step <= 11, $"max {max}: top {top}, step {step}");
        }
    }

    [Theory]
    [InlineData("Biological conditions", 2)]
    [InlineData("Biological conditions", 12)]
    [InlineData("Plates", 6)]
    [InlineData("Identifications of the second experiment, both conditions", 6)]
    public void TheTitleAndTheLegendOfASavedBarChartDoNotOverlap(string title, int bars)
    {
        var (titleBox, legendBox, plotLeft) = Sta.Run(() =>
        {
            var chart = new RunBarChart
            {
                GroupTitle = title,
                Groups = [new RunBarGroup { Key = "a", Label = "Control", Bars = Enumerable.Range(0, bars).Select(i => new RunBar { RunName = $"r{i}", Total = 1500, Kept = 1300, Color = Colors.SteelBlue }).ToArray() }],
            };
            var texts = new List<(string Text, Rect Box)>();
            void Walk(DrawingGroup group)
            {
                foreach (var child in group.Children)
                    if (child is DrawingGroup inner) Walk(inner);
                    else if (child is GlyphRunDrawing glyphs) texts.Add((new string(glyphs.GlyphRun.Characters.ToArray()), glyphs.Bounds));
            }
            Walk(chart.RenderToDrawing());
            Rect Union(params string[] parts) => texts.Where(t => t.Box.Top < 30 && parts.Any(p => t.Text.Length > 0 && p.Contains(t.Text.Trim()))).Aggregate(Rect.Empty, (all, t) => Rect.Union(all, t.Box));
            return (Union(title), Union("Kept", "Removed as background"), 62.0);
        });

        Assert.False(titleBox.IsEmpty || legendBox.IsEmpty);
        Assert.True(titleBox.Right < legendBox.Left - 10, $"title ends at {titleBox.Right:F0}, legend starts at {legendBox.Left:F0}");
        Assert.True(titleBox.Left >= plotLeft - 1, $"title starts at {titleBox.Left:F0}");
    }
}
