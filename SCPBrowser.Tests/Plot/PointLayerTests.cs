using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Plot
{
    /// <summary>
    /// The points of the Explorer plot are one drawing, not one element each: the canvas holds the same elements
    /// whatever the number of points, the brushes are frozen and made once per colour, and every point looks as the
    /// outlined shape it replaces did (opaque, faded, faded with another inside colour, other diameters).
    /// </summary>
    public class PointLayerTests
    {
        private static ScatterPlotControl LaidOutPlot()
        {
            var plot = new ScatterPlotControl();
            plot.Measure(new Size(800, 600));
            plot.Arrange(new Rect(0, 0, 800, 600));
            plot.UpdateLayout();
            return plot;
        }

        /// <summary>Every point disc drawn on the canvas (a 10-pixel point: radius 4.5), with the element that draws it.</summary>
        private static List<(UIElement Owner, GeometryDrawing Disc)> PointDiscs(Canvas canvas)
        {
            var found = new List<(UIElement, GeometryDrawing)>();
            void Walk(Drawing drawing, UIElement owner)
            {
                if (drawing is DrawingGroup group)
                    foreach (var child in group.Children)
                        Walk(child, owner);
                else if (drawing is GeometryDrawing { Geometry: EllipseGeometry e } disc && Math.Abs(e.RadiusX - 4.5) < 1e-9)
                    found.Add((owner, disc));
            }
            foreach (UIElement child in canvas.Children)
                if (child.Visibility == Visibility.Visible && VisualTreeHelper.GetDrawing(child) is { } drawing)
                    Walk(drawing, child);
            return found;
        }

        [Fact]
        public void Points_AreOneElement_WhateverTheirNumber()
        {
            var counts = new List<(int Points, int Discs, int Owners, int Children)>();
            foreach (int cells in new[] { 20, 200 })
            {
                var data = SyntheticProject.Create(cells, 10, seed: 211);
                counts.Add(Sta.Run(() =>
                {
                    var plot = LaidOutPlot();
                    plot.UpdatePlot(data, new ScatterPlotOptions { UseLogLog = true });
                    plot.UpdateLayout();
                    var canvas = (Canvas)plot.FindName("PlotCanvas");
                    var discs = PointDiscs(canvas);
                    return (plot.DataPoints.Count, discs.Count, discs.Select(d => d.Owner).Distinct().Count(), canvas.Children.Count);
                }));
            }

            Assert.Equal((20, 20, 1), (counts[0].Points, counts[0].Discs, counts[0].Owners));
            Assert.Equal((200, 200, 1), (counts[1].Points, counts[1].Discs, counts[1].Owners));
            // Axes, grid and labels do not depend on the number of points, and neither does anything else now.
            Assert.Equal(counts[0].Children, counts[1].Children);
        }

        [Fact]
        public void PeptideTicPoints_LeaveOutARunWhoseTicIsNotANumber_AsOneWithNoTic()
        {
            var data = SyntheticProject.Create(12, 5, seed: 214);
            string nan = data.RawFileNames[3], zero = data.RawFileNames[7];
            data.TotalIonCurrentPerFile[nan] = double.NaN;
            data.TotalIonCurrentPerFile[zero] = 0;

            var runs = Sta.Run(() =>
            {
                var plot = LaidOutPlot();
                plot.UpdatePlot(data, new ScatterPlotOptions { UseLogLog = true });
                return plot.DataPoints.Select(p => p.RunName).ToList();
            });

            // Neither a TIC of zero or less nor one that is not a number has a place on the axes (the header says how
            // many runs the second kind leaves out).
            Assert.DoesNotContain(nan, runs);
            Assert.DoesNotContain(zero, runs);
            Assert.Equal(10, runs.Count);
        }

        [Fact]
        public void PointBrushes_AreFrozen_AndOnePerColour()
        {
            var data = SyntheticProject.Create(60, 10, seed: 212);
            var conditions = new Dictionary<string, string>();
            for (int i = 0; i < data.RawFileNames.Count; i++)
                conditions[data.RawFileNames[i]] = (i % 3) switch { 0 => "A", 1 => "B", _ => "C" };
            var colours = new Dictionary<string, Color> { ["A"] = Colors.SteelBlue, ["B"] = Colors.IndianRed, ["C"] = Colors.SeaGreen };

            var (discs, frozen, brushes, pens) = Sta.Run(() =>
            {
                var plot = LaidOutPlot();
                plot.UpdatePlot(data, new ScatterPlotOptions
                {
                    UseLogLog = true, UseBioConditionColoring = true, BioConditionPerFile = conditions, BioConditionColorMap = colours,
                });
                plot.UpdateLayout();
                var found = PointDiscs((Canvas)plot.FindName("PlotCanvas")).Select(d => d.Disc).ToList();
                return (found.Count,
                    found.All(d => d.Brush.IsFrozen && d.Pen.IsFrozen),
                    found.Select(d => d.Brush).Distinct(ReferenceEqualityComparer.Instance).Count(),
                    found.Select(d => d.Pen).Distinct(ReferenceEqualityComparer.Instance).Count());
            });

            Assert.Equal(60, discs);
            Assert.True(frozen);
            Assert.Equal(3, brushes);
            Assert.Equal(1, pens);
        }

        [Fact]
        public void VisiblePoints_AreWhatTheLayerDraws_GreyWhileShown_NoneForAFrame()
        {
            var data = SyntheticProject.Create(20, 10, seed: 213);
            for (int i = 0; i < data.RawFileNames.Count; i++)
                data.BiologicalConditionPerFile[data.RawFileNames[i]] = i < 12 ? "A" : "B";
            var options = new ScatterPlotOptions
            {
                UseLogLog = true, UseBioConditionColoring = true, BioConditionPerFile = data.BiologicalConditionPerFile,
                BioConditionColorMap = new Dictionary<string, Color> { ["A"] = Colors.SteelBlue, ["B"] = Colors.IndianRed },
                CheckedBioConditions = new HashSet<string> { "A" },
            };

            var (greyShown, greyHidden, hiddenConditions, frame) = Sta.Run(() =>
            {
                var plot = LaidOutPlot();
                plot.UpdatePlot(data, options);
                int shown = plot.VisiblePoints.Count;
                plot.SetHideUnselected(true);
                var visible = plot.VisiblePoints;
                var conditions = visible.Select(p => p.BiologicalCondition).Distinct().ToList();
                // A UMAP of 10 cells cannot be computed: the view is a frame that says why, with no point on it.
                var small = LaidOutPlot();
                small.UpdatePlot(SyntheticProject.Create(10, 10), new ScatterPlotOptions { UseUmapView = true });
                return (shown, visible.Count, conditions, small.VisiblePoints.Count);
            });

            Assert.Equal(20, greyShown);
            Assert.Equal(12, greyHidden);
            Assert.Equal(new[] { "A" }, hiddenConditions);
            Assert.Equal(0, frame);
        }

        public static IEnumerable<object[]> PointStates() => new[]
        {
            // Inside, outline, opacity, diameter: an included point, a grey dot, a grey dot with a module colour inside,
            // other diameters.
            new object[] { Color.FromRgb(70, 130, 180), Color.FromRgb(50, 50, 50), 1.0, 10.0 },
            new object[] { Color.FromRgb(210, 210, 210), Color.FromRgb(210, 210, 210), 0.5, 10.0 },
            new object[] { Color.FromRgb(68, 1, 84), Color.FromRgb(210, 210, 210), 0.5, 10.0 },
            new object[] { Color.FromRgb(205, 92, 92), Color.FromRgb(50, 50, 50), 1.0, 8.0 },
            new object[] { Color.FromRgb(205, 92, 92), Color.FromRgb(50, 50, 50), 1.0, 10.4 },
            new object[] { Color.FromRgb(210, 210, 210), Color.FromRgb(210, 210, 210), 0.5, 10.4 },
        };

        [Theory]
        [MemberData(nameof(PointStates))]
        public void APoint_LooksAsTheOutlinedShapeDid(Color fill, Color stroke, double opacity, double diameter)
        {
            const double x = 20.3, y = 17.6;
            static byte[] Pixels(UIElement content)
            {
                var canvas = new Canvas { Width = 40, Height = 40, Background = Brushes.White };
                canvas.Children.Add(content);
                canvas.Measure(new Size(40, 40));
                canvas.Arrange(new Rect(0, 0, 40, 40));
                canvas.UpdateLayout();
                var bitmap = new RenderTargetBitmap(40, 40, 96, 96, PixelFormats.Pbgra32);
                bitmap.Render(canvas);
                var pixels = new byte[40 * 40 * 4];
                bitmap.CopyPixels(pixels, 40 * 4, 0);
                return pixels;
            }

            var (shape, layer) = Sta.Run(() =>
            {
                var ellipse = new Ellipse
                {
                    Width = diameter, Height = diameter, StrokeThickness = 1, Opacity = opacity,
                    Fill = new SolidColorBrush(fill), Stroke = new SolidColorBrush(stroke),
                };
                Canvas.SetLeft(ellipse, x - diameter / 2);
                Canvas.SetTop(ellipse, y - diameter / 2);

                var points = new PointLayer { Width = 40, Height = 40 };
                points.Show(new[]
                {
                    new DataPoint { XScreen = x, YScreen = y, FillColor = fill, StrokeColor = stroke, Opacity = opacity, Diameter = diameter },
                });
                return (Pixels(ellipse), Pixels(points));
            });

            int worst = shape.Zip(layer, (a, b) => Math.Abs(a - b)).Max();
            Assert.True(worst <= 4, $"largest channel difference {worst}");
            Assert.Contains(layer, b => b < 250); // the point is drawn at all
        }
    }
}
