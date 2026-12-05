using System.Collections.Generic;
using System.Linq;
using System.Windows.Controls;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Plot
{
    /// <summary>
    /// The Y axis of the QC view is the per-run sum of DIA-NN's Precursor.Quantity, and its title says so
    /// instead of "Total Ion Current (MS1 Area)".
    /// </summary>
    public class QcAxisLabelTests
    {
        private static List<string> AxisTexts(bool logLog, bool geneMatrix)
        {
            var renderer = new PlotRenderer { IsGeneMatrix = geneMatrix };
            renderer.CalculateAxisRanges(new List<int> { 100, 2000 }, new List<double> { 1e6, 1e9 }, logLog);
            var canvas = new Canvas();
            renderer.DrawAxesAndGrid(canvas, 600, 400);
            return canvas.Children.OfType<TextBlock>().Select(t => t.Text).ToList();
        }

        [Fact]
        public void YAxis_NamesTheSummedPrecursorQuantity()
        {
            Sta.Run(() =>
            {
                var linear = AxisTexts(logLog: false, geneMatrix: false);
                Assert.Contains("Summed Precursor Quantity", linear);
                Assert.DoesNotContain(linear, t => t.Contains("MS1 Area") || t.Contains("Ion Current"));

                var log = AxisTexts(logLog: true, geneMatrix: false);
                Assert.Contains("Summed Precursor Quantity [Log Scale]", log);
            });
        }

        [Fact]
        public void GeneMatrix_KeepsTotalIntensity()
        {
            Sta.Run(() =>
            {
                var texts = AxisTexts(logLog: false, geneMatrix: true);
                Assert.Contains("Total Intensity", texts);
                Assert.Contains("Number of Proteins", texts);
            });
        }
    }
}
