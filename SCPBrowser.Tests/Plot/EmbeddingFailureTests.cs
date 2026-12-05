using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using PCANipals;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Plot
{
    /// <summary>
    /// When PCA or UMAP cannot be computed, the Explorer draws an empty frame that says why (never the Peptide/TIC
    /// scatter under a PCA or UMAP header), the reason reaches the header, components that did not converge are named,
    /// and a failed automatic classification is reported in the header.
    /// </summary>
    public class EmbeddingFailureTests
    {
        /// <summary>A synthetic project: <paramref name="cells"/> runs by <paramref name="proteins"/> proteins, fully observed.</summary>
        private static ProteomicsData Data(int cells, int proteins)
        {
            var rng = new Random(7);
            var data = new ProteomicsData();
            for (int c = 0; c < cells; c++)
            {
                string run = $"run{c:D2}";
                data.RawFileNames.Add(run);
                data.PeptideCountPerFile[run] = 1000 + 37 * c;
                data.ProteinCountPerFile[run] = proteins;
                data.TotalIonCurrentPerFile[run] = 1e8 * (1 + c);
                data.TargetProteinRatioPerFile[run] = 0.01;
            }
            for (int p = 0; p < proteins; p++)
            {
                var row = new Dictionary<string, double>();
                foreach (var run in data.RawFileNames)
                    row[run] = Math.Exp(10 + rng.NextDouble() * 4);
                data.ProteinQuantMatrix[$"P{p:D3}"] = row;
            }
            data.TotalRawFiles = cells;
            data.TotalProteinGroups = proteins;
            return data;
        }

        private sealed record Drawn(int Points, List<string> Texts, string PcaFailure, string UmapFailure);

        private static Drawn Draw(ProteomicsData data, ScatterPlotOptions options)
        {
            return Sta.Run(() =>
            {
                var plot = new ScatterPlotControl();
                plot.Measure(new Size(800, 600));
                plot.Arrange(new Rect(0, 0, 800, 600));
                plot.UpdateLayout();
                plot.UpdatePlot(data, options);
                var canvas = (Canvas)plot.FindName("PlotCanvas");
                var texts = canvas.Children.OfType<TextBlock>().Select(t => t.Text).ToList();
                return new Drawn(plot.DataPoints.Count, texts, plot.EmbeddingFailure(false), plot.EmbeddingFailure(true));
            });
        }

        [Fact]
        public void UmapWithTenCells_DrawsAFrameThatSaysItNeeds15Cells()
        {
            var drawn = Draw(Data(10, 40), new ScatterPlotOptions { UseUmapView = true });

            // No point of the Peptide/TIC scatter under the UMAP header, and the reason in the frame.
            Assert.Equal(0, drawn.Points);
            Assert.Contains("UMAP needs 15 cells (10 in the embedding)", drawn.Texts);
            Assert.Equal("UMAP needs 15 cells (10 in the embedding)", drawn.UmapFailure);
            Assert.Null(drawn.PcaFailure);
        }

        [Fact]
        public void PcaWithTwoCells_DrawsAFrameThatSaysItNeeds3Cells()
        {
            var drawn = Draw(Data(2, 40), new ScatterPlotOptions { UsePcaView = true });

            Assert.Equal(0, drawn.Points);
            Assert.Contains("PCA needs at least 3 cells (2 in the embedding)", drawn.Texts);
            Assert.Equal("PCA needs at least 3 cells (2 in the embedding)", drawn.PcaFailure);
            // A UMAP that rests on that PCA fails for the same reason.
            Assert.Equal(drawn.PcaFailure, drawn.UmapFailure);
        }

        [Fact]
        public void UmapWithTwentyCells_IsDrawnWithoutAFailure()
        {
            var drawn = Draw(Data(20, 40), new ScatterPlotOptions { UseUmapView = true });

            Assert.Equal(20, drawn.Points);
            Assert.Null(drawn.UmapFailure);
            Assert.DoesNotContain(drawn.Texts, t => t.Contains("needs"));
        }

        [Fact]
        public void Nipals_MarksComponentsThatDidNotConverge()
        {
            var rng = new Random(3);
            var matrix = new double[12, 6];
            for (int i = 0; i < 12; i++)
                for (int j = 0; j < 6; j++)
                    matrix[i, j] = rng.NextDouble();

            var capped = NipalsAlgorithm.Compute(matrix, nComponents: 3, maxIterations: 1, tolerance: 1e-15);
            Assert.False(capped.Converged);
            Assert.Contains(false, capped.ComponentConverged);

            var full = NipalsAlgorithm.Compute(matrix, nComponents: 3, maxIterations: 5000, tolerance: 1e-9);
            Assert.True(full.Converged);
            Assert.All(full.ComponentConverged, Assert.True);
            Assert.Null(ScatterPlotControl.PcaConvergenceNote(full.ComponentConverged, 5000));
        }

        [Fact]
        public void ConvergenceNote_NamesTheComponents()
        {
            Assert.Equal("PCA: PC2 did not converge within 500 iterations",
                ScatterPlotControl.PcaConvergenceNote(new[] { true, false, true }, 500));
            Assert.Equal("PCA: PC1, PC2 and PC4 did not converge within 500 iterations",
                ScatterPlotControl.PcaConvergenceNote(new[] { false, false, true, false }, 500));
            Assert.Null(ScatterPlotControl.PcaConvergenceNote(new[] { true, true }, 500));
        }

        [Fact]
        public void FailedAutomaticClassification_IsInTheHeaderUntilPredictionsArrive()
        {
            var (during, after) = Sta.Run(() =>
            {
                var control = new PeptideTicControl();
                var header = (TextBlock)control.FindName("PlotGroupBoxHeader");

                control.ShowClassificationFailure("the reference shares no gene with the data");
                string whileFailed = header.Text;

                var predictions = new Dictionary<string, CellTypePredictionResult>
                {
                    ["run00"] = new() { TopCellType = "A", Confidence = 0.9, Scores = new() { ["A"] = new CellTypeScore() } },
                };
                control.SetCellTypePredictions(predictions, new Dictionary<string, Color> { ["A"] = Colors.SteelBlue });
                return (whileFailed, header.Text);
            });

            Assert.Contains("Automatic classification failed: the reference shares no gene with the data", during);
            Assert.DoesNotContain("classification failed", after);
        }

        // The message the gene-overlap guard stops a classification with: paragraphs naming both sides.
        private const string OverlapStop =
            "Classification stopped: the reference shares too few genes with the data, so no cell was labelled.\r\n\r\n" +
            "In the median cell, 3 of 2000 detected genes (0%) are in the reference. At least 50 genes and 30% of a cell's genes are needed.\r\n" +
            "Names in the data look like ACTB, GAPDH, VIM; names in the reference look like P04406, P08670, P60709.\r\n\r\n" +
            "The reference may name proteins by accession while the data uses gene names (or the other way round), or come from another species.";

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task OverlapStopFromBackgroundWork_ReachesTheHeaderOnOneLine(bool wrapped)
        {
            // The automatic classification awaits background work and reports ex.GetBaseException().Message.
            string reason = null!;
            try
            {
                await Task.Run(() =>
                {
                    var stop = new InvalidOperationException(OverlapStop);
                    throw wrapped ? new InvalidOperationException("Classification failed.", stop) : stop;
                });
            }
            catch (Exception ex)
            {
                reason = ex.GetBaseException().Message;
            }

            string header = Sta.Run(() =>
            {
                var control = new PeptideTicControl();
                control.ShowClassificationFailure(reason);
                return ((TextBlock)control.FindName("PlotGroupBoxHeader")).Text;
            });

            Assert.Contains("Automatic classification failed: Classification stopped: the reference shares too few genes", header);
            Assert.Contains("Names in the data look like ACTB, GAPDH, VIM; names in the reference look like P04406, P08670, P60709.", header);
            Assert.Contains("or come from another species.", header);
            Assert.DoesNotContain("\n", header);
        }
    }
}
