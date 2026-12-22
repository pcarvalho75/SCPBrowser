using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SCPBrowser.Controls;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Plot
{
    /// <summary>
    /// The pie under the Explorer's legend shows every class of the selection: one class that is the whole selection
    /// fills the circle, a class too small for a slice of its own size keeps one that can be seen (its tooltip gives the
    /// real count), and the slices leave no gap. Drawn off screen at the size the Explorer gives it.
    /// </summary>
    public class PieChartTests
    {
        private const int Width = 180, Height = 100;
        private const double Radius = 40;

        private static readonly Color Large = Color.FromRgb(31, 119, 180), Small = Color.FromRgb(214, 39, 40);

        private static PieChartControl Pie(Dictionary<string, int> counts, Dictionary<string, Color> colours)
        {
            var chart = new PieChartControl { Width = Width, Height = Height };
            chart.Measure(new Size(Width, Height));
            chart.Arrange(new Rect(0, 0, Width, Height));
            chart.UpdateLayout();
            chart.UpdateDistribution(counts, colours);
            chart.UpdateLayout();
            return chart;
        }

        /// <summary>The colours of the pixels whose centre lies within <paramref name="radius"/> of the pie's centre.</summary>
        private static List<Color> Pixels(PieChartControl pie, string name, double radius = Radius)
        {
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.UriSource = new Uri(Renders.Save(pie, name, Width, Height));
            image.EndInit();
            var bgra = new FormatConvertedBitmap(image, PixelFormats.Bgra32, null, 0);
            var bytes = new byte[Width * Height * 4];
            bgra.CopyPixels(bytes, Width * 4, 0);
            var colours = new List<Color>();
            for (int y = 0; y < Height; y++)
                for (int x = 0; x < Width; x++)
                    if (Math.Pow(x + 0.5 - Width / 2.0, 2) + Math.Pow(y + 0.5 - Height / 2.0, 2) <= radius * radius)
                        colours.Add(Color.FromRgb(bytes[(y * Width + x) * 4 + 2], bytes[(y * Width + x) * 4 + 1], bytes[(y * Width + x) * 4]));
            return colours;
        }

        private static bool Near(Color a, Color b) =>
            Math.Abs(a.R - b.R) + Math.Abs(a.G - b.G) + Math.Abs(a.B - b.B) < 90;

        private static List<string> Tooltips(PieChartControl pie) => ((Canvas)pie.FindName("PieCanvas")).Children
            .OfType<FrameworkElement>().Select(slice => (string)((ToolTip)slice.ToolTip).Content).ToList();

        [Fact]
        public void OneClassFillsTheCircle()
        {
            var (pixels, tips) = Sta.Run(() =>
            {
                var pie = Pie(new() { ["A"] = 95, ["B"] = 0 }, new() { ["A"] = Large, ["B"] = Small });
                return (Pixels(pie, "pie_one_class"), Tooltips(pie));
            });

            Assert.InRange(pixels.Count(p => Near(p, Large)) / (double)pixels.Count, 0.95, 1.0);
            string tip = Assert.Single(tips);
            Assert.StartsWith("A\n95 cells (100", tip);
        }

        [Fact]
        public void AClassOfOneCellInAThousandCanBeSeen_AndItsTooltipGivesTheRealCount()
        {
            var (pixels, tips) = Sta.Run(() =>
            {
                var pie = Pie(new() { ["A"] = 999, ["B"] = 1 }, new() { ["A"] = Large, ["B"] = Small });
                return (Pixels(pie, "pie_small_class"), Tooltips(pie));
            });

            Assert.InRange(pixels.Count(p => Near(p, Small)), 15, 100);
            Assert.InRange(pixels.Count(p => Near(p, Large)) / (double)pixels.Count, 0.93, 1.0);
            string small = Assert.Single(tips, t => t.StartsWith("B\n", StringComparison.Ordinal));
            Assert.StartsWith("B\n1 cells (0", small);
            Assert.Contains("Drawn wider than its share", small);
            Assert.DoesNotContain("Drawn wider", Assert.Single(tips, t => t.StartsWith("A\n", StringComparison.Ordinal)));
        }

        [Fact]
        public void SmallClassesSideBySideEachKeepASlice()
        {
            var colours = new Dictionary<string, Color>
            {
                ["A"] = Large, ["B"] = Small, ["C"] = Color.FromRgb(44, 160, 44), ["D"] = Color.FromRgb(148, 103, 189),
            };
            var pixels = Sta.Run(() => Pixels(Pie(new() { ["A"] = 4997, ["B"] = 1, ["C"] = 1, ["D"] = 1 }, colours), "pie_small_classes"));

            Assert.All(colours, c => Assert.True(pixels.Count(p => Near(p, c.Value)) >= 15, $"class {c.Key} cannot be seen"));
        }

        [Fact]
        public void ManySmallClassesLeaveNoGap()
        {
            // 80 classes of one cell: under half a degree each, together a tenth of the circle.
            var counts = new Dictionary<string, int> { ["A"] = 720 };
            var colours = new Dictionary<string, Color> { ["A"] = Large };
            for (int i = 0; i < 80; i++)
            {
                counts[$"B{i:00}"] = 1;
                colours[$"B{i:00}"] = Small;
            }

            var pixels = Sta.Run(() => Pixels(Pie(counts, colours), "pie_many_small_classes", Radius - 2));

            Assert.InRange(pixels.Count(p => p.R > 240 && p.G > 240 && p.B > 240) / (double)pixels.Count, 0, 0.02);
            // The large class still reads as the large one: small slices never take more than a quarter of the circle.
            Assert.InRange(pixels.Count(p => Near(p, Large)) / (double)pixels.Count, 0.72, 0.91);
        }

        [Fact]
        public void WithoutASmallClassEverySliceIsItsExactShare()
        {
            var sweeps = Sta.Run(() => ((Canvas)Pie(new() { ["A"] = 50, ["B"] = 30, ["C"] = 20 }, new() { ["A"] = Large, ["B"] = Small })
                .FindName("PieCanvas")).Children.OfType<System.Windows.Shapes.Path>().Select(slice =>
                {
                    var figure = ((PathGeometry)slice.Data).Figures[0];
                    Vector from = ((LineSegment)figure.Segments[0]).Point - figure.StartPoint, to = ((ArcSegment)figure.Segments[1]).Point - figure.StartPoint;
                    double degrees = Vector.AngleBetween(from, to);
                    return degrees > 0 ? degrees : degrees + 360;
                }).ToList());

            Assert.Equal(new[] { 180.0, 108.0, 72.0 }, sweeps, (a, b) => Math.Abs(a - b) < 0.001);
        }
    }
}
