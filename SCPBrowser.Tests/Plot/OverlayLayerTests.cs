using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Plot
{
    /// <summary>
    /// The hover ring and the lasso are drawn on an overlay above the points: hovering a point changes no other point,
    /// a hidden grey dot cannot be hit (so it shows no tooltip and takes no click), and the point under the mouse is
    /// found through a grid that answers as a scan of every point does.
    /// </summary>
    public class OverlayLayerTests
    {
        private static ScatterPlotControl LaidOutPlot()
        {
            var plot = new ScatterPlotControl();
            plot.Measure(new Size(800, 600));
            plot.Arrange(new Rect(0, 0, 800, 600));
            plot.UpdateLayout();
            return plot;
        }

        private static byte[] Pixels(Canvas canvas, out int width)
        {
            width = (int)canvas.ActualWidth;
            var bitmap = new RenderTargetBitmap(width, (int)canvas.ActualHeight, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(canvas);
            var pixels = new byte[width * (int)canvas.ActualHeight * 4];
            bitmap.CopyPixels(pixels, width * 4, 0);
            return pixels;
        }

        private static void Hover(ScatterPlotControl plot, DataPoint point) =>
            typeof(ScatterPlotControl).GetMethod("ShowHoverEffectAndTooltip", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(plot, new object[] { point, new Point(point.XScreen, point.YScreen) });

        [Fact]
        public void Hover_LeavesEveryOtherPointAsItWas_AndRingsTheHoveredOne()
        {
            var data = SyntheticProject.Create(20, 10, seed: 221);
            var (diameters, changedOutside, changedAround) = Sta.Run(() =>
            {
                var plot = LaidOutPlot();
                plot.UpdatePlot(data, new ScatterPlotOptions { UseLogLog = true });
                plot.UpdateLayout();
                var canvas = (Canvas)plot.FindName("PlotCanvas");
                var before = Pixels(canvas, out int width);

                var hovered = plot.DataPoints[7];
                Hover(plot, hovered);
                plot.UpdateLayout();
                var after = Pixels(canvas, out _);

                int outside = 0, around = 0;
                for (int i = 0; i < before.Length; i += 4)
                {
                    if (before[i] == after[i] && before[i + 1] == after[i + 1] && before[i + 2] == after[i + 2] && before[i + 3] == after[i + 3])
                        continue;
                    int x = (i / 4) % width, y = (i / 4) / width;
                    if (Math.Abs(x - hovered.XScreen) <= 10 && Math.Abs(y - hovered.YScreen) <= 10)
                        around++;
                    else
                        outside++;
                }
                return (plot.DataPoints.Select(p => p.Diameter).ToList(), outside, around);
            });

            Assert.All(diameters, d => Assert.Equal(10, d));
            Assert.Equal(0, changedOutside);
            Assert.True(changedAround > 0, "the ring is drawn around the hovered point");
        }

        [Fact]
        public void HiddenGreyDot_CannotBeHit_WhileAShownOneCan()
        {
            // Two populations far apart on the Peptide axis, so no point of one is within reach of the other.
            var data = SyntheticProject.Create(20, 10, seed: 222);
            for (int i = 0; i < data.RawFileNames.Count; i++)
            {
                string run = data.RawFileNames[i];
                data.BiologicalConditionPerFile[run] = i < 10 ? "A" : "B";
                data.PeptideCountPerFile[run] = i < 10 ? 1000 + 100 * i : 50000 + 1000 * i;
            }
            var options = new ScatterPlotOptions
            {
                UseLogLog = false, UseBioConditionColoring = true, BioConditionPerFile = data.BiologicalConditionPerFile,
                BioConditionColorMap = new Dictionary<string, Color> { ["A"] = Colors.SteelBlue, ["B"] = Colors.IndianRed },
                CheckedBioConditions = new HashSet<string> { "A" },
            };

            var (shownHit, hiddenHit, visibleHit) = Sta.Run(() =>
            {
                var plot = LaidOutPlot();
                plot.UpdatePlot(data, options);
                var grey = plot.DataPoints.First(p => p.BiologicalCondition == "B");
                var ticked = plot.DataPoints.First(p => p.BiologicalCondition == "A");
                var position = new Point(grey.XScreen, grey.YScreen);
                var whileShown = plot.PointAt(position);
                plot.SetHideUnselected(true);
                return (whileShown?.RunName, plot.PointAt(position)?.RunName, plot.PointAt(new Point(ticked.XScreen, ticked.YScreen))?.RunName);
            });

            Assert.NotNull(shownHit);
            Assert.Null(hiddenHit);
            Assert.NotNull(visibleHit);
        }

        [Fact]
        public void PointAt_AnswersAsAScanOfEveryPointDoes()
        {
            var data = SyntheticProject.Create(2000, 5, seed: 223);
            for (int i = 0; i < data.RawFileNames.Count; i++)
                data.BiologicalConditionPerFile[data.RawFileNames[i]] = i % 3 == 0 ? "B" : "A";
            var options = new ScatterPlotOptions
            {
                UseLogLog = true, UseBioConditionColoring = true, BioConditionPerFile = data.BiologicalConditionPerFile,
                BioConditionColorMap = new Dictionary<string, Color> { ["A"] = Colors.SteelBlue, ["B"] = Colors.IndianRed },
                CheckedBioConditions = new HashSet<string> { "A" },
            };

            var mismatches = Sta.Run(() =>
            {
                var plot = LaidOutPlot();
                plot.UpdatePlot(data, options);
                plot.SetHideUnselected(true);
                var points = plot.DataPoints;

                // The rule in full: the nearest point that is not hidden within 12 px, inclusive, the earlier on a tie.
                DataPoint? Scan(Point at)
                {
                    DataPoint? best = null;
                    double bestDistance = 12 * 12;
                    foreach (var p in points)
                    {
                        if (p.IsHidden) continue;
                        double dx = p.XScreen - at.X, dy = p.YScreen - at.Y, d = dx * dx + dy * dy;
                        if (d < bestDistance || (best == null && d == bestDistance)) { bestDistance = d; best = p; }
                    }
                    return best;
                }

                var rng = new Random(5);
                var probes = Enumerable.Range(0, 2000).Select(_ => new Point(rng.NextDouble() * 800, rng.NextDouble() * 600))
                    .Concat(points.Take(200).Select(p => new Point(p.XScreen, p.YScreen)))
                    .Concat(points.Take(200).Select(p => new Point(p.XScreen + 12, p.YScreen)));
                return probes.Count(at => !ReferenceEquals(plot.PointAt(at), Scan(at)));
            });

            Assert.Equal(0, mismatches);
        }

        [Fact]
        public void LassoAndHoverRing_AreOnTheOverlay_AboveThePoints()
        {
            var data = SyntheticProject.Create(20, 10, seed: 224);
            var (overlayOnTop, holdsLasso, holdsRing, pointsBelow) = Sta.Run(() =>
            {
                var plot = LaidOutPlot();
                plot.UpdatePlot(data, new ScatterPlotOptions { UseLogLog = true });
                var canvas = (Canvas)plot.FindName("PlotCanvas");
                var overlay = canvas.Children.OfType<Canvas>().Single();
                int top = canvas.Children.Cast<UIElement>().Max(Panel.GetZIndex);
                var layer = canvas.Children.OfType<PointLayer>().Single();
                return (Panel.GetZIndex(overlay) == top && canvas.Children.Cast<UIElement>().Count(c => Panel.GetZIndex(c) == top) == 1,
                    overlay.Children.OfType<Polygon>().Any() && overlay.Children.OfType<Polyline>().Any(),
                    overlay.Children.OfType<Ellipse>().Count() == 2,
                    Panel.GetZIndex(layer) < top);
            });

            Assert.True(overlayOnTop);
            Assert.True(holdsLasso);
            Assert.True(holdsRing); // the lasso's start marker and the hover ring
            Assert.True(pointsBelow);
        }
    }
}
