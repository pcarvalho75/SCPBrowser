using System.Windows;
using System.Windows.Controls;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Plot
{
    /// <summary>
    /// With grey dots hidden in UMAP, unticking a population in the legend rebuilds the embedding from the cells left,
    /// through the refresh path and without a resize; with grey dots shown it only greys the population.
    /// </summary>
    [Collection(UmapCollection.Name)]
    public class LegendCohortRefreshTests
    {
        private sealed class Explorer
        {
            public PeptideTicControl Control = null!;
            public ScatterPlotControl Plot = null!;
        }

        /// <summary>The Explorer in UMAP view, coloured by condition, over 30 cells: 15 "A" and 15 "B".</summary>
        private static async Task<Explorer> CreateAsync(bool hideGrey)
        {
            var explorer = Sta.Run(() =>
            {
                var data = SyntheticProject.Create(30, 40, seed: 21);
                for (int i = 0; i < data.RawFileNames.Count; i++)
                    data.BiologicalConditionPerFile[data.RawFileNames[i]] = i < 15 ? "A" : "B";

                var control = new PeptideTicControl();
                control.Measure(new Size(1400, 900));
                control.Arrange(new Rect(0, 0, 1400, 900));
                control.UpdateLayout();
                control.EnableBioConditionClassification(true);
                control.UpdateChart(data);

                var view = (ComboBox)control.FindName("ViewModeComboBox");
                view.SelectedItem = view.Items.OfType<ComboBoxItem>().First(i => (string)i.Tag == "UMAP");
                var colour = (ComboBox)control.FindName("ColorModeComboBox");
                colour.SelectedItem = colour.Items.OfType<ComboBoxItem>().First(i => (string)i.Tag == "BioCondition");
                ((CheckBox)control.FindName("HideGreyDotsCheckBox")).IsChecked = hideGrey;
                return new Explorer { Control = control, Plot = (ScatterPlotControl)control.FindName("ScatterPlot") };
            });
            await Sta.RunAsync(() => explorer.Control.WhenChartIdleAsync());
            return explorer;
        }

        private static void Untick(Explorer explorer, string population)
        {
            var legend = (Panel)explorer.Control.FindName("BioConditionCheckboxes");
            var box = legend.Children.OfType<CheckBox>().First(c => (string)c.Tag == population);
            box.IsChecked = false;
        }

        [Fact]
        public async Task HideGrey_UntickAPopulation_RecomputesTheEmbeddingWithoutAResize()
        {
            var explorer = await CreateAsync(hideGrey: true);
            var (umap0, cohort0) = Sta.Run(() => (explorer.Plot.UmapComputeCount, explorer.Plot.EmbeddingCohortSize));
            Assert.Equal(30, cohort0);

            Sta.Run(() => Untick(explorer, "B"));
            await Sta.RunAsync(() => explorer.Control.WhenChartIdleAsync());

            var (umap1, cohort1, header, shown) = Sta.Run(() => (explorer.Plot.UmapComputeCount,
                explorer.Plot.EmbeddingCohortSize,
                ((TextBlock)explorer.Control.FindName("PlotGroupBoxHeader")).Text,
                explorer.Plot.DataPoints.Count(p => !p.IsHidden)));
            Assert.Equal(umap0 + 1, umap1);
            Assert.Equal(15, cohort1);
            Assert.Contains("15 cells in embedding", header);
            Assert.Equal(15, shown);
        }

        [Fact]
        public async Task GreyShown_UntickAPopulation_OnlyGreysIt()
        {
            var explorer = await CreateAsync(hideGrey: false);
            var (umap0, cohort0) = Sta.Run(() => (explorer.Plot.UmapComputeCount, explorer.Plot.EmbeddingCohortSize));

            Sta.Run(() => Untick(explorer, "B"));
            await Sta.RunAsync(() => explorer.Control.WhenChartIdleAsync());

            var (umap1, cohort1, greyed) = Sta.Run(() => (explorer.Plot.UmapComputeCount,
                explorer.Plot.EmbeddingCohortSize, explorer.Plot.DataPoints.Count(p => !p.IsSelected)));
            Assert.Equal(umap0, umap1);
            Assert.Equal(cohort0, cohort1);
            Assert.Equal(15, greyed);
        }
    }
}
