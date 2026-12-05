using System.Windows;
using System.Windows.Controls;
using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Plot
{
    /// <summary>
    /// Embeddings are kept by the content they are computed from, the last three of them: going back to a view or a
    /// cohort computed before costs nothing, the Peptide/TIC view in between drops nothing, a new labelling of a guided
    /// embedding computes a new one, and the cohort key joins its values with a separator.
    /// </summary>
    public class EmbeddingCacheTests
    {
        private static ProteomicsData Conditions(int seed, params (string Condition, int Count)[] groups)
        {
            var labels = groups.SelectMany(g => Enumerable.Repeat(g.Condition, g.Count)).ToArray();
            var data = SyntheticProject.Create(labels.Length, 40, seed);
            for (int i = 0; i < labels.Length; i++)
                data.BiologicalConditionPerFile[data.RawFileNames[i]] = labels[i];
            return data;
        }

        private static ScatterPlotControl LaidOutPlot()
        {
            var plot = new ScatterPlotControl();
            plot.Measure(new Size(800, 600));
            plot.Arrange(new Rect(0, 0, 800, 600));
            plot.UpdateLayout();
            return plot;
        }

        [Fact]
        public async Task QcUmapQcUmap_ComputesTheUmapOnce()
        {
            var data = SyntheticProject.Create(20, 40, seed: 161);
            // With HVP results present, the Peptide/TIC view hands the plot a different protein list than PCA and UMAP
            // (whose filter is off by default), which used to drop the stored embedding on every visit.
            var hvp = data.ProteinQuantMatrix.Keys
                .Select((id, i) => new HvpResult { ProteinId = id, IsScored = true, IsHighlyVariable = i % 2 == 0 }).ToList();
            var (control, plot) = Sta.Run(() =>
            {
                var c = new PeptideTicControl();
                c.Measure(new Size(1400, 900));
                c.Arrange(new Rect(0, 0, 1400, 900));
                c.UpdateLayout();
                c.SetHvpResults(hvp);
                c.UpdateChart(data);
                return (c, (ScatterPlotControl)c.FindName("ScatterPlot"));
            });

            foreach (var view in new[] { "PeptideTic", "UMAP", "PeptideTic", "UMAP" })
            {
                Sta.Run(() =>
                {
                    var combo = (ComboBox)control.FindName("ViewModeComboBox");
                    combo.SelectedItem = combo.Items.OfType<ComboBoxItem>().First(i => (string)i.Tag == view);
                });
                await Sta.RunAsync(() => control.WhenChartIdleAsync());
            }

            Assert.Equal(1, Sta.Run(() => plot.UmapComputeCount));
            Assert.Equal(20, Sta.Run(() => plot.DataPoints.Count));
        }

        [Fact]
        public void GuidedUmap_NewLabelsComputeAgain_SameLabelsDoNot()
        {
            var data = SyntheticProject.Create(20, 40, seed: 162);
            Dictionary<string, CellTypePredictionResult> Labels(Func<int, string> label) =>
                data.RawFileNames.Select((r, i) => (r, i)).ToDictionary(x => x.r,
                    x => new CellTypePredictionResult { TopCellType = label(x.i), Confidence = 0.9 });
            ScatterPlotOptions Guided(Dictionary<string, CellTypePredictionResult> predictions)
            {
                var settings = DimensionReductionSettings.CreateDefaults();
                settings.UseGuidedEmbedding = true;
                return new ScatterPlotOptions { UseUmapView = true, CellTypePredictions = predictions, DimRedSettings = settings };
            }

            var counts = Sta.Run(() =>
            {
                var plot = LaidOutPlot();
                plot.UpdatePlot(data, Guided(Labels(i => i < 10 ? "T1" : "T2")));
                int first = plot.UmapComputeCount;
                // Reclassified: other labels.
                plot.UpdatePlot(data, Guided(Labels(i => i % 2 == 0 ? "T1" : "T2")));
                int afterReclassify = plot.UmapComputeCount;
                // The same labels again, in new objects.
                plot.UpdatePlot(data, Guided(Labels(i => i % 2 == 0 ? "T1" : "T2")));
                return (first, afterReclassify, plot.UmapComputeCount);
            });

            Assert.Equal(1, counts.first);
            Assert.Equal(2, counts.afterReclassify);
            Assert.Equal(2, counts.Item3);
        }

        [Fact]
        public void LastThreeCohortsAreKept()
        {
            var data = Conditions(163, ("A", 6), ("B", 6), ("C", 6));
            ScatterPlotOptions Ticked(params string[] values) => new()
            {
                UsePcaView = true,
                BioConditionPerFile = data.BiologicalConditionPerFile,
                CheckedBioConditions = new HashSet<string>(values),
                DimRedSettings = DimensionReductionSettings.CreateDefaults(),
            };

            var counts = Sta.Run(() =>
            {
                var plot = LaidOutPlot();
                plot.SetHideUnselected(true);
                var seen = new List<int>();
                foreach (var ticks in new[] { new[] { "A" }, new[] { "B" }, new[] { "C" }, new[] { "A" }, new[] { "A", "B" }, new[] { "B" }, new[] { "A" } })
                {
                    plot.UpdatePlot(data, Ticked(ticks));
                    seen.Add(plot.PcaComputeCount);
                }
                return seen;
            });

            // A, B, C computed; A again is kept; A+B is new (B, the oldest, leaves); B again is computed; A is still kept.
            Assert.Equal(new[] { 1, 2, 3, 3, 4, 5, 5 }, counts);
        }

        [Fact]
        public void CohortKey_SeparatesItsValues()
        {
            var data = Conditions(164, ("A", 4), ("AB", 4), ("BC", 4), ("C", 4));
            // One settings object for both draws, as the Explorer keeps it.
            var settings = DimensionReductionSettings.CreateDefaults();
            ScatterPlotOptions Ticked(params string[] values) => new()
            {
                UsePcaView = true,
                BioConditionPerFile = data.BiologicalConditionPerFile,
                CheckedBioConditions = new HashSet<string>(values),
                DimRedSettings = settings,
            };

            var (computes, cohort) = Sta.Run(() =>
            {
                var plot = LaidOutPlot();
                plot.SetHideUnselected(true);
                plot.UpdatePlot(data, Ticked("A", "BC"));
                // Joined without a separator both read "ABC"; the cells are different ones.
                plot.UpdatePlot(data, Ticked("AB", "C"));
                return (plot.PcaComputeCount, plot.DataPoints.Where(p => p.Visual?.Visibility == Visibility.Visible)
                    .Select(p => p.BiologicalCondition).Distinct().OrderBy(c => c).ToList());
            });

            Assert.Equal(2, computes);
            Assert.Equal(new[] { "AB", "C" }, cohort);
            Assert.NotEqual(EmbeddingEngine.CohortKey(Ticked("A", "BC"), true), EmbeddingEngine.CohortKey(Ticked("AB", "C"), true));
        }

        [Fact]
        public void LassoOutline_BelongsToTheLayoutItWasDrawnOn_EvenWhenALayoutComesBackFromTheCache()
        {
            var data = Conditions(165, ("A", 15), ("B", 15));
            var settings = DimensionReductionSettings.CreateDefaults();
            ScatterPlotOptions Ticked(params string[] values) => new()
            {
                UseUmapView = true,
                BioConditionPerFile = data.BiologicalConditionPerFile,
                CheckedBioConditions = new HashSet<string>(values),
                DimRedSettings = settings,
            };
            static List<Point> BoxAround(DataPoint p) => new()
            {
                new(p.XScreen - 30, p.YScreen - 30), new(p.XScreen + 30, p.YScreen - 30),
                new(p.XScreen + 30, p.YScreen + 30), new(p.XScreen - 30, p.YScreen + 30),
            };

            var (onDrawnLayout, onOtherLayout, backOnDrawn, computes) = Sta.Run(() =>
            {
                var plot = LaidOutPlot();
                plot.SetHideUnselected(true);
                plot.UpdatePlot(data, Ticked("A", "B"));                       // layout 1 (30 cells)
                plot.UpdatePlot(data, Ticked("A"));                            // layout 2 (15 cells)
                plot.SelectByLasso(BoxAround(plot.DataPoints.First(p => p.Visual?.Visibility == Visibility.Visible)));
                bool drawn = plot.IsLassoOutlineShown;
                plot.UpdatePlot(data, Ticked("A", "B"));                       // layout 1 again, from the cache
                bool other = plot.IsLassoOutlineShown;
                plot.UpdatePlot(data, Ticked("A"));                            // layout 2 again, from the cache
                return (drawn, other, plot.IsLassoOutlineShown, plot.UmapComputeCount);
            });

            Assert.Equal(2, computes);
            Assert.True(onDrawnLayout);
            Assert.False(onOtherLayout);
            Assert.True(backOnDrawn);
        }
    }
}
