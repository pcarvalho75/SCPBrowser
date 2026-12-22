using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using TransmutationLearning;
using TransmutationLearning.Services;
using Path = System.IO.Path;
using ShapePath = System.Windows.Shapes.Path;

namespace SCPBrowser.Tests.Transmutation;

/// <summary>The charts at any size, the preview of a distillation, the picture of the report and the report of an error.</summary>
public class ReportAndPreviewTests
{
    private static Canvas Sheet(double width, double height)
    {
        var canvas = new Canvas { Width = width, Height = height };
        canvas.Measure(new Size(width, height));
        canvas.Arrange(new Rect(0, 0, width, height));
        return canvas;
    }

    private static List<ProteinStatistics> Markers(int count) => Enumerable.Range(0, count).Select(i => new ProteinStatistics
    {
        ProteinName = "P" + i,
        BestCellType = "T0",
        CellTypeMetrics =
        {
            ["T0"] = new ProteinCellTypeMetrics { CellType = "T0", DetectionRate = 0.8, MedianExpression = 12 },
            ["T1"] = new ProteinCellTypeMetrics { CellType = "T1", DetectionRate = 0, MedianExpression = 0 }
        }
    }).ToList();

    [Theory]
    [InlineData(600, 400)]
    [InlineData(600, 150)]
    [InlineData(60, 40)]
    [InlineData(5, 5)]
    public void EveryChartIsDrawnAtAnySize(double width, double height) => Sta.Run(() =>
    {
        var charts = new ChartRenderer(new ColorService());
        var types = Enumerable.Range(0, 30).Select(i => "Type " + i).ToList();

        charts.DrawDotPlot(Sheet(width, height), Markers(30), new List<string> { "T0", "T1" });
        charts.DrawMarkersPerTypeChart(Sheet(width, height), types.ToDictionary(t => t, _ => Markers(3)));
        charts.DrawHistogram(Sheet(width, height), new List<double> { 0.1, 0.2, 0.2, 0.4 }, 0.2, types.ToHashSet());
        charts.DrawDistributionPieChart(Sheet(width, height), types.ToDictionary(t => t, _ => 4));
        charts.DrawPieChart(Sheet(width, height), types.Select(t => new CellTypeStatistics { CellType = t, RetainedCount = 4 }).ToList());
    });

    [Fact]
    public void ATypeThatNeverDetectsAMarkerHasNoDot() => Sta.Run(() =>
    {
        var canvas = Sheet(300, 300); // too narrow for the legend and its dots
        new ChartRenderer(new ColorService()).DrawDotPlot(canvas, Markers(10), new List<string> { "T0", "T1" });

        Assert.Equal(10, canvas.Children.OfType<Ellipse>().Count());
    });

    [Fact]
    public void TheSlicesOfThePieCloseTheCircleAlsoWithAVerySmallType() => Sta.Run(() =>
    {
        // 5 of 15,005 cells are an eighth of a degree.
        var canvas = Sheet(400, 300);
        new ChartRenderer(new ColorService()).DrawDistributionPieChart(canvas, new() { ["Large"] = 10_000, ["Small"] = 5_000, ["Rare"] = 5 });

        var figures = canvas.Children.OfType<ShapePath>().Select(p => ((PathGeometry)p.Data).Figures.Single()).ToList();
        Assert.Equal(3, figures.Count);
        var starts = figures.Select(f => ((LineSegment)f.Segments[0]).Point).ToList();
        var ends = figures.Select(f => ((ArcSegment)f.Segments[1]).Point).ToList();
        for (int i = 0; i < 3; i++)
            Assert.True((starts[(i + 1) % 3] - ends[i]).Length < 0.001, $"a gap after slice {i}");
        Assert.True((ends[2] - starts[2]).Length > 2, "the rare type cannot be seen");
    });

    [Fact]
    public void AColorDependsOnTheNameAlone()
    {
        var colors = new ColorService();

        // The value is written out: a hash that changes at every start would pass a comparison within one run.
        Assert.Equal(Color.FromRgb(200, 200, 200), colors.GetColor(KnnDistillationService.Unassigned));
        Assert.Equal(new[] { Color.FromRgb(186, 225, 255), Color.FromRgb(186, 209, 255) }, new[] { colors.GetColor("B cell"), colors.GetColor("T cell") });
    }

