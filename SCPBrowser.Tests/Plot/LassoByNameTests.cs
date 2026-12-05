using System.Windows;
using System.Windows.Controls;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Plot
{
    /// <summary>
    /// A lasso is kept as the run names it selected and the axes it was drawn on: switching view keeps the same cells
    /// selected and hides the outline, switching back shows the outline again, and new data clears it.
    /// </summary>
    [Collection(UmapCollection.Name)]
    public class LassoByNameTests
    {
        private sealed class Explorer
        {
            public PeptideTicControl Control = null!;
            public ScatterPlotControl Plot = null!;
        }

        private static Task Idle(Explorer e) => Sta.RunAsync(() => e.Control.WhenChartIdleAsync());

        private static void SetView(Explorer e, string tag)
        {
            var view = (ComboBox)e.Control.FindName("ViewModeComboBox");
            view.SelectedItem = view.Items.OfType<ComboBoxItem>().First(i => (string)i.Tag == tag);
        }

        private static List<string> SelectedNames(Explorer e) =>
            e.Plot.DataPoints.Where(p => p.IsSelected).Select(p => p.RunName).OrderBy(n => n, StringComparer.Ordinal).ToList();

        /// <summary>A screen rectangle around the first ten runs of the Peptide/TIC view (they sit lowest and leftmost).</summary>
        private static List<Point> AroundFirstTen(ScatterPlotControl plot)
        {
            var byName = plot.DataPoints.ToDictionary(p => p.RunName);
            var firstTen = Enumerable.Range(0, 10).Select(i => byName[$"run{i:D2}"]).ToList();
            var eleventh = byName["run10"];
            double left = firstTen.Min(p => p.XScreen) - 4;
            double right = (firstTen.Max(p => p.XScreen) + eleventh.XScreen) / 2;
            double top = firstTen.Min(p => p.YScreen) - 4;
            double bottom = firstTen.Max(p => p.YScreen) + 4;
            return new List<Point> { new(left, top), new(right, top), new(right, bottom), new(left, bottom) };
        }

        [Fact]
        public async Task LassoTenCellsInQc_SwitchToUmapAndBack_SameTenNamesSelected()
        {
            var explorer = Sta.Run(() =>
            {
                var control = new PeptideTicControl();
                control.Measure(new Size(1400, 900));
                control.Arrange(new Rect(0, 0, 1400, 900));
                control.UpdateLayout();
                control.UpdateChart(SyntheticProject.Create(20, 40, seed: 61));
                return new Explorer { Control = control, Plot = (ScatterPlotControl)control.FindName("ScatterPlot") };
            });
            await Idle(explorer);

            var expected = Enumerable.Range(0, 10).Select(i => $"run{i:D2}").ToList();
            var (lassoed, selectedQc, outlineQc) = Sta.Run(() =>
            {
                explorer.Plot.SelectByLasso(AroundFirstTen(explorer.Plot));
                return (explorer.Plot.LassoRunNames!.OrderBy(n => n, StringComparer.Ordinal).ToList(),
                    SelectedNames(explorer), explorer.Plot.IsLassoOutlineShown);
            });
            Assert.Equal(expected, lassoed);
            Assert.Equal(expected, selectedQc);
            Assert.True(outlineQc);

            Sta.Run(() => SetView(explorer, "UMAP"));
            await Idle(explorer);
            var (selectedUmap, outlineUmap, points) =
                Sta.Run(() => (SelectedNames(explorer), explorer.Plot.IsLassoOutlineShown, explorer.Plot.DataPoints.Count));
            Assert.Equal(20, points);
            Assert.Equal(expected, selectedUmap);
            Assert.False(outlineUmap);

            Sta.Run(() => SetView(explorer, "PeptideTic"));
            await Idle(explorer);
            var (selectedBack, outlineBack) = Sta.Run(() => (SelectedNames(explorer), explorer.Plot.IsLassoOutlineShown));
            Assert.Equal(expected, selectedBack);
            Assert.True(outlineBack);
        }

        [Fact]
        public async Task NewData_ClearsTheLasso()
        {
            var explorer = Sta.Run(() =>
            {
                var control = new PeptideTicControl();
                control.Measure(new Size(1400, 900));
                control.Arrange(new Rect(0, 0, 1400, 900));
                control.UpdateLayout();
                control.UpdateChart(SyntheticProject.Create(20, 40, seed: 62));
                return new Explorer { Control = control, Plot = (ScatterPlotControl)control.FindName("ScatterPlot") };
            });
            await Idle(explorer);
            Sta.Run(() => explorer.Plot.SelectByLasso(AroundFirstTen(explorer.Plot)));
            Assert.NotNull(Sta.Run(() => explorer.Plot.LassoRunNames));

            // Opening another project hands the Explorer its data this way.
            Sta.Run(() => explorer.Control.UpdateChart(SyntheticProject.Create(20, 40, seed: 63)));
            await Idle(explorer);

            var (lasso, selected, outline) = Sta.Run(() => (explorer.Plot.LassoRunNames,
                explorer.Plot.DataPoints.Count(p => p.IsSelected), explorer.Plot.IsLassoOutlineShown));
            Assert.Null(lasso);
            Assert.Equal(20, selected);
            Assert.False(outline);
        }

        [Fact]
        public void ClickOnAPointInAnotherView_KeepsTheOutlineHidden()
        {
            var data = SyntheticProject.Create(20, 40, seed: 64);
            var plot = Sta.Run(() =>
            {
                var p = new ScatterPlotControl();
                p.Measure(new Size(800, 600));
                p.Arrange(new Rect(0, 0, 800, 600));
                p.UpdateLayout();
                p.UpdatePlot(data, new ScatterPlotOptions { UseLogLog = true });
                p.SelectByLasso(AroundFirstTen(p));
                return p;
            });
            PlotDrawing.Draw(plot, data, new ScatterPlotOptions { UseUmapView = true });
            var (outlineAfterSwitch, outlineAfterClick, selected) = Sta.Run(() =>
            {
                bool afterSwitch = plot.IsLassoOutlineShown;

                // A click on a dot of the UMAP: the path a mouse click takes once it lands on a point.
                var dot = plot.DataPoints.First(p => p.IsSelected);
                typeof(ScatterPlotControl)
                    .GetMethod("TryActivatePoint", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                    .Invoke(plot, new object[] { new Point(dot.XScreen, dot.YScreen) });

                return (afterSwitch, plot.IsLassoOutlineShown, plot.DataPoints.Count(p => p.IsSelected));
            });

            Assert.False(outlineAfterSwitch);
            Assert.False(outlineAfterClick);
            Assert.Equal(10, selected);
        }

        [Fact]
        public async Task OpeningAnotherProject_ForgetsTheLasso_EvenWithoutNewData()
        {
            var explorer = Sta.Run(() =>
            {
                var control = new PeptideTicControl();
                control.Measure(new Size(1400, 900));
                control.Arrange(new Rect(0, 0, 1400, 900));
                control.UpdateLayout();
                control.UpdateChart(SyntheticProject.Create(20, 40, seed: 65));
                return new Explorer { Control = control, Plot = (ScatterPlotControl)control.FindName("ScatterPlot") };
            });
            await Idle(explorer);
            Sta.Run(() => explorer.Plot.SelectByLasso(AroundFirstTen(explorer.Plot)));

            // Opening a project without imports: MainWindow resets the Explorer and sends no data at all.
            Sta.Run(() => explorer.Control.ResetForNewProject());

            var (lasso, outline) = Sta.Run(() => (explorer.Plot.LassoRunNames, explorer.Plot.IsLassoOutlineShown));
            Assert.Null(lasso);
            Assert.False(outline);
        }
    }
}
