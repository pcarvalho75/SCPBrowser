using System.Windows;
using System.Windows.Controls;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Plot
{
    /// <summary>
    /// The Explorer redraws through one path: a burst of requests is served by one pass with the latest state, passes
    /// never overlap, so the embedding is computed once; a resize never computes an embedding itself.
    /// </summary>
    public class RefreshQueueTests
    {
        private static (PeptideTicControl Control, ScatterPlotControl Plot) CreateExplorerInUmap(ProteomicsData data)
        {
            return Sta.Run(() =>
            {
                var control = new PeptideTicControl();
                control.Measure(new Size(1400, 900));
                control.Arrange(new Rect(0, 0, 1400, 900));
                control.UpdateLayout();
                var view = (ComboBox)control.FindName("ViewModeComboBox");
                view.SelectedItem = view.Items.OfType<ComboBoxItem>().First(i => (string)i.Tag == "UMAP");
                control.UpdateChart(data);
                return (control, (ScatterPlotControl)control.FindName("ScatterPlot"));
            });
        }

        private static Task Idle(PeptideTicControl control) => Sta.RunAsync(() => control.WhenChartIdleAsync());

        [Fact]
        public async Task TenRequestsInARow_ComputeTheEmbeddingOnce_AndShowTheLast()
        {
            var (control, plot) = CreateExplorerInUmap(SyntheticProject.Create(20, 40, seed: 1));
            await Idle(control);
            var (pca0, umap0) = Sta.Run(() => (plot.PcaComputeCount, plot.UmapComputeCount));
            Assert.True(umap0 >= 1);

            // Ten requests in a row, each with new data, so each on its own would need a new embedding.
            var datasets = Enumerable.Range(0, 10).Select(i => SyntheticProject.Create(20, 40, seed: 100 + i)).ToList();
            Sta.Run(() =>
            {
                foreach (var data in datasets)
                    control.UpdateChart(data);
            });
            await Idle(control);

            var (pca1, umap1, shown, points) =
                Sta.Run(() => (plot.PcaComputeCount, plot.UmapComputeCount, plot.CurrentData, plot.DataPoints.Count));
            Assert.Equal(1, umap1 - umap0);
            Assert.Equal(1, pca1 - pca0);
            Assert.Same(datasets[^1], shown);
            Assert.Equal(20, points);
        }

        [Fact]
        public async Task RequestsDuringARunningPass_AreServedByOneMorePass()
        {
            var (control, plot) = CreateExplorerInUmap(SyntheticProject.Create(20, 40, seed: 2));
            await Idle(control);
            int umap0 = Sta.Run(() => plot.UmapComputeCount);

            var first = SyntheticProject.Create(20, 40, seed: 3);
            var second = SyntheticProject.Create(20, 40, seed: 4);
            var third = SyntheticProject.Create(20, 40, seed: 5);
            Sta.Run(() => control.UpdateChart(first));
            // Let the pass for "first" start its compute, then ask twice more while it runs.
            await Task.Delay(30);
            Sta.Run(() =>
            {
                control.UpdateChart(second);
                control.UpdateChart(third);
            });
            await Idle(control);

            var (umap1, shown) = Sta.Run(() => (plot.UmapComputeCount, plot.CurrentData));
            Assert.Same(third, shown);
            // "first" may or may not have finished computing before the newer requests; "second" is never computed.
            Assert.InRange(umap1 - umap0, 1, 2);
        }

        [Fact]
        public void Resize_WithTheEmbeddingMissing_AsksTheHostInsteadOfComputing()
        {
            var (computesDuringResize, requests) = Sta.Run(() =>
            {
                var plot = new ScatterPlotControl();
                plot.Measure(new Size(800, 600));
                plot.Arrange(new Rect(0, 0, 800, 600));
                plot.UpdateLayout();
                // Ten cells: the UMAP cannot be computed, so the embedding of the current view stays missing.
                plot.UpdatePlot(SyntheticProject.Create(10, 40), new ScatterPlotOptions { UseUmapView = true });
                int requested = 0;
                plot.RedrawRequested += (_, _) => requested++;
                int before = plot.UmapComputeCount;

                plot.Measure(new Size(900, 700));
                plot.Arrange(new Rect(0, 0, 900, 700));
                plot.UpdateLayout();
                return (plot.UmapComputeCount - before, requested);
            });

            Assert.Equal(0, computesDuringResize);
            Assert.True(requests >= 1);
        }
    }
}
