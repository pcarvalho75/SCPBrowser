using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Xml.Linq;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Plot
{
    /// <summary>
    /// The exports are drawn from the screen's own visuals: the plot area of the saved PNG equals the plot as rendered
    /// on screen, and the SVG writes the same elements the canvas holds (every drawn point with its colour, every line,
    /// every label, the lasso and the row ring), with the figure's header and legend.
    /// </summary>
    public class SvgExportTests
    {
        private static readonly XNamespace Svg = "http://www.w3.org/2000/svg";

        /// <summary>A Peptide/TIC plot coloured by condition, B unticked (grey), with a lasso, a ringed row and a legend.</summary>
        private static ScatterPlotControl Scene()
        {
            var data = SyntheticProject.Create(20, 10, seed: 251);
            for (int i = 0; i < data.RawFileNames.Count; i++)
                data.BiologicalConditionPerFile[data.RawFileNames[i]] = i < 12 ? "A" : "B";
            var plot = new ScatterPlotControl();
            plot.Measure(new Size(800, 600));
            plot.Arrange(new Rect(0, 0, 800, 600));
            plot.UpdateLayout();
            plot.UpdatePlot(data, new ScatterPlotOptions
            {
                UseLogLog = true, UseBioConditionColoring = true, BioConditionPerFile = data.BiologicalConditionPerFile,
                BioConditionColorMap = new Dictionary<string, Color> { ["A"] = Colors.SteelBlue, ["B"] = Colors.IndianRed },
                CheckedBioConditions = new HashSet<string> { "A" },
            });
            var first = plot.DataPoints.Take(4).ToList();
            plot.SelectByLasso(new List<Point>
            {
                new(first.Min(p => p.XScreen) - 8, first.Min(p => p.YScreen) - 8), new(first.Max(p => p.XScreen) + 8, first.Min(p => p.YScreen) - 8),
                new(first.Max(p => p.XScreen) + 8, first.Max(p => p.YScreen) + 8), new(first.Min(p => p.XScreen) - 8, first.Max(p => p.YScreen) + 8),
            });
            plot.HighlightPoints(new List<string> { data.RawFileNames[2] });
            plot.ExportInfoProvider = () => new PlotExportInfo
            {
                HeaderLines = new[] { "Peptide/TIC  |  20 runs" },
                LegendTitle = "Biological Conditions",
                Legend = new[] { new PlotLegendEntry("A", Colors.SteelBlue, true), new PlotLegendEntry("B", Colors.IndianRed, false) },
            };
            plot.UpdateLayout();
            return plot;
        }

        private static string Hex(Color c) => "#" + c.R.ToString("X2") + c.G.ToString("X2") + c.B.ToString("X2");

        [Fact]
        public void ExportedPng_PlotArea_EqualsAScreenshotOfThePlotArea()
        {
            var same = Sta.Run(() =>
            {
                var saved = CultureInfo.CurrentCulture;
                try
                {
                    CultureInfo.CurrentCulture = new CultureInfo("en-US");
                    var plot = Scene();
                    var canvas = (Canvas)plot.FindName("PlotCanvas");
                    // The plot area as the screen shows it, at the export's resolution.
                    var screen = new RenderTargetBitmap((int)canvas.ActualWidth * 3, (int)canvas.ActualHeight * 3, 288, 288, PixelFormats.Pbgra32);
                    screen.Render(canvas);
                    var figure = (Grid)plot.BuildExportFigure()!;
                    var exported = (BitmapSource)figure.Children.OfType<Image>().Single().Source;
                    static byte[] Pixels(BitmapSource b)
                    {
                        var pixels = new byte[b.PixelWidth * b.PixelHeight * 4];
                        b.CopyPixels(pixels, b.PixelWidth * 4, 0);
                        return pixels;
                    }
                    return exported.PixelWidth == screen.PixelWidth && Pixels(exported).SequenceEqual(Pixels(screen));
                }
                finally
                {
                    CultureInfo.CurrentCulture = saved;
                }
            });

            Assert.True(same);
        }

        [Fact]
        public void Svg_WritesTheElementsOfTheScreen_WithTheHeaderAndLegend()
        {
            var (svgText, drawnFills, lines, labels, figureSize) = Sta.Run(() =>
            {
                var plot = Scene();
                var canvas = (Canvas)plot.FindName("PlotCanvas");
                var screenLabels = canvas.Children.OfType<TextBlock>().Select(t => ExportLabel.GetText(t) ?? t.Text).ToList();
                var figure = plot.BuildExportFigure()!;
                return (plot.BuildExportSvg()!,
                    plot.VisiblePoints.Select(p => Hex(p.FillColor)).OrderBy(h => h).ToList(),
                    canvas.Children.OfType<Line>().Count(l => l.Visibility == Visibility.Visible),
                    screenLabels,
                    new Size(figure.ActualWidth, figure.ActualHeight));
            });

            var svg = XDocument.Parse(svgText).Root!;
            var circles = svg.Descendants(Svg + "circle").ToList();
            var texts = svg.Descendants(Svg + "text").Select(t => t.Value).ToList();

            Assert.Equal(figureSize.Width, double.Parse(svg.Attribute("width")!.Value, CultureInfo.InvariantCulture), 3);
            Assert.Equal(figureSize.Height, double.Parse(svg.Attribute("height")!.Value, CultureInfo.InvariantCulture), 3);
            // One circle per drawn point, in the point's own colour (the grey dots included, as they are drawn).
            Assert.Equal(drawnFills, circles.Select(c => c.Attribute("fill")!.Value).OrderBy(h => h).ToList());
            Assert.Equal(lines, svg.Descendants(Svg + "line").Count());
            Assert.All(labels, label => Assert.Contains(label, texts));
            Assert.Contains("Peptide/TIC  |  20 runs", texts);
            // Kept as written: an SVG viewer would otherwise fold the double spaces.
            Assert.All(svg.Descendants(Svg + "text"), t => Assert.Equal("preserve", t.Attribute(XNamespace.Xml + "space")?.Value));
            Assert.Contains("Biological Conditions", texts);
            Assert.Contains("B (hidden)", texts);
            // The lasso and the ring of the clicked row.
            Assert.Single(svg.Descendants(Svg + "polygon"));
            Assert.Contains(svg.Descendants(Svg + "ellipse"), e => e.Attribute("stroke")?.Value == "#E8590C");
        }

        /// <summary>
        /// The plot is drawn again 100 ms after a resize. A figure made before that is drawn for the width the plot has
        /// then: cut at that width, the plot drawn before lost the right end of its axis.
        /// </summary>
        [Fact]
        public void AFigureMadeRightAfterThePlotGotNarrower_HoldsTheWholeAxis()
        {
            string svgText = Sta.Run(() =>
            {
                var plot = Scene();
                plot.Measure(new Size(700, 600));
                plot.Arrange(new Rect(0, 0, 700, 600));
                plot.UpdateLayout();
                return plot.BuildExportSvg()!;
            });

            var svg = XDocument.Parse(svgText).Root!;
            double width = double.Parse(svg.Descendants(Svg + "clipPath").Single().Element(Svg + "rect")!.Attribute("width")!.Value, CultureInfo.InvariantCulture);
            double axisEnd = svg.Descendants(Svg + "line").Max(l => double.Parse(l.Attribute("x2")!.Value, CultureInfo.InvariantCulture));
            Assert.Equal(700, width);
            Assert.InRange(axisEnd, width - 40, width);
        }

        [Fact]
        public void Svg_OfAViewDrawnAsAFrame_WritesTheFrameAndItsMessage()
        {
            string svgText = Sta.Run(() =>
            {
                var plot = new ScatterPlotControl();
                plot.Measure(new Size(800, 600));
                plot.Arrange(new Rect(0, 0, 800, 600));
                plot.UpdateLayout();
                plot.UpdatePlot(SyntheticProject.Create(10, 10, seed: 252), new ScatterPlotOptions { UseUmapView = true });
                plot.UpdateLayout();
                return plot.BuildExportSvg()!;
            });

            var svg = XDocument.Parse(svgText).Root!;
            Assert.Contains("UMAP needs 15 cells (10 in the embedding)", svg.Descendants(Svg + "text").Select(t => t.Value));
            Assert.Empty(svg.Descendants(Svg + "circle"));
            // The page background and the frame.
            Assert.Equal(2, svg.Descendants(Svg + "rect").Count(r => r.Parent?.Name != Svg + "clipPath"));
        }
    }
}
