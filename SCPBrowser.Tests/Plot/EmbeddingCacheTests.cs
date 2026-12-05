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
    /// embedding computes a new one, and the cohort key joins its values with a separator. The key holds the protein
    /// column order, data changed in place is read again once the caches are invalidated, and a layout reused under
    /// new labels shows the label purity of those labels.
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

        /// <summary>The same runs, quantities and conditions in a new object, the protein columns optionally reversed.</summary>
        private static ProteomicsData Copy(ProteomicsData source, bool reverseColumns = false)
        {
            var copy = new ProteomicsData
            {
                RawFileNames = source.RawFileNames.ToList(),
                PeptideCountPerFile = new(source.PeptideCountPerFile),
                ProteinCountPerFile = new(source.ProteinCountPerFile),
                TotalIonCurrentPerFile = new(source.TotalIonCurrentPerFile),
                TargetProteinRatioPerFile = new(source.TargetProteinRatioPerFile),
                BiologicalConditionPerFile = new(source.BiologicalConditionPerFile),
                TotalRawFiles = source.TotalRawFiles,
                TotalProteinGroups = source.TotalProteinGroups,
            };
            var columns = source.ProteinQuantMatrix.ToList();
            if (reverseColumns) columns.Reverse();
            foreach (var (protein, row) in columns)
                copy.ProteinQuantMatrix[protein] = new Dictionary<string, double>(row);
            return copy;
        }

        private static List<(string Run, double X, double Y)> Shown(ScatterPlotControl plot) =>
            plot.DataPoints.Select(p => (p.RunName, p.XData, p.YData)).OrderBy(p => p.RunName, StringComparer.Ordinal).ToList();

        private static ScatterPlotOptions Pca(DimensionReductionSettings settings) =>
            new() { UsePcaView = true, DimRedSettings = settings };

        [Fact]
        public void ProteinColumnOrder_IsInTheKey_SoReorderedColumnsAreComputedAfresh()
        {
            // Four runs, two proteins of equal spread at right angles once centred: which split the one component
            // shows depends on the order the columns come in.
            static ProteomicsData TwoProteins(bool pFirst)
            {
                var data = new ProteomicsData();
                foreach (var run in new[] { "r1", "r2", "r3", "r4" })
                {
                    data.RawFileNames.Add(run);
                    data.PeptideCountPerFile[run] = 100;
                    data.ProteinCountPerFile[run] = 2;
                }
                var p = new Dictionary<string, double> { ["r1"] = 1, ["r2"] = 1, ["r3"] = 3, ["r4"] = 3 };
                var q = new Dictionary<string, double> { ["r1"] = 1, ["r2"] = 3, ["r3"] = 1, ["r4"] = 3 };
                if (pFirst) { data.ProteinQuantMatrix["P"] = p; data.ProteinQuantMatrix["Q"] = q; }
                else { data.ProteinQuantMatrix["Q"] = q; data.ProteinQuantMatrix["P"] = p; }
                return data;
            }
            var settings = DimensionReductionSettings.CreateDefaults();
            Assert.NotEqual(EmbeddingEngine.ContentKey(TwoProteins(true), Pca(settings), null, false),
                EmbeddingEngine.ContentKey(TwoProteins(false), Pca(settings), null, false));

            // The same through the plot: a matrix with its columns reversed is not served the layout of the original.
            var data = SyntheticProject.Create(20, 40, seed: 166);
            var reversed = Copy(data, reverseColumns: true);
            var (computes, shown, fresh) = Sta.Run(() =>
            {
                var plot = LaidOutPlot();
                plot.UpdatePlot(data, Pca(settings));
                plot.UpdatePlot(reversed, Pca(settings));
                var freshPlot = LaidOutPlot();
                freshPlot.UpdatePlot(Copy(reversed), Pca(settings));
                return (plot.PcaComputeCount, Shown(plot), Shown(freshPlot));
            });
            Assert.Equal(2, computes);
            Assert.Equal(fresh, shown);
        }

        [Fact]
        public void DataChangedInPlace_IsReadAgainAfterInvalidation_SoItsOldValuesKeepTheirOwnLayout()
        {
            var data = SyntheticProject.Create(20, 40, seed: 167);
            var original = Copy(data);
            var settings = DimensionReductionSettings.CreateDefaults();
            var (computes, first, changed, shownForOriginal) = Sta.Run(() =>
            {
                var plot = LaidOutPlot();
                plot.UpdatePlot(data, Pca(settings));
                var firstShown = Shown(plot);
                // One protein's abundance changed in place, same runs and proteins; the caller says so.
                foreach (var run in data.RawFileNames.Take(10))
                    data.ProteinQuantMatrix["P000"][run] *= 50;
                plot.InvalidateCaches();
                plot.UpdatePlot(data, Pca(settings));
                var changedShown = Shown(plot);
                // The old values again, in a new object: their own layout, not the one of the changed values.
                plot.UpdatePlot(original, Pca(settings));
                return (plot.PcaComputeCount, firstShown, changedShown, Shown(plot));
            });
            Assert.Equal(3, computes);
            Assert.NotEqual(first, changed);
            Assert.Equal(first, shownForOriginal);
        }

        [Fact]
        public void UnguidedUmapReusedUnderNewLabels_ShowsThePurityOfTheNewLabels()
        {
            var data = SyntheticProject.Create(30, 40, seed: 168);
            var settings = DimensionReductionSettings.CreateDefaults();
            Dictionary<string, CellTypePredictionResult> Labels(Func<int, string> label) =>
                data.RawFileNames.Select((r, i) => (r, i)).ToDictionary(x => x.r,
                    x => new CellTypePredictionResult { TopCellType = label(x.i), Confidence = 0.9 });
            ScatterPlotOptions Umap(Dictionary<string, CellTypePredictionResult> predictions) =>
                new() { UseUmapView = true, CellTypePredictions = predictions, DimRedSettings = settings };

            var (computes, first, shown, fresh) = Sta.Run(() =>
            {
                var plot = LaidOutPlot();
                plot.UpdatePlot(data, Umap(Labels(_ => "T1")));
                double? firstPurity = plot.LabelPurity;
                // The same quantities in a new object, reclassified; grey dots shown, so the layout is the same one.
                plot.UpdatePlot(Copy(data), Umap(Labels(i => i % 2 == 0 ? "T1" : "T2")));
                var freshPlot = LaidOutPlot();
                freshPlot.UpdatePlot(Copy(data), Umap(Labels(i => i % 2 == 0 ? "T1" : "T2")));
                return (plot.UmapComputeCount, firstPurity, plot.LabelPurity, freshPlot.LabelPurity);
            });
            Assert.Equal(1, computes);
            Assert.NotNull(fresh);
            Assert.NotEqual(first, fresh);
            Assert.Equal(fresh, shown);
        }
    }
}
