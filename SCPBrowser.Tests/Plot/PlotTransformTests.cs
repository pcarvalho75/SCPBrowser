using System.Windows;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Plot
{
    /// <summary>
    /// Each view converts between data and screen through one transform whose inverse undoes it exactly, log-log
    /// included, so a lasso outline drawn on a view is redrawn around the same cells after a resize.
    /// </summary>
    [Collection(UmapCollection.Name)]
    public class PlotTransformTests
    {
        private static readonly (double X, double Y)[] Samples =
            { (1, 1), (37, 4.2e5), (812, 3.3e8), (5000, 1e9), (12000, 7.7e10) };

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void PeptideTicRenderer_ScreenToDataOfDataToScreen_ReturnsThePoint(bool logLog)
        {
            var renderer = new PlotRenderer();
            renderer.CalculateAxisRanges(new List<int> { 1, 12000 }, new List<double> { 1, 7.7e10 }, logLog);

            foreach (var (x, y) in Samples)
            {
                Point screen = renderer.DataToScreen(x, y, 900, 600);
                Point back = renderer.ScreenToData(screen, 900, 600);
                Assert.Equal(x, back.X, x * 1e-9);
                Assert.Equal(y, back.Y, y * 1e-9);
            }
        }

        [Fact]
        public void EmbeddingTransform_WithInsetAndOwnMargins_RoundTrips()
        {
            var t = new PlotTransform(-3.5, 7.25, -12, 4, logScale: false, 60, 20, 20, 50, inset: 6, 800, 520);
            foreach (var (x, y) in new[] { (-3.5, -12.0), (0.0, 0.0), (7.25, 4.0), (2.2, -1.7) })
            {
                Point back = t.ScreenToData(t.DataToScreen(x, y));
                Assert.Equal(x, back.X, 1e-9);
                Assert.Equal(y, back.Y, 1e-9);
            }
            // The plot rectangle is the view's own: 60 px on the left here, not the Peptide/TIC view's 80.
            Assert.True(t.IsInPlotArea(new Point(65, 300)));
            Assert.False(t.IsInPlotArea(new Point(55, 300)));
            Assert.False(t.IsInPlotArea(new Point(790, 300)));
        }

        private static void Layout(ScatterPlotControl plot, double w, double h)
        {
            plot.Measure(new Size(w, h));
            plot.Arrange(new Rect(0, 0, w, h));
            plot.UpdateLayout();
        }

        /// <summary>Ray-casting point in polygon, independent of the code under test.</summary>
        private static bool Inside(Point p, IReadOnlyList<Point> polygon)
        {
            bool inside = false;
            for (int i = 0, j = polygon.Count - 1; i < polygon.Count; j = i++)
            {
                if ((polygon[i].Y > p.Y) != (polygon[j].Y > p.Y) &&
                    p.X < (polygon[j].X - polygon[i].X) * (p.Y - polygon[i].Y) / (polygon[j].Y - polygon[i].Y) + polygon[i].X)
                    inside = !inside;
            }
            return inside;
        }

        /// <summary>
        /// Lassoes a few cells, resizes, and returns for every cell whether it lies inside the redrawn outline and
        /// whether the lasso selected it.
        /// </summary>
        private static List<(bool InOutline, bool Lassoed)> LassoThenResize(ScatterPlotOptions options)
        {
            int redrawsBefore = 0;
            var plot = Sta.Run(() =>
            {
                var p = new ScatterPlotControl();
                Layout(p, 800, 600);
                return p;
            });
            PlotDrawing.Draw(plot, SyntheticProject.Create(20, 40, seed: 71), options);
            Sta.Run(() =>
            {
                var p = plot;

                // A small box around the cell nearest the middle of the screen, padded to catch its neighbours.
                var points = p.DataPoints;
                double cx = points.Average(d => d.XScreen), cy = points.Average(d => d.YScreen);
                var centre = points.OrderBy(d => (d.XScreen - cx) * (d.XScreen - cx) + (d.YScreen - cy) * (d.YScreen - cy)).First();
                double r = 40;
                p.SelectByLasso(new List<Point>
                {
                    new(centre.XScreen - r, centre.YScreen - r), new(centre.XScreen + r, centre.YScreen - r),
                    new(centre.XScreen + r, centre.YScreen + r), new(centre.XScreen - r, centre.YScreen + r),
                });
                redrawsBefore = p.RedrawCount;
                Layout(p, 1100, 750);
            });
            Eventually.Until(() => plot.RedrawCount > redrawsBefore, "the redraw after the resize");

            return Sta.Run(() =>
            {
                var outline = plot.LassoOutline.ToList();
                var names = plot.LassoRunNames ?? Array.Empty<string>();
                return plot.DataPoints
                    .Select(d => (Inside(new Point(d.XScreen, d.YScreen), outline), names.Contains(d.RunName)))
                    .ToList();
            });
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void PeptideTicLasso_SurvivesAResize(bool logLog)
        {
            var cells = LassoThenResize(new ScatterPlotOptions { UseLogLog = logLog });

            Assert.Contains(cells, c => c.Lassoed);
            Assert.All(cells, c => Assert.Equal(c.Lassoed, c.InOutline));
        }

        [Fact]
        public void UmapLasso_SurvivesAResize()
        {
            var cells = LassoThenResize(new ScatterPlotOptions { UseUmapView = true });

            Assert.Contains(cells, c => c.Lassoed);
            Assert.All(cells, c => Assert.Equal(c.Lassoed, c.InOutline));
        }

        [Theory]
        [InlineData("contaminant")]
        [InlineData("celltype")]
        [InlineData("condition")]
        [InlineData("plate")]
        public void PeptideTicDraw_PlacesEveryPointThroughOneTransform(string colourMode)
        {
            int built = Sta.Run(() =>
            {
                var data = SyntheticProject.Create(30, 20, seed: 171);
                var runs = data.RawFileNames;
                var options = new ScatterPlotOptions { UseLogLog = true };
                switch (colourMode)
                {
                    case "celltype":
                        options.UseCellTypeColoring = true;
                        options.CellTypePredictions = runs.ToDictionary(r => r, r => new CellTypePredictionResult { TopCellType = "T" });
                        options.CellTypeColorMap = new Dictionary<string, System.Windows.Media.Color> { ["T"] = System.Windows.Media.Colors.SteelBlue };
                        break;
                    case "condition":
                        options.UseBioConditionColoring = true;
                        options.BioConditionPerFile = runs.ToDictionary(r => r, r => "A");
                        options.BioConditionColorMap = new Dictionary<string, System.Windows.Media.Color> { ["A"] = System.Windows.Media.Colors.SteelBlue };
                        break;
                    case "plate":
                        options.UsePlateColoring = true;
                        options.PlatePerFile = runs.ToDictionary(r => r, r => "Plate 1");
                        options.PlateColorMap = new Dictionary<string, System.Windows.Media.Color> { ["Plate 1"] = System.Windows.Media.Colors.SteelBlue };
                        break;
                }
                var plot = new ScatterPlotControl();
                Layout(plot, 800, 600);
                int before = PlotTransform.CreatedOnThisThread;
                plot.UpdatePlot(data, options);
                Assert.Equal(30, plot.DataPoints.Count);
                return PlotTransform.CreatedOnThisThread - before;
            });

            Assert.Equal(1, built);
        }

        [Fact]
        public void LogLogLassoVertexOutsideThePlot_StaysWhereItWasDrawn()
        {
            var (drawn, redrawn) = Sta.Run(() =>
            {
                // One run with a single peptide puts the log axis minimum at 1 (0 in log units), so a vertex dragged
                // left of the plot lies below 1.
                var data = SyntheticProject.Create(20, 40, seed: 172);
                data.PeptideCountPerFile[data.RawFileNames[0]] = 1;
                var options = new ScatterPlotOptions { UseLogLog = true };
                var plot = new ScatterPlotControl();
                Layout(plot, 800, 600);
                plot.UpdatePlot(data, options);

                var centre = plot.DataPoints.OrderBy(p => p.XScreen).ElementAt(10);
                var polygon = new List<Point>
                {
                    new(10, centre.YScreen - 60),                 // left of the plot rectangle, captured mouse
                    new(centre.XScreen + 40, centre.YScreen - 60),
                    new(centre.XScreen + 40, centre.YScreen + 60),
                    new(10, centre.YScreen + 60),
                };
                plot.SelectByLasso(polygon);
                // Any redraw puts the outline back from the stored coordinates.
                plot.UpdatePlot(data, options);
                return (polygon, plot.LassoOutline.ToList());
            });

            Assert.Equal(drawn.Count, redrawn.Count);
            for (int i = 0; i < drawn.Count; i++)
            {
                Assert.Equal(drawn[i].X, redrawn[i].X, 1e-6);
                Assert.Equal(drawn[i].Y, redrawn[i].Y, 1e-6);
            }
        }

        [Fact]
        public void AxisUnits_RoundTripEverywhere_InsideOrOutsideThePlot()
        {
            var t = new PlotTransform(0, 4.1, 2, 9.3, logScale: true, 80, 20, 20, 60, inset: 0, 800, 600);
            foreach (var screen in new[] { new Point(-30, 700), new Point(10, 15), new Point(400, 300), new Point(795, 590) })
            {
                Point back = t.AxisToScreen(t.ScreenToAxis(screen));
                Assert.Equal(screen.X, back.X, 1e-9);
                Assert.Equal(screen.Y, back.Y, 1e-9);
            }
        }
    }
}
