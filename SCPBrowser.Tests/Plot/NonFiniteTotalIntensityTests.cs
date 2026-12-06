using System.Windows;
using System.Windows.Controls;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Plot
{
    /// <summary>
    /// A run whose total intensity is not a finite number is said, not hidden: the Peptide/TIC view, where it has no
    /// position, leaves it out and its header names how many such runs there are, the state dump does not count it as
    /// shown there, k-means in that view gives the other runs the clusters it gives without it, and the PCA and UMAP
    /// views, which do not use the total intensity, keep it.
    /// </summary>
    [Collection(UmapCollection.Name)]
    public class NonFiniteTotalIntensityTests
    {
        private const string NotFinite = "run05";

        private static ProteomicsData Data(bool withNotFinite)
        {
            var data = SyntheticProject.Create(24, 10, seed: 271);
            if (withNotFinite)
            {
                data.TotalIonCurrentPerFile[NotFinite] = double.NaN;
                return data;
            }
            // The same project without that run.
            data.RawFileNames.Remove(NotFinite);
            data.PeptideCountPerFile.Remove(NotFinite);
            data.TotalIonCurrentPerFile.Remove(NotFinite);
            data.ProteinCountPerFile.Remove(NotFinite);
            data.TargetProteinRatioPerFile.Remove(NotFinite);
            foreach (var row in data.ProteinQuantMatrix.Values)
                row.Remove(NotFinite);
            return data;
        }

        private static async Task<PeptideTicControl> ExplorerAsync(ProteomicsData data, string colourMode)
        {
            var control = Sta.Run(() =>
            {
                var c = new PeptideTicControl();
                c.Measure(new Size(1400, 900));
                c.Arrange(new Rect(0, 0, 1400, 900));
                c.UpdateLayout();
                c.UpdateChart(data);
                var colour = (ComboBox)c.FindName("ColorModeComboBox");
                colour.SelectedItem = colour.Items.OfType<ComboBoxItem>().First(i => (string)i.Tag == colourMode);
                return c;
            });
            await Sta.RunAsync(() => control.WhenChartIdleAsync());
            Sta.WaitForIdle();
            return control;
        }

        [Fact]
        public async Task PeptideTicView_SaysTheRun_AndDoesNotCountItAsShown()
        {
            var control = await ExplorerAsync(Data(withNotFinite: true), "TargetRatio");

            var (header, shown, points) = Sta.Run(() => (
                ((TextBlock)control.FindName("PlotGroupBoxHeader")).Text,
                control.DescribeState().RunsShown,
                ((ScatterPlotControl)control.FindName("ScatterPlot")).DataPoints.Select(p => p.RunName).ToList()));

            Assert.Contains("1 run without a finite total intensity, not drawn", header);
            Assert.DoesNotContain(NotFinite, points);
            Assert.DoesNotContain(NotFinite, shown);
            Assert.Equal(23, shown.Count);
        }

        [Fact]
        public async Task KMeansInThePeptideTicView_GivesTheOtherRunsTheClustersItGivesWithoutThatRun()
        {
            var with = await ExplorerAsync(Data(withNotFinite: true), "KMeans");
            var without = await ExplorerAsync(Data(withNotFinite: false), "KMeans");

            Dictionary<string, int> Clusters(PeptideTicControl c) => Sta.Run(() =>
                ((ScatterPlotControl)c.FindName("ScatterPlot")).DataPoints.ToDictionary(p => p.RunName, p => p.ClusterId));
            var clustersWith = Clusters(with);
            var clustersWithout = Clusters(without);

            Assert.Equal(23, clustersWithout.Count);
            Assert.All(clustersWithout, kv => Assert.True(kv.Value >= 0));
            Assert.Equal(clustersWithout.OrderBy(kv => kv.Key), clustersWith.Where(kv => kv.Key != NotFinite).OrderBy(kv => kv.Key));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void EmbeddingViews_KeepTheRun_AndSayNothingOfItsTotalIntensity(bool umap)
        {
            var data = Data(withNotFinite: true);
            var options = new ScatterPlotOptions { UsePcaView = !umap, UseUmapView = umap };
            var plot = Sta.Run(() =>
            {
                var p = new ScatterPlotControl();
                p.Measure(new Size(800, 600));
                p.Arrange(new Rect(0, 0, 800, 600));
                p.UpdateLayout();
                return p;
            });
            PlotDrawing.Draw(plot, data, options);

            var (runs, leftOut) = Sta.Run(() => (plot.VisiblePoints.Select(p => p.RunName).ToList(), plot.RunsWithoutFiniteTotalIntensity));

            Assert.Contains(NotFinite, runs);
            Assert.Equal(24, runs.Count);
            Assert.Equal(0, leftOut);
        }
    }
}
