using System.ComponentModel;
using System.Globalization;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using SCPBrowser.Models;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Plot;

/// <summary>
/// The Explorer plot draws every run when it is given no filter, keeps its axis title clear of the numbers, describes a
/// point once, and its SVG has the sizes and lines of the screen without drawing the picture as well.
/// </summary>
public sealed class PlotDrawingTests
{
    private static ScatterPlotControl LaidOutPlot()
    {
        var plot = new ScatterPlotControl();
        plot.Measure(new Size(800, 600));
        plot.Arrange(new Rect(0, 0, 800, 600));
        plot.UpdateLayout();
        return plot;
    }

    [Fact]
    public void APcaPlotGivenNoFilterShowsEveryRunSelectedInItsColour()
    {
        var data = SyntheticProject.Create(20, 40, seed: 39);
        var (points, selected, grey) = Sta.Run(() =>
        {
            var plot = LaidOutPlot();
            plot.UpdatePlot(data, new ScatterPlotOptions { UsePcaView = true, DimRedSettings = DimensionReductionSettings.CreateDefaults() });
            return (plot.DataPoints.Count, plot.DataPoints.Count(p => p.IsSelected), plot.DataPoints.Count(p => p.FillColor == Color.FromRgb(210, 210, 210)));
        });

        Assert.Equal(20, points);
        Assert.Equal(20, selected);
        Assert.Equal(0, grey);
    }

    /// <summary>
    /// An export writes the axis numbers in its own form and puts the screen's back: two changes of each number. The SVG
    /// makes them once, as the image does, and draws no picture besides.
    /// </summary>
    [Fact]
    public void SavingTheSvgPreparesThePlotOnce()
    {
        var data = SyntheticProject.Create(20, 10, seed: 40);
        var before = CultureInfo.CurrentCulture;
        var (changes, kept, svg) = Sta.Run(() =>
        {
            try
            {
                CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("pt-BR");   // the screen writes 1,0E+007, a file 1.0E+007
                var plot = LaidOutPlot();
                plot.UpdatePlot(data, new ScatterPlotOptions { UseLogLog = true });
                plot.UpdateLayout();
                var number = ((Canvas)plot.FindName("PlotCanvas")).Children.OfType<TextBlock>().First(t => t.Text.Contains("E+"));
                string shown = number.Text;
                int changed = 0;
                var text = DependencyPropertyDescriptor.FromProperty(TextBlock.TextProperty, typeof(TextBlock));
                EventHandler count = (_, _) => changed++;
                text.AddValueChanged(number, count);
                string written = plot.BuildExportSvg();
                text.RemoveValueChanged(number, count);
                return (changed, number.Text == shown, written);
            }
            finally
            {
                CultureInfo.CurrentCulture = before;
            }
        });

        Assert.Equal(2, changes);
        Assert.True(kept);
        Assert.Contains("<circle", svg);
        Assert.Contains(".0E+", svg);
        Assert.DoesNotContain(",0E+", svg);
    }

    [Fact]
    public void ThePointUnderTheMouseIsDescribedOnceUntilAnotherIsReached()
    {
        var data = SyntheticProject.Create(20, 10, seed: 56);
        var (kept, changed) = Sta.Run(() =>
        {
            var plot = LaidOutPlot();
            plot.UpdatePlot(data, new ScatterPlotOptions { UseLogLog = true });
            var hover = typeof(ScatterPlotControl).GetMethod("HoverAt", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var tooltip = (TextBlock)plot.FindName("TooltipText");
            var first = plot.DataPoints[0];
            var far = plot.DataPoints.OrderByDescending(p => Math.Abs(p.XScreen - first.XScreen) + Math.Abs(p.YScreen - first.YScreen)).First();
            hover.Invoke(plot, [new Point(first.XScreen, first.YScreen)]);
            string described = tooltip.Text;
            hover.Invoke(plot, [new Point(first.XScreen + 0.5, first.YScreen)]);
            bool same = ReferenceEquals(described, tooltip.Text);
            hover.Invoke(plot, [new Point(far.XScreen, far.YScreen)]);
            return (same, tooltip.Text != described);
        });

        Assert.True(kept, "the description was written again for the same point");
        Assert.True(changed);
    }

    [Fact]
    public void ALassoBeingDrawnMakesNoNewColourAtEachMove()
    {
        bool same = Sta.Run(() =>
        {
            var lasso = new SelectionManager();
            lasso.StartDrawing(new Point(0, 0));
            lasso.UpdateDrawing(new Point(100, 0));
            var first = lasso.GetStartPointIndicator().Fill;
            lasso.UpdateDrawing(new Point(120, 30));
            return ReferenceEquals(first, lasso.GetStartPointIndicator().Fill);
        });

        Assert.True(same);
    }

    [Fact]
    public void TheTitleOfTheYAxisIsClearOfItsNumbers()
    {
        var data = SyntheticProject.Create(20, 10, seed: 57);
        foreach (string run in data.RawFileNames)
            data.TotalIonCurrentPerFile[run] = 1e7 * (1 + data.RawFileNames.IndexOf(run));
        double gap = Sta.Run(() =>
        {
            var plot = LaidOutPlot();
            plot.UpdatePlot(data, new ScatterPlotOptions { UseLogLog = false });
            plot.UpdateLayout();
            var canvas = (Canvas)plot.FindName("PlotCanvas");
            Rect Bounds(TextBlock text) => text.TransformToAncestor(canvas).TransformBounds(new Rect(text.RenderSize));
            var texts = canvas.Children.OfType<TextBlock>().ToList();
            var title = Bounds(texts.Single(t => t.Text.StartsWith("Summed Precursor", StringComparison.Ordinal)));
            Renders.Save(plot, "plot-y-axis", 800, 600);
            return texts.Where(t => t.Text.Contains("E+")).Select(Bounds).Where(b => b.Right < 80 && b.Left > 0).Min(b => b.Left) - title.Right;
        });

        Assert.True(gap >= 3, $"the numbers begin {gap:0.0} px after the title");
    }

    /// <summary>A figure's shape without an outline is as large in the SVG as on the screen, and a text keeps its lines.</summary>
    [Fact]
    public void AShapeWithoutAnOutlineAndATextOfTwoLinesAreTheSameInTheSvg()
    {
        string svg = Sta.Run(() =>
        {
            var canvas = new Canvas { Width = 100, Height = 80 };
            canvas.Children.Add(new Rectangle { Width = 40, Height = 20, Fill = Brushes.Red });
            canvas.Children.Add(new TextBlock { Text = "first\nsecond" });
            var figure = new Border { Child = canvas };
            figure.Measure(new Size(100, 80));
            figure.Arrange(new Rect(0, 0, 100, 80));
            figure.UpdateLayout();
            return PlotSvg.Write(figure, canvas, canvas);
        });

        Assert.Contains("width=\"40\" height=\"20\"", svg);
        Assert.Contains(">first</text>", svg);
        Assert.Contains(">second</text>", svg);
    }
}
