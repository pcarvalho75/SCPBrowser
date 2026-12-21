using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SCPBrowser.Controls;
using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Filters;

public sealed class ChartPngExporterTests
{
    [Fact]
    public async Task BothImportHistogramsSaveFromTheirButtonsAndMenus()
    {
        using var folder = TestData.Scratch("import-histogram-save");
        string imports = Directory.CreateDirectory(Path.Combine(folder.Path, "imports")).FullName;
        string source = Path.Combine(imports, "cells.run.orn");
        OrnFixture.Write(source, new OrnFixture.Options { Fragments = true });
        string project = Path.Combine(folder.Path, "project.db");
        await new ProjectDatabaseService(project).CreateProjectAsync("Save histogram", "");
        await new PlateService(project).CreatePlateAsync(new PlateInfo { PlateName = "Plate 1" });
        try
        {
            await Sta.RunAsync(async () =>
            {
                var dialog = new ImportParquetDialog(new ParquetDataService(project), new PlateService(project), folder.Path)
                {
                    ShowMessage = (message, caption, _, _) => throw new InvalidOperationException($"{caption}: {message}"),
                };
                try
                {
                    var peptidePlot = Assert.IsType<ProteinFilterHistogram>(dialog.FindName("PeptideFilterHistogram"));
                    var fragmentPlot = Assert.IsType<ProteinFilterHistogram>(dialog.FindName("FragmentFilterHistogram"));
                    var peptideButton = Assert.IsType<Button>(dialog.FindName("SavePeptideHistogramButton"));
                    var fragmentButton = Assert.IsType<Button>(dialog.FindName("SaveFragmentHistogramButton"));
                    var peptideMenu = Assert.IsType<MenuItem>(Assert.Single(peptidePlot.ContextMenu.Items.Cast<object>()));
                    var fragmentMenu = Assert.IsType<MenuItem>(Assert.Single(fragmentPlot.ContextMenu.Items.Cast<object>()));

                    int requestsWhenEmpty = 0;
                    using (FilePicker.AnswerWith(_ => { requestsWhenEmpty++; return null; }))
                    {
                        Assert.False(peptideButton.IsEnabled);
                        Assert.False(fragmentButton.IsEnabled);
                        Assert.False(peptideMenu.IsEnabled);
                        Assert.False(fragmentMenu.IsEnabled);
                        peptideButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        peptideMenu.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                        fragmentButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        fragmentMenu.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                    }
                    Assert.Equal(0, requestsWhenEmpty);

                    await FilterDialogPreview.PickAsync(dialog, source);
                    Assert.IsType<TabItem>(dialog.FindName("ProteinFiltersTab")).IsSelected = true;
                    var root = (FrameworkElement)dialog.Content;
                    await Renders.SaveAsync(root, "protein-filter-save-peptide-chart", dialog.Width, dialog.Height);
                    SaveAndCheck(peptidePlot, peptideButton, Button.ClickEvent,
                        "cells.run_peptides-per-protein-group.png", Path.Combine(folder.Path, "peptide-button.png"));
                    SaveAndCheck(peptidePlot, peptideMenu, MenuItem.ClickEvent,
                        "cells.run_peptides-per-protein-group.png", Path.Combine(folder.Path, "peptide-menu.png"));
                    var scroll = Assert.IsType<ScrollViewer>(dialog.FindName("ProteinFiltersScroll"));
                    scroll.ScrollToVerticalOffset(Math.Max(0, scroll.ScrollableHeight - 12));
                    await Renders.SaveAsync(root, "protein-filter-save-fragment-chart", dialog.Width, dialog.Height);
                    SaveAndCheck(fragmentPlot, fragmentButton, Button.ClickEvent,
                        "cells.run_fragments-per-identification.png", Path.Combine(folder.Path, "fragment-button.png"));
                    SaveAndCheck(fragmentPlot, fragmentMenu, MenuItem.ClickEvent,
                        "cells.run_fragments-per-identification.png", Path.Combine(folder.Path, "fragment-menu.png"));
                }
                finally
                {
                    dialog.Close();
                }
            });
        }
        finally
        {
            SqlitePools.Release(project);
        }
    }