    private static async Task<TransmutationControl> WindowWithMarkersAsync()
    {
        var dataset = PlantedCells.Create(new[] { 30, 20 }, 200, (p, t) => p < 60 && p % 2 == t ? 1 : 0, (_, _) => 0.8, seed: 3);
        for (int i = 0; i < 50; i += 6)
            dataset.Classifications[i].Labels = dataset.Classifications[i].Labels == "T0" ? "T1" : "T0";
        var window = new TransmutationControl();
        window.ShowDataset(dataset);
        ((Slider)window.FindName("ThresholdSlider")).Value = 0;
        ((ComboBox)window.FindName("ProtectionRankCombo")).SelectedIndex = 0;
        await window.RunFeatureSelectionAsync();
        LogicalButtons.Press(window, "Select Passing");
        return window;
    }

    [Fact]
    public Task ThePreviewCountsWhatTheManualDistillationDoesAndChangesNothing() => Sta.RunAsync(async () =>
    {
        var window = await WindowWithMarkersAsync();
        string Shown(string name) => ((TextBlock)window.FindName(name)).Text;
        string markers = Shown("SelectedMarkersCountText");

        var preview = window.PreviewDistillationAsync();
        Assert.False(preview.IsCompleted, "the preview ran on the window's own thread");
        await preview;

        string counted = Shown("ReclassifiedCountText");
        Assert.NotEqual("0", counted);
        Assert.StartsWith($"Preview on the {markers} selected markers: {counted} cells would be relabelled.", Shown("StatusText"));
        Assert.Null(window.DistilledData);
        Assert.Equal(markers, Shown("SelectedMarkersCountText"));

        await window.DistilManuallyAsync();
        Assert.Equal(counted, window.DistilledData.ReclassifiedCount.ToString());
        Assert.StartsWith($"Distillation finished on the {markers} selected markers.", Shown("StatusText"));
    });

    [Fact]
    public Task TheReportIsSavedAsAPicture() => Sta.RunAsync(async () =>
    {
        var window = await WindowWithMarkersAsync();
        ((Button)window.FindName("ViewPanelReportButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Renders.SaveAsync(window, "transmutation-report-before-saving", 1200, 900);
        string path = Path.Combine(TestData.NewScratchFolder("report"), "report.png");

        using (FilePicker.AnswerWith(_ => path))
            LogicalButtons.Press(window, "Save PNG");

        using var stream = File.OpenRead(path);
        var picture = BitmapFrame.Create(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
        var report = (FrameworkElement)window.FindName("PanelReport");
        Assert.Equal(((int)Math.Ceiling(report.ActualWidth * 2), (int)Math.Ceiling(report.ActualHeight * 2)), (picture.PixelWidth, picture.PixelHeight));
        Assert.True(new FileInfo(path).Length > 20_000, "the picture is nearly empty");
        File.Copy(path, Path.Combine(Renders.Folder, "transmutation-report-saved.png"), overwrite: true);
    });

    [Fact]
    public void AnUnexpectedErrorIsWrittenDownAndReported()
    {
        string folder = Path.Combine(TestData.NewScratchFolder("errors"), "new");
        using var messages = TestMessages.Start();

        TransmutationLearning.App.ReportError(new InvalidOperationException("the first"), folder, closing: false);
        TransmutationLearning.App.ReportError(new InvalidOperationException("the second"), folder, closing: true);

        string log = File.ReadAllText(Path.Combine(folder, "transmutation-errors.log"));
        Assert.Contains("the first", log);
        Assert.Contains("the second", log);
        Assert.Equal(2, messages.Count);
        Assert.Contains("InvalidOperationException: the first", messages[0].Text);
        Assert.Contains(Path.Combine(folder, "transmutation-errors.log"), messages[0].Text);
        Assert.Contains("has to close", messages[1].Text);
    }

    [Fact]
    public void ATypeWithACommaInItsNameIsOneTypeInTheFile()
    {
        var dataset = PlantedCells.TwoTypes();
        foreach (var cell in dataset.Classifications)
            cell.Labels = cell.Labels == "T0" ? "T cell, CD4" : "B cell";
        dataset.CellTypes = new List<string> { "B cell", "T cell, CD4" };
        var service = new FeatureSelectionService();
        var result = service.ComputeProteinStatistics(dataset.Filter(0, dataset.CellTypes), dataset, new FeatureSelectionCriteria());
        service.SelectPassing(result, dataset.ProteinMatrix);

        Assert.Contains("##CellTypes:B cell\tT cell, CD4", ProteomicsReferenceExporter.Format(new ProteomicsReferenceExporter().BuildReference(result)));
    }
}
