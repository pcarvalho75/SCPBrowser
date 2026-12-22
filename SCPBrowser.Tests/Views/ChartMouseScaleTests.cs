using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using ScottPlot;
using ScottPlot.WPF;
using SCPBrowser.Controls;
using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Views;

/// <summary>
/// The mouse picks what is under it at every display scale: the bar of the protein histogram (its tooltip and its
/// right-click Exclude) and the cell of the Cell Plate Viewer's scatter. The plots are drawn in device pixels, as on a
/// screen of that scale, and the mouse is put on a bar or a dot of a control that is never shown.
/// </summary>
public class ChartMouseScaleTests
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    /// <summary>Draws the chart as a screen of this scale does, and gives the place of a data point on it in WPF units.</summary>
    private static Point PlaceOf(WpfPlot chart, Coordinates point, double scale)
    {
        chart.Plot.RenderInMemory((int)Math.Round(chart.ActualWidth * scale), (int)Math.Round(chart.ActualHeight * scale));
        Pixel pixel = chart.Plot.GetPixel(point);
        return new Point(pixel.X / scale, pixel.Y / scale);
    }

    [Theory]
    [InlineData(1.0)]
    [InlineData(1.25)]
    [InlineData(1.5)]
    [InlineData(2.0)]
    public void TheHistogramNamesTheBarUnderTheMouse(double scale)
    {
        var data = new ProteomicsData();
        for (int i = 0; i < 20; i++)
        {
            data.RawFileNames.Add($"run{i:D2}");
            data.ProteinCountPerFile[$"run{i:D2}"] = 1000 + 10 * i;
        }

        var (named, expected) = Sta.Run(() =>
        {
            var histogram = new ProteinHistogramControl();
            using var host = new HiddenHost(histogram, 900, 400, scale);
            histogram.UpdateChart(data, cutoff: 0);
            var chart = (WpfPlot)histogram.FindName("ProteinChart");
            var barUnder = typeof(ProteinHistogramControl).GetMethod("BarUnder", Private)!;
            var labels = (string[])typeof(ProteinHistogramControl).GetField("_barLabels", Private)!.GetValue(histogram)!;
            var under = new List<string>();
            foreach (int bar in new[] { 0, 7, 13, 19 })
            {
                var mouse = host.MouseAt(chart, PlaceOf(chart, new Coordinates(bar, 500), scale));
                under.Add(barUnder.Invoke(histogram, [mouse]) is int index ? labels[index] : "none");
            }
            return (under, new[] { 0, 7, 13, 19 }.Select(b => labels[b]).ToList());
        });

        Assert.Equal(expected, named);
    }

    [Theory]
    [InlineData(1.0)]
    [InlineData(1.5)]
    public void TheCellPlateViewerPicksTheCellUnderTheMouse(double scale)
    {
        // A grid of cells over the scatter's axes, diameter by intensity.
        var cells = Enumerable.Range(0, 25).Select(i => new IsolatedCell { CellId = i + 1, DropNo = i + 1, Diameter = 10 + i % 5, Intensity = 100 + 50 * (i / 5) }).ToList();

        var picked = Sta.Run(() =>
        {
            var viewer = new CellPlateViewerControl();
            using var host = new HiddenHost(viewer, 1200, 800, scale);
            typeof(CellPlateViewerControl).GetField("_cells", Private)!.SetValue(viewer, cells);
            typeof(CellPlateViewerControl).GetMethod("RenderScatter", Private)!.Invoke(viewer, null);
            viewer.UpdateLayout();
            var chart = (WpfPlot)viewer.FindName("GatingChart");
            var nearest = typeof(CellPlateViewerControl).GetMethod("CellNearest", Private)!;
            return cells.Select(cell =>
            {
                var mouse = host.MouseAt(chart, PlaceOf(chart, new Coordinates(cell.Diameter!.Value, cell.Intensity!.Value), scale));
                return ((IsolatedCell?)nearest.Invoke(viewer, [mouse]))?.CellId ?? 0;
            }).ToList();
        });

        Assert.Equal(cells.Select(c => c.CellId), picked);
    }
}