    private static void SaveAndCheck(FrameworkElement chart, UIElement action, RoutedEvent click,
        string suggested, string saved)
    {
        Assert.True(action.IsEnabled);
        var requests = new List<FilePicker.Request>();
        using var reply = FilePicker.AnswerWith(request =>
        {
            requests.Add(request);
            return saved;
        });
        action.RaiseEvent(new RoutedEventArgs(click));
        var request = Assert.Single(requests);
        Assert.Equal("save", request.Kind);
        Assert.Equal(suggested, request.FileName);
        Assert.Equal(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }, File.ReadAllBytes(saved).Take(8));
        using var stream = File.OpenRead(saved);
        var frame = BitmapFrame.Create(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
        Assert.InRange(frame.DpiX, 299.9, 300.1);
        Assert.InRange(frame.DpiY, 299.9, 300.1);
        Assert.Equal((int)Math.Ceiling((chart.ActualWidth + 32) * 300 / 96), frame.PixelWidth);
        Assert.Equal((int)Math.Ceiling((chart.ActualHeight + 32) * 300 / 96), frame.PixelHeight);
        var bitmap = new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);
        AssertPixel(bitmap, 49, frame.PixelHeight / 2, Colors.White);
        AssertPixel(bitmap, frame.PixelWidth / 2, 49, Colors.White);
        // Both the title band at the top of the chart (50..115 px) and the axis-label band at the bottom must hold
        // drawn ink; without VisualTreeHelper.GetOffset, the Save PNG button above the chart shifts the image down.
        Assert.True(HasNonWhitePixel(bitmap, 50, 50, frame.PixelWidth - 100, 65),
            "Expected the chart title to be drawn inside the top band of the exported chart.");
        Assert.True(HasNonWhitePixel(bitmap, 50, frame.PixelHeight - 115, frame.PixelWidth - 100, 65),
            "Expected axis labels to be drawn inside the bottom band of the exported chart.");
    }

    [Fact]
    public void RenderUsesVisualOffsetSoParentedChartsKeepTheirTopAndBottomBands()
    {
        Sta.Run(() =>
        {
            var stack = new StackPanel();
            stack.Children.Add(new Button { Content = "Save PNG", Height = 30 });
            var chart = new Canvas { Width = 160, Height = 80, Background = Brushes.White, ClipToBounds = true };
            var topBand = new System.Windows.Shapes.Rectangle { Width = 160, Height = 20, Fill = Brushes.Red };
            var bottomBand = new System.Windows.Shapes.Rectangle { Width = 160, Height = 20, Fill = Brushes.SteelBlue };
            Canvas.SetTop(topBand, 0);
            Canvas.SetTop(bottomBand, 60);
            chart.Children.Add(topBand);
            chart.Children.Add(bottomBand);
            stack.Children.Add(chart);
            var size = new Size(160, 110);
            stack.Measure(size);
            stack.Arrange(new Rect(size));
            stack.UpdateLayout();

            var bitmap = new FormatConvertedBitmap(ChartPngExporter.Render(chart), PixelFormats.Bgra32, null, 0);
            AssertPixel(bitmap, 300, 49, Colors.White);
            AssertPixel(bitmap, 300, 60, Colors.Red);
            AssertPixel(bitmap, 300, 175, Colors.White);
            AssertPixel(bitmap, 300, 290, Colors.SteelBlue);
            AssertPixel(bitmap, 300, 301, Colors.White);
        });
    }

    private static bool HasNonWhitePixel(BitmapSource bitmap, int x, int y, int width, int height)
    {
        int stride = width * 4;
        var pixels = new byte[stride * height];
        bitmap.CopyPixels(new Int32Rect(x, y, width, height), pixels, stride, 0);
        for (int i = 0; i < pixels.Length; i += 4)
        {
            if (pixels[i] != 255 || pixels[i + 1] != 255 || pixels[i + 2] != 255)
                return true;
        }
        return false;
    }

    [Fact]
    public void TheIdentificationMenuSavesItsExistingTransparentFigure()
    {
        Sta.Run(() =>
        {
            string saved = Path.Combine(TestData.NewScratchFolder("identifications-save-png"), "chosen.png");
            var panel = new IdentificationsPanel { Grouping = IdentificationGrouping.Plate };
            var plot = Assert.IsType<IdentificationBoxPlot>(panel.FindName("Plot"));
            var menuItem = Assert.Single(plot.ContextMenu.Items.OfType<MenuItem>(), item => Equals(item.Tag, 300));
            var requests = new List<FilePicker.Request>();
            using var answer = FilePicker.AnswerWith(request =>
            {
                requests.Add(request);
                return saved;
            });

            menuItem.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Assert.Empty(requests);

            var runs = Enumerable.Range(1, 3).Select(index => new RawFileInfo
            {
                RawFileId = index, ImportId = 1, PlateId = 1, RawFileName = $"r{index}", BiologicalCondition = "A",
            }).ToList();
            var data = new ProteomicsData();
            foreach (var run in runs)
            {
                data.RawFileNames.Add(run.RawFileName);
                data.ProteinCountPerFile[run.RawFileName] = 1_000 + 100 * run.RawFileId;
            }
            panel.SetData(runs, [new PlateInfo { PlateId = 1, PlateName = "Plate 1" }], data, new HashSet<string>());
            plot.Style = new BoxPlotStyle { Background = PlotBackground.Transparent };
            menuItem.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));

            Assert.EndsWith("_300dpi.png", Assert.Single(requests).FileName);
            using var stream = File.OpenRead(saved);
            var frame = BitmapFrame.Create(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
            Assert.InRange(frame.DpiX, 299.9, 300.1);
            var bitmap = new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);
            var corner = new byte[4];
            bitmap.CopyPixels(new Int32Rect(0, 0, 1, 1), corner, 4, 0);
            Assert.Equal(0, corner[3]);
        });
    }

    [Theory]
    [InlineData("cells.run.orn", "peptides-per-protein-group", "cells.run_peptides-per-protein-group.png")]
    [InlineData("cells.run.orn", "fragments-per-identification", "cells.run_fragments-per-identification.png")]
    public void SavesOnlyChartsWithDataUsingTheInputFolderAndAWhiteMargin(string inputName, string slug, string outputName)
    {
        Sta.Run(() =>
        {
            string folder = TestData.NewScratchFolder("protein-filter-png");
            string expectedName = Path.Combine(folder, outputName);
            string saved = Path.Combine(folder, "chosen.png");
            string suggestion = ChartPngExporter.SuggestedPath(Path.Combine(folder, inputName), slug);
            var chart = new Border { Background = Brushes.SteelBlue };
            var size = new Size(160, 80);
            chart.Measure(size);
            chart.Arrange(new Rect(size));

            var requests = new List<FilePicker.Request>();
            using var answer = FilePicker.AnswerWith(request =>
            {
                requests.Add(request);
                return saved;
            });
            void SaveChart(string path) => ChartPngExporter.Save(ChartPngExporter.Render(chart), path);

            ChartPngExporter.SaveWithDialog(chart, false, suggestion, "Save Chart", SaveChart);
            Assert.Empty(requests);
            Assert.False(File.Exists(saved));

            ChartPngExporter.SaveWithDialog(chart, true, suggestion, "Save Chart", SaveChart);
            var request = Assert.Single(requests);
            Assert.Equal("save", request.Kind);
            Assert.Equal(outputName, request.FileName);
            var dialog = ChartPngExporter.CreateSaveDialog(suggestion, "Save Chart");
            Assert.Equal(folder, dialog.InitialDirectory);
            Assert.Equal(outputName, dialog.FileName);
            Assert.Equal("png", dialog.DefaultExt);
            Assert.True(dialog.AddExtension);
            Assert.Equal(expectedName, suggestion);
            Assert.Equal(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }, File.ReadAllBytes(saved).Take(8));

            using var stream = File.OpenRead(saved);
            var frame = BitmapFrame.Create(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
            Assert.InRange(frame.DpiX, 299.9, 300.1);
            Assert.InRange(frame.DpiY, 299.9, 300.1);
            Assert.Equal(600, frame.PixelWidth);
            Assert.Equal(350, frame.PixelHeight);
            var bitmap = new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);
            AssertPixel(bitmap, 49, 175, Colors.White);
            AssertPixel(bitmap, 300, 49, Colors.White);
            AssertPixel(bitmap, 550, 175, Colors.White);
            AssertPixel(bitmap, 300, 300, Colors.White);
            AssertPixel(bitmap, 51, 175, Colors.SteelBlue);
            AssertPixel(bitmap, 300, 51, Colors.SteelBlue);
            AssertPixel(bitmap, 548, 175, Colors.SteelBlue);
            AssertPixel(bitmap, 300, 298, Colors.SteelBlue);
        });
    }

    private static void AssertPixel(BitmapSource bitmap, int x, int y, Color expected)
    {
        var pixel = new byte[4];
        bitmap.CopyPixels(new Int32Rect(x, y, 1, 1), pixel, 4, 0);
        Assert.Equal(new[] { expected.B, expected.G, expected.R, expected.A }, pixel);
    }
}
