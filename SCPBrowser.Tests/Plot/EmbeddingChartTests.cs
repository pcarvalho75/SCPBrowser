using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Line = System.Windows.Shapes.Line;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Plot
{
    /// <summary>
    /// The PCA and UMAP views share one chart layout and axis renderer: margins, the range padded by a tenth on each side,
    /// the two axes, their labels and the points placed through one transform. The pictures are pinned element by element
    /// (every axis line, every label with its position, rotation and exported text, every point's screen position), so
    /// the layout cannot drift between the two views or from what the views drew before.
    /// </summary>
    [Collection(UmapCollection.Name)]
    public class EmbeddingChartTests
    {
        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        private static string N(double v) => v.ToString("R", Inv);

        /// <summary>Every element on the plot canvas in drawing order, and every point's screen position.</summary>
        private static string Dump(ScatterPlotControl plot)
        {
            var canvas = (Canvas)plot.FindName("PlotCanvas");
            var sb = new StringBuilder();
            sb.Append("canvas ").Append(N(canvas.ActualWidth)).Append('x').AppendLine(N(canvas.ActualHeight));
            foreach (UIElement child in canvas.Children)
            {
                switch (child)
                {
                    case Line l:
                        sb.AppendLine($"Line {N(l.X1)},{N(l.Y1)} {N(l.X2)},{N(l.Y2)} {l.Stroke} {N(l.StrokeThickness)} {l.Visibility}");
                        break;
                    case TextBlock t:
                        string rotation = t.RenderTransform is RotateTransform r ? N(r.Angle) : t.RenderTransform?.GetType().Name ?? "none";
                        sb.AppendLine($"Text '{t.Text}' at {N(Canvas.GetLeft(t))},{N(Canvas.GetTop(t))} size {N(t.FontSize)} {t.FontWeight} {t.Foreground} " +
                                      $"rotate {rotation} export '{ExportLabel.GetText(t)}' anchor {t.GetValue(ExportLabel.AnchorProperty)} {t.Visibility}");
                        break;
                    default:
                        sb.AppendLine($"{child.GetType().Name} {child.Visibility}");
                        break;
                }
            }
            foreach (var p in plot.DataPoints)
                sb.AppendLine($"Point {p.RunName} {N(p.XScreen)},{N(p.YScreen)}");
            return sb.ToString();
        }

        private static string Sha(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

        /// <summary>20 cells by 40 proteins, half condition A and half B, drawn in the given view on an 800 by 600 plot.</summary>
        private static string Picture(bool umap, ProteomicsData? data = null)
        {
            data ??= SyntheticProject.Create(20, 40, seed: 11);
            for (int i = 0; i < data.RawFileNames.Count; i++)
                data.BiologicalConditionPerFile[data.RawFileNames[i]] = i < data.RawFileNames.Count / 2 ? "A" : "B";
            var options = new ScatterPlotOptions
            {
                UsePcaView = !umap,
                UseUmapView = umap,
                UseBioConditionColoring = true,
                BioConditionPerFile = data.BiologicalConditionPerFile,
                CheckedBioConditions = new HashSet<string> { "A", "B" },
            };
            var plot = Sta.Run(() =>
            {
                var p = new ScatterPlotControl();
                p.Measure(new Size(800, 600));
                p.Arrange(new Rect(0, 0, 800, 600));
                p.UpdateLayout();
                return p;
            });
            PlotDrawing.Draw(plot, data, options);
            return Sta.Run(() =>
            {
                plot.UpdateLayout();
                return Dump(plot);
            });
        }

        [Fact]
        public void ThePcaPicture_IsTheOneTheViewAlwaysDrew()
        {
            string dump = Picture(umap: false);
            Assert.True(Sha(dump) == PcaDumpHash, "The PCA picture changed:" + Environment.NewLine + dump);
        }

        [Fact]
        public void TheUmapPicture_IsTheOneTheViewAlwaysDrew()
        {
            string dump = Picture(umap: true);
            Assert.True(Sha(dump) == UmapDumpHash, "The UMAP picture changed:" + Environment.NewLine + dump);
        }

        /// <summary>
        /// Where the two former copies differed: the UMAP chart took a range under 0.001 as 1, the PCA chart did not, so a
        /// flat second component (rounding noise) was spread over the whole height or placed at no position at all. The
        /// shared chart keeps the guard: such points lie on one line across the middle.
        /// </summary>
        [Fact]
        public void APcaWhoseSecondComponentIsFlat_IsDrawnOnALineAcrossTheMiddle()
        {
            // Every cell varies along one protein profile only, so PC2 holds nothing but rounding noise.
            var data = SyntheticProject.Create(20, 40, seed: 11);
            var rng = new Random(5);
            var weights = Enumerable.Range(0, 40).Select(_ => rng.NextDouble()).ToArray();
            for (int p = 0; p < 40; p++)
                for (int c = 0; c < 20; c++)
                    data.ProteinQuantMatrix[$"P{p:D3}"][data.RawFileNames[c]] = Math.Exp(10 + c * 0.1 * weights[p]);

            string dump = Picture(umap: false, data);

            var points = dump.Split('\n').Where(l => l.StartsWith("Point ", StringComparison.Ordinal))
                .Select(l => l.TrimEnd('\r').Split(' ')[2].Split(','))
                .Select(xy => (X: double.Parse(xy[0], Inv), Y: double.Parse(xy[1], Inv))).ToList();
            Assert.Equal(20, points.Count);
            Assert.True(points.Max(p => p.X) - points.Min(p => p.X) > 100, "PC1 should spread the cells");
            Assert.All(points, p => Assert.InRange(p.Y, 284, 286));
        }

        private const string PcaDumpHash = "B9403F03D456FAE5A9D846193E12BB0F0DE5D81C5263CF577CBEE63BA9555653";
        private const string UmapDumpHash = "F430DA0E97C29493E1E6386C7CC17A0FC6FB7846C5A4ECA35E5C7C531EBDB614";
    }
}
