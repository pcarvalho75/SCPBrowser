using System.Windows;
using System.Windows.Controls;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Plot
{
    /// <summary>
    /// A resize redraws the stored coordinates at the new size, once the size has settled for 100 ms, and never
    /// computes a PCA or UMAP, whatever changed in the shared legend sets since the last refresh.
    /// </summary>
    [Collection(UmapCollection.Name)]
    public class ResizeReprojectTests
    {
        private sealed class Probe
        {
            public ScatterPlotControl Plot = null!;
            public ScatterPlotOptions Options = null!;
            public int Pca, Umap, Redraws, Requests;
            public double FirstX;
        }

        private static void Layout(ScatterPlotControl plot, double width, double height)
        {
            plot.Measure(new Size(width, height));
            plot.Arrange(new Rect(0, 0, width, height));
            plot.UpdateLayout();
        }

        /// <summary>A laid-out plot in UMAP view over 20 cells, half "A" and half "B", with its counters noted.</summary>
        private static Probe CreateUmapPlot(bool hideUnticked)
        {
            var data = SyntheticProject.Create(20, 40, seed: 11);
            for (int i = 0; i < data.RawFileNames.Count; i++)
                data.BiologicalConditionPerFile[data.RawFileNames[i]] = i < 10 ? "A" : "B";
            var probe = Sta.Run(() =>
            {
                var p = new Probe
                {
                    Plot = new ScatterPlotControl(),
                    Options = new ScatterPlotOptions
                    {
                        UseUmapView = true,
                        BioConditionPerFile = data.BiologicalConditionPerFile,
                        CheckedBioConditions = new HashSet<string> { "A", "B" },
                    },
                };
                Layout(p.Plot, 800, 600);
                p.Plot.SetHideUnselected(hideUnticked);
                return p;
            });
            PlotDrawing.Draw(probe.Plot, data, probe.Options);
            Sta.Run(() =>
            {
                probe.Plot.RedrawRequested += (_, _) => probe.Requests++;
                Note(probe);
            });
            return probe;
        }

        private static void Note(Probe p)
        {
            p.Pca = p.Plot.PcaComputeCount;
            p.Umap = p.Plot.UmapComputeCount;
            p.Redraws = p.Plot.RedrawCount;
            p.FirstX = p.Plot.DataPoints.Count > 0 ? p.Plot.DataPoints[0].XScreen : double.NaN;
        }

        /// <summary>
        /// Waits for the redraw a resize makes once the size has been still for 100 ms, then a little longer so that a
        /// second redraw, which would be a fault, has its chance to show.
        /// </summary>
        private static void Settle(Probe p)
        {
            Eventually.Until(() => p.Plot.RedrawCount > p.Redraws, "the redraw after the resize");
            Thread.Sleep(150);
            Sta.WaitForIdle();
        }

        [Fact]
        public void Resizing_InUmap_RedrawsOnceAtTheNewSize_WithoutComputing()
        {
            var probe = CreateUmapPlot(hideUnticked: false);
            Assert.Equal(20, Sta.Run(() => probe.Plot.DataPoints.Count));

            // Three sizes in quick succession, as a dragged window edge produces.
            Sta.Run(() =>
            {
                Layout(probe.Plot, 900, 650);
                Layout(probe.Plot, 1000, 700);
                Layout(probe.Plot, 1200, 760);
            });
            // Nothing is redrawn while the size is still changing.
            Assert.Equal(probe.Redraws, Sta.Run(() => probe.Plot.RedrawCount));
            Settle(probe);

            var (pca, umap, redraws, points, firstX) = Sta.Run(() => (probe.Plot.PcaComputeCount,
                probe.Plot.UmapComputeCount, probe.Plot.RedrawCount, probe.Plot.DataPoints.Count,
                probe.Plot.DataPoints[0].XScreen));
            Assert.Equal(probe.Pca, pca);
            Assert.Equal(probe.Umap, umap);
            Assert.Equal(probe.Redraws + 1, redraws);
            Assert.Equal(20, points);
            Assert.NotEqual(probe.FirstX, firstX, 3);
            Assert.Equal(0, Sta.Run(() => probe.Requests));
        }

        [Fact]
        public void ResizingOnePixelAtATime_EndsDrawnAtTheFinalSize()
        {
            var probe = CreateUmapPlot(hideUnticked: false);
            double rightmostBefore = Sta.Run(() => probe.Plot.DataPoints.Max(p => p.XScreen));

            // A slow drag of the window edge: one hundred one-pixel steps, each under the old two-pixel threshold.
            Sta.Run(() =>
            {
                for (int w = 801; w <= 900; w++)
                    Layout(probe.Plot, w, 600);
            });
            Settle(probe);

            var (redraws, rightmostAfter, umap) = Sta.Run(() =>
                (probe.Plot.RedrawCount, probe.Plot.DataPoints.Max(p => p.XScreen), probe.Plot.UmapComputeCount));
            Assert.Equal(probe.Redraws + 1, redraws);
            // The plot is 100 px wider and the points are spread over it.
            Assert.True(rightmostAfter > rightmostBefore + 80, $"rightmost point at {rightmostAfter}, was {rightmostBefore}");
            Assert.Equal(probe.Umap, umap);
        }

        [Fact]
        public void Resizing_AfterALegendUntickWithHiddenPopulations_DoesNotRecompute()
        {
            var probe = CreateUmapPlot(hideUnticked: true);

            // A legend untick changes the shared set in place; the recompute it calls for belongs to the refresh path.
            Sta.Run(() =>
            {
                probe.Options.CheckedBioConditions!.Remove("B");
                Layout(probe.Plot, 1000, 700);
            });
            Settle(probe);

            var (pca, umap) = Sta.Run(() => (probe.Plot.PcaComputeCount, probe.Plot.UmapComputeCount));
            Assert.Equal(probe.Pca, pca);
            Assert.Equal(probe.Umap, umap);
        }

        [Fact]
        public void Resizing_AFailedUmap_RedrawsTheReasonWithoutComputing()
        {
            var probe = Sta.Run(() =>
            {
                var p = new Probe { Plot = new ScatterPlotControl(), Options = new ScatterPlotOptions { UseUmapView = true } };
                Layout(p.Plot, 800, 600);
                p.Plot.UpdatePlot(SyntheticProject.Create(10, 40), p.Options);
                p.Plot.RedrawRequested += (_, _) => p.Requests++;
                Note(p);
                Layout(p.Plot, 1000, 700);
                return p;
            });
            Settle(probe);

            var (umap, redraws, texts) = Sta.Run(() => (probe.Plot.UmapComputeCount, probe.Plot.RedrawCount,
                ((Canvas)probe.Plot.FindName("PlotCanvas")).Children.OfType<TextBlock>().Select(t => t.Text).ToList()));
            Assert.Equal(probe.Umap, umap);
            Assert.Equal(probe.Redraws + 1, redraws);
            Assert.Contains("UMAP needs 15 cells (10 in the embedding)", texts);
            Assert.Equal(0, Sta.Run(() => probe.Requests));
        }
    }
}
