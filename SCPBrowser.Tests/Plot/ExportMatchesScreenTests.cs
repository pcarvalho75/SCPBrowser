using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SCPBrowser.Controls;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Plot
{
    /// <summary>
    /// Exports match the screen: the saved image of the Explorer carries the header facts (cells in the embedding) and
    /// the legend, and the copied rows of the Selected Points grid read as numbers in any culture, with the include
    /// column.
    /// </summary>
    [Collection(UmapCollection.Name)]
    public class ExportMatchesScreenTests
    {
        private static List<string> TextsIn(DependencyObject root)
        {
            var texts = new List<string>();
            void Walk(DependencyObject node)
            {
                if (node is TextBlock t) texts.Add(t.Text);
                for (int i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
                    Walk(VisualTreeHelper.GetChild(node, i));
            }
            Walk(root);
            return texts;
        }

        [Fact]
        public async Task ExportedFigure_CarriesTheHeaderFactsAndTheLegend()
        {
            var data = SyntheticProject.Create(20, 40, seed: 181);
            for (int i = 0; i < data.RawFileNames.Count; i++)
                data.BiologicalConditionPerFile[data.RawFileNames[i]] = i < 12 ? "A" : "B";
            var (control, plot) = Sta.Run(() =>
            {
                var c = new PeptideTicControl();
                c.Measure(new Size(1400, 900));
                c.Arrange(new Rect(0, 0, 1400, 900));
                c.UpdateLayout();
                c.EnableBioConditionClassification(true);
                c.UpdateChart(data);
                foreach (var (name, tag) in new[] { ("ViewModeComboBox", "UMAP"), ("ColorModeComboBox", "BioCondition") })
                {
                    var combo = (ComboBox)c.FindName(name);
                    combo.SelectedItem = combo.Items.OfType<ComboBoxItem>().First(i => (string)i.Tag == tag);
                }
                return (c, (ScatterPlotControl)c.FindName("ScatterPlot"));
            });
            await Sta.RunAsync(() => control.WhenChartIdleAsync());
            // Untick B so the legend shows a hidden entry too.
            Sta.Run(() => ((Panel)control.FindName("BioConditionCheckboxes")).Children.OfType<CheckBox>()
                .First(b => (string)b.Tag == "B").IsChecked = false);

            var (texts, figureSize, canvasSize, pixels) = Sta.Run(() =>
            {
                var figure = plot.BuildExportFigure()!;
                var canvas = (Canvas)plot.FindName("PlotCanvas");
                var bitmap = new RenderTargetBitmap((int)figure.ActualWidth, (int)figure.ActualHeight, 96, 96, PixelFormats.Pbgra32);
                bitmap.Render(figure);
                return (TextsIn(figure), new Size(figure.ActualWidth, figure.ActualHeight),
                    new Size(canvas.ActualWidth, canvas.ActualHeight), bitmap.PixelWidth * bitmap.PixelHeight);
            });

            Assert.Contains(texts, t => t.Contains("20 cells in embedding"));
            Assert.Contains("A", texts);
            Assert.Contains("B (hidden)", texts);
            Assert.Contains("Biological Conditions", texts);
            Assert.True(figureSize.Width > canvasSize.Width);
            Assert.True(figureSize.Height > canvasSize.Height);
            Assert.True(pixels > 0);
        }

        private sealed record ExportCheck(List<string> ScreenBefore, List<string> Exported, List<string> ScreenAfter,
            bool SamePixels, bool HasImage);

        /// <summary>
        /// Draws the linear Peptide/TIC view under <paramref name="culture"/>, with peptide counts from 0 to 50,000 so
        /// that a tick falls on ten thousand, then exports it as Save Image and Copy Image do.
        /// </summary>
        private static ExportCheck ExportUnder(string culture)
        {
            var data = SyntheticProject.Create(11, 10, seed: 191);
            for (int i = 0; i < data.RawFileNames.Count; i++)
                data.PeptideCountPerFile[data.RawFileNames[i]] = i * 5000;
            return Sta.Run(() =>
            {
                var saved = CultureInfo.CurrentCulture;
                try
                {
                    CultureInfo.CurrentCulture = new CultureInfo(culture);
                    var plot = new ScatterPlotControl();
                    plot.Measure(new Size(800, 600));
                    plot.Arrange(new Rect(0, 0, 800, 600));
                    plot.UpdateLayout();
                    plot.UpdatePlot(data, new ScatterPlotOptions { UseLogLog = false });
                    plot.UpdateLayout();
                    var canvas = (Canvas)plot.FindName("PlotCanvas");
                    List<string> Screen() => canvas.Children.OfType<TextBlock>().Select(t => t.Text).ToList();
                    var screenBefore = Screen();

                    // The canvas as on screen, at the export resolution, against the plot inside the export figure.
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
                    bool same = Pixels(screen).SequenceEqual(Pixels(exported));
                    bool hasImage = plot.RenderExportImage() != null;
                    return new ExportCheck(screenBefore, plot.LastExportLabels.ToList(), Screen(), same, hasImage);
                }
                finally
                {
                    CultureInfo.CurrentCulture = saved;
                }
            });
        }

        [Fact]
        public void ExportedImage_WritesTickNumbersTheSameEverywhere_AndTheScreenKeepsItsOwn()
        {
            var check = ExportUnder("pt-BR");

            // On screen, Portuguese numbers.
            Assert.Contains("10.000", check.ScreenBefore);
            // In the saved or copied image, ten thousand reads 10,000, and no tick is written the Portuguese way.
            Assert.Contains("10,000", check.Exported);
            Assert.DoesNotContain(check.Exported, t => t.Contains("10.000"));
            Assert.DoesNotContain(check.Exported, t => System.Text.RegularExpressions.Regex.IsMatch(t, @"\d,\dE"));
            // The pixels of the image carry those labels, and the screen keeps its own.
            Assert.False(check.SamePixels);
            Assert.Equal(check.ScreenBefore, check.ScreenAfter);
            Assert.True(check.HasImage);
        }

        [Fact]
        public void ExportedImage_EqualsTheScreen_WhenTheCultureWritesNumbersTheSameWay()
        {
            var check = ExportUnder("en-US");

            Assert.Contains("10,000", check.ScreenBefore);
            Assert.Equal(check.ScreenBefore.Where(t => check.Exported.Contains(t)).Count(), check.Exported.Count);
            // Nothing is moved or rewritten: the plot in the image is the screen, pixel for pixel.
            Assert.True(check.SamePixels);
        }

        [Fact]
        public void CopiedRows_ReadAsNumbersUnderPortuguese_AndCarryTheIncludeColumn()
        {
            var saved = CultureInfo.CurrentCulture;
            try
            {
                CultureInfo.CurrentCulture = new CultureInfo("pt-BR");
                var rows = new List<SelectedPointData>
                {
                    new() { RunName = "HeLa_0.25ng_01", BiologicalCondition = "HeLa", PeptideCount = 12345, TicValue = 1.234e8,
                            ProteinCount = 2345, ContaminantRatio = 0.1234, ContaminantRatioPercent = "12,34%",
                            CellType = "Epithelial", ClusterLabel = "Cluster 2", Score = 0.987, CompositeScore = "0,987", IsIncluded = true },
                    new() { RunName = "blank_07", BiologicalCondition = "Blank", PeptideCount = 3, TicValue = 5.6e5,
                            ProteinCount = 2, ContaminantRatio = 0.5, ContaminantRatioPercent = "50,00%", IsIncluded = false },
                };

                string text = SelectedPointsGridControl.BuildClipboardText(rows, isGeneMatrix: false);

                var lines = text.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
                var header = lines[0].Split('\t');
                Assert.Equal(new[] { "Run Name", "Included", "Condition", "Peptides", "Summed Precursor Quantity", "Proteins",
                    "Contaminant Ratio (%)", "Cell Type", "Cluster", "Classification Score" }, header);
                Assert.Equal(3, lines.Length);

                // What pandas does by default: a point for decimals and no thousands separator.
                var inv = CultureInfo.InvariantCulture;
                var first = lines[1].Split('\t');
                Assert.Equal("True", first[1]);
                Assert.Equal(12345, int.Parse(first[3], inv));
                Assert.Equal(1.23e8, double.Parse(first[4], NumberStyles.Float, inv));
                Assert.Equal(12.34, double.Parse(first[6], NumberStyles.Float, inv), 9);
                Assert.Equal(0.987, double.Parse(first[9], NumberStyles.Float, inv), 9);
                var second = lines[2].Split('\t');
                Assert.Equal("False", second[1]);
                Assert.Equal(50.0, double.Parse(second[6], NumberStyles.Float, inv), 9);
                Assert.Equal("", second[9]);
                // The percent sign is in the header only; the values are plain numbers.
                Assert.DoesNotContain('%', lines[1] + lines[2]);
            }
            finally
            {
                CultureInfo.CurrentCulture = saved;
            }
        }

        [Fact]
        public void CopiedRows_ForAGeneMatrix_HaveNoPeptideColumn()
        {
            var rows = new List<SelectedPointData> { new() { RunName = "r1", TicValue = 10, ProteinCount = 5, IsIncluded = true } };
            var header = SelectedPointsGridControl.BuildClipboardText(rows, isGeneMatrix: true).Split("\r\n")[0].Split('\t');
            Assert.DoesNotContain("Peptides", header);
            Assert.Contains("Included", header);
        }
    }
}
