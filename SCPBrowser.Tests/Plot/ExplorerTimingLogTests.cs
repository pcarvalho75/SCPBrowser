using System.Windows;
using System.Windows.Controls;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.State;

namespace SCPBrowser.Tests.Plot
{
    /// <summary>
    /// What the timing log shows for the Explorer: a burst of redraw requests computes one PCA and one UMAP, a resize
    /// computes none, and a legend untick with grey dots hidden in UMAP computes one UMAP.
    /// </summary>
    [Collection(TimingLogCollection.Name)]
    public sealed class ExplorerTimingLogTests : IDisposable
    {
        private readonly string _folder = TestData.NewScratchFolder("explorer-perf");

        public void Dispose()
        {
            PerfLog.Stop();
            try { Directory.Delete(_folder, recursive: true); } catch (IOException) { }
        }

        /// <summary>Runs <paramref name="action"/> with the timing log on and returns the stage name of each line.</summary>
        private async Task<List<string>> StagesDuring(string name, Func<Task> action)
        {
            string path = Path.Combine(_folder, name + ".log");
            PerfLog.Start(path);
            try
            {
                await action();
            }
            finally
            {
                PerfLog.Stop();
            }
            return File.ReadAllLines(path)
                .Where(l => l.Length > 0 && !l.StartsWith('#'))
                .Select(l => l.Split('\t')[1])
                .ToList();
        }

        private sealed class Explorer
        {
            public PeptideTicControl Control = null!;
            public ScatterPlotControl Plot = null!;
        }

        private static async Task<Explorer> CreateUmapExplorerAsync(ProteomicsData data, bool hideGrey)
        {
            var explorer = Sta.Run(() =>
            {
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
            await Idle(explorer);
            return explorer;
        }

        private static Task Idle(Explorer explorer) => Sta.RunAsync(() => explorer.Control.WhenChartIdleAsync());

        private static ProteomicsData TwoPopulations(int seed)
        {
            var data = SyntheticProject.Create(30, 40, seed);
            for (int i = 0; i < data.RawFileNames.Count; i++)
                data.BiologicalConditionPerFile[data.RawFileNames[i]] = i < 15 ? "A" : "B";
            return data;
        }

        [Fact]
        public async Task TenRedrawRequestsInARow_LogOnePcaAndOneUmap()
        {
            var explorer = await CreateUmapExplorerAsync(TwoPopulations(31), hideGrey: false);
            var datasets = Enumerable.Range(0, 10).Select(i => TwoPopulations(40 + i)).ToList();

            var stages = await StagesDuring("burst", async () =>
            {
                Sta.Run(() =>
                {
                    foreach (var data in datasets)
                        explorer.Control.UpdateChart(data);
                });
                await Idle(explorer);
            });

            Assert.Equal(1, stages.Count(s => s == "pca"));
            Assert.Equal(1, stages.Count(s => s == "umap"));
        }

        [Fact]
        public async Task ResizingInUmap_LogsNoPcaOrUmap()
        {
            var explorer = await CreateUmapExplorerAsync(TwoPopulations(32), hideGrey: false);

            var stages = await StagesDuring("resize", async () =>
            {
                foreach (var (w, h) in new[] { (1200.0, 800.0), (1000.0, 700.0), (1300.0, 850.0) })
                {
                    int before = Sta.Run(() => explorer.Plot.RedrawCount);
                    Sta.Run(() =>
                    {
                        explorer.Control.Measure(new Size(w, h));
                        explorer.Control.Arrange(new Rect(0, 0, w, h));
                        explorer.Control.UpdateLayout();
                    });
                    // Each size is held until it is drawn, as a pause in a window drag is.
                    Eventually.Until(() => explorer.Plot.RedrawCount > before, "the redraw at this size");
                }
                await Idle(explorer);
            });

            Assert.DoesNotContain("pca", stages);
            Assert.DoesNotContain("umap", stages);
            Assert.Contains("redraw", stages);
        }

        [Fact]
        public async Task QcUmapQcUmap_LogsOneUmap()
        {
            var data = TwoPopulations(34);
            var hvp = data.ProteinQuantMatrix.Keys
                .Select((id, i) => new HvpResult { ProteinId = id, IsScored = true, IsHighlyVariable = i % 2 == 0 }).ToList();
            var control = Sta.Run(() =>
            {
                var c = new PeptideTicControl();
                c.Measure(new Size(1400, 900));
                c.Arrange(new Rect(0, 0, 1400, 900));
                c.UpdateLayout();
                c.SetHvpResults(hvp);
                c.UpdateChart(data);
                return c;
            });
            await Sta.RunAsync(() => control.WhenChartIdleAsync());

            var stages = await StagesDuring("views", async () =>
            {
                foreach (var view in new[] { "UMAP", "PeptideTic", "UMAP", "PeptideTic", "UMAP" })
                {
                    Sta.Run(() =>
                    {
                        var combo = (ComboBox)control.FindName("ViewModeComboBox");
                        combo.SelectedItem = combo.Items.OfType<ComboBoxItem>().First(i => (string)i.Tag == view);
                    });
                    await Sta.RunAsync(() => control.WhenChartIdleAsync());
                }
            });

            Assert.Equal(1, stages.Count(s => s == "umap"));
        }

        [Fact]
        public async Task UntickWithGreyHiddenInUmap_LogsOneUmap()
        {
            var explorer = await CreateUmapExplorerAsync(TwoPopulations(33), hideGrey: true);

            var stages = await StagesDuring("untick", async () =>
            {
                Sta.Run(() =>
                {
                    var legend = (Panel)explorer.Control.FindName("BioConditionCheckboxes");
                    legend.Children.OfType<CheckBox>().First(c => (string)c.Tag == "B").IsChecked = false;
                });
                await Idle(explorer);
            });

            Assert.Equal(1, stages.Count(s => s == "umap"));
        }
    }
}
