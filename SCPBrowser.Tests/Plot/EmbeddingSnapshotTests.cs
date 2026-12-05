using System.Windows;
using System.Windows.Controls;
using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Plot
{
    /// <summary>
    /// The embedding is a pure computation over a copy of its inputs, adopted on the UI thread only if nothing dropped
    /// the stored embedding while it ran: changes made during a computation never leak into it, a result that arrives
    /// after an invalidation is thrown away, and many overlapping refreshes end where one clean computation does.
    /// </summary>
    public class EmbeddingSnapshotTests
    {
        private static ProteomicsData TwoPopulations(int cells, int seed, int countA)
        {
            var data = SyntheticProject.Create(cells, 40, seed);
            for (int i = 0; i < data.RawFileNames.Count; i++)
                data.BiologicalConditionPerFile[data.RawFileNames[i]] = i < countA ? "A" : "B";
            return data;
        }

        [Fact]
        public void Engine_ReadsACopy_SoLaterChangesToTheOptionsDoNotReachIt()
        {
            var data = TwoPopulations(30, seed: 141, countA: 18);
            ScatterPlotOptions Options() => new()
            {
                UseUmapView = true,
                BioConditionPerFile = new Dictionary<string, string>(data.BiologicalConditionPerFile),
                CheckedBioConditions = new HashSet<string> { "A" },
                DimRedSettings = DimensionReductionSettings.CreateDefaults(),
            };

            var shared = Options();
            var engine = new EmbeddingEngine(shared, hvpProteinIds: null, hideUnselected: true);
            // What a user can change while a computation runs: a legend tick and a setting.
            shared.CheckedBioConditions!.Add("B");
            shared.DimRedSettings!.UmapNeighbors = 5;
            engine.ComputePca(data);
            engine.ComputeUmap(data);

            var clean = new EmbeddingEngine(Options(), hvpProteinIds: null, hideUnselected: true);
            clean.ComputePca(data);
            clean.ComputeUmap(data);

            Assert.Equal(18, engine.EmbeddingCohortSize);
            Assert.Equal(clean.DimRedRawFiles, engine.DimRedRawFiles);
            Assert.Equal(clean.UmapResult!.Length, engine.UmapResult!.Length);
            for (int i = 0; i < clean.UmapResult.Length; i++)
                Assert.Equal(clean.UmapResult[i], engine.UmapResult[i]);
        }

        [Fact]
        public async Task InvalidatedWhileComputing_TheLateResultIsNotKept()
        {
            var data = TwoPopulations(60, seed: 142, countA: 30);
            var plot = Sta.Run(() =>
            {
                var p = new ScatterPlotControl();
                p.Measure(new Size(800, 600));
                p.Arrange(new Rect(0, 0, 800, 600));
                p.UpdateLayout();
                return p;
            });

            await Sta.RunAsync(async () =>
            {
                var computing = plot.PrecomputeIfNeededAsync(data, new ScatterPlotOptions
                {
                    UseUmapView = true,
                    DimRedSettings = DimensionReductionSettings.CreateDefaults(),
                });
                // A settings change lands while the computation runs (the settings dialog calls this).
                plot.InvalidateCaches();
                await computing;
            });

            Assert.True(Sta.Run(() => plot.NeedsUmapCompute));
            Assert.True(Sta.Run(() => plot.NeedsPcaCompute));
        }

        private sealed class Explorer
        {
            public PeptideTicControl Control = null!;
            public ScatterPlotControl Plot = null!;
        }

        private static Explorer CreateExplorer(ProteomicsData data)
        {
            return Sta.Run(() =>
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
                ((CheckBox)control.FindName("HideGreyDotsCheckBox")).IsChecked = true;
                return new Explorer { Control = control, Plot = (ScatterPlotControl)control.FindName("ScatterPlot") };
            });
        }

        private static void SetTicked(Explorer e, string value, bool ticked)
        {
            var box = ((Panel)e.Control.FindName("BioConditionCheckboxes")).Children.OfType<CheckBox>()
                .FirstOrDefault(c => (string)c.Tag == value);
            if (box != null)
                box.IsChecked = ticked;
        }

        private static Dictionary<string, (double X, double Y)> Layout(Explorer e) =>
            e.Plot.DataPoints.Where(p => p.Visual?.Visibility == Visibility.Visible)
                .ToDictionary(p => p.RunName, p => (p.XData, p.YData));

        [Fact]
        public async Task FiftyOverlappingRefreshes_EndWhereOneCleanComputationDoes()
        {
            var datasets = new[]
            {
                TwoPopulations(30, seed: 151, countA: 18),
                TwoPopulations(32, seed: 152, countA: 19),
                TwoPopulations(34, seed: 153, countA: 20),
            };
            var explorer = CreateExplorer(datasets[0]);
            await Sta.RunAsync(() => explorer.Control.WhenChartIdleAsync());

            var rng = new Random(7);
            var data = datasets[0];
            bool bTicked = true;
            for (int step = 0; step < 50; step++)
            {
                if (rng.Next(2) == 0)
                {
                    data = datasets[rng.Next(datasets.Length)];
                    var next = data;
                    Sta.Run(() => explorer.Control.UpdateChart(next, clearSelections: false));
                }
                else
                {
                    bTicked = !bTicked;
                    bool tick = bTicked;
                    Sta.Run(() => SetTicked(explorer, "B", tick));
                }
                await Task.Delay(rng.Next(0, 25));
            }
            await Sta.RunAsync(() => explorer.Control.WhenChartIdleAsync());
            var stressed = Sta.Run(() => Layout(explorer));

            // One clean computation of the same final state.
            var clean = CreateExplorer(data);
            await Sta.RunAsync(() => clean.Control.WhenChartIdleAsync());
            if (!bTicked)
            {
                Sta.Run(() => SetTicked(clean, "B", false));
                await Sta.RunAsync(() => clean.Control.WhenChartIdleAsync());
            }
            var expected = Sta.Run(() => Layout(clean));

            Assert.Equal(expected.Count, stressed.Count);
            Assert.True(expected.Count >= 18);
            foreach (var (run, xy) in expected)
            {
                Assert.True(stressed.TryGetValue(run, out var got), run);
                Assert.Equal(xy.X, got.X, 1e-9);
                Assert.Equal(xy.Y, got.Y, 1e-9);
            }
        }
    }
}
