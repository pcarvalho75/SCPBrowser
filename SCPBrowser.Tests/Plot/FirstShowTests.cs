using System.Windows;
using System.Windows.Controls;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Plot
{
    /// <summary>
    /// A project opened while the Explorer tab is hidden is drawn when the tab is first shown, and what works on the
    /// drawn points (k-means colours and its label, the header) runs then, so a project saved in k-means mode opens
    /// with coloured clusters.
    /// </summary>
    public class FirstShowTests
    {
        private sealed class Explorer
        {
            public PeptideTicControl Control = null!;
            public ScatterPlotControl Plot = null!;
            public TextBlock KMeansLabel = null!;
        }

        [Fact]
        public async Task KMeansProjectLoadedWhileHidden_IsClusteredWhenFirstShown()
        {
            // Loaded with no layout, as when the project opens on another tab.
            var explorer = Sta.Run(() =>
            {
                var control = new PeptideTicControl();
                var colour = (ComboBox)control.FindName("ColorModeComboBox");
                colour.SelectedItem = colour.Items.OfType<ComboBoxItem>().First(i => (string)i.Tag == "KMeans");
                control.UpdateChart(SyntheticProject.Create(24, 40, seed: 51));
                return new Explorer
                {
                    Control = control,
                    Plot = (ScatterPlotControl)control.FindName("ScatterPlot"),
                    KMeansLabel = (TextBlock)control.FindName("KMeansStatusLabel"),
                };
            });
            await Sta.RunAsync(() => explorer.Control.WhenChartIdleAsync());
            Assert.Equal(0, Sta.Run(() => explorer.Plot.DataPoints.Count));

            // The tab is shown: the first layout.
            Sta.Run(() =>
            {
                explorer.Control.Measure(new Size(1400, 900));
                explorer.Control.Arrange(new Rect(0, 0, 1400, 900));
                explorer.Control.UpdateLayout();
            });
            Sta.WaitForIdle();
            await Sta.RunAsync(() => explorer.Control.WhenChartIdleAsync());

            var (points, clustered, label) = Sta.Run(() => (explorer.Plot.DataPoints.Count,
                explorer.Plot.DataPoints.Count(p => !string.IsNullOrEmpty(p.ClusterLabel)), explorer.KMeansLabel.Text));
            Assert.Equal(24, points);
            Assert.Equal(24, clustered);
            Assert.StartsWith("Peptide/TIC axes", label);
            Assert.Contains("k=", label);
        }
    }
}
