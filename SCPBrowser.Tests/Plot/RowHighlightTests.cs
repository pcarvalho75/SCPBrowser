using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using SCPBrowser.Controls;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Plot
{
    /// <summary>
    /// A row clicked in the Selected Points grid rings its point on the overlay: the selection and the colour of every
    /// point stay as they were, the ring follows its run through a redraw, and it goes when other data is drawn.
    /// </summary>
    public class RowHighlightTests
    {
        private static byte[] Pixels(Canvas canvas, out int width)
        {
            width = (int)canvas.ActualWidth;
            var bitmap = new RenderTargetBitmap(width, (int)canvas.ActualHeight, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(canvas);
            var pixels = new byte[width * (int)canvas.ActualHeight * 4];
            bitmap.CopyPixels(pixels, width * 4, 0);
            return pixels;
        }

        private static List<(string Run, Color Fill, Color Stroke, double Opacity, bool Hidden, bool Selected)> Looks(ScatterPlotControl plot) =>
            plot.DataPoints.Select(p => (p.RunName, p.FillColor, p.StrokeColor, p.Opacity, p.IsHidden, p.IsSelected)).ToList();

        [Fact]
        public async Task ClickingAGridRow_RingsItsPoint_AndChangesNoOtherPointOrTheSelection()
        {
            var data = SyntheticProject.Create(20, 10, seed: 241);
            for (int i = 0; i < data.RawFileNames.Count; i++)
                data.BiologicalConditionPerFile[data.RawFileNames[i]] = i < 10 ? "A" : "B";
            var (control, plot) = Sta.Run(() =>
            {
                var c = new PeptideTicControl();
                c.Measure(new Size(1400, 900));
                c.Arrange(new Rect(0, 0, 1400, 900));
                c.UpdateLayout();
                c.EnableBioConditionClassification(true);
                c.UpdateChart(data);
                var colour = (ComboBox)c.FindName("ColorModeComboBox");
                colour.SelectedItem = colour.Items.OfType<ComboBoxItem>().First(i => (string)i.Tag == "BioCondition");
                return (c, (ScatterPlotControl)c.FindName("ScatterPlot"));
            });
            await Sta.RunAsync(() => control.WhenChartIdleAsync());
            Sta.WaitForIdle();

            var result = Sta.Run(() =>
            {
                var canvas = (Canvas)plot.FindName("PlotCanvas");
                var grid = (DataGrid)((SelectedPointsGridControl)control.FindName("SelectedPointsGridPanel")).FindName("SelectedPointsGrid");
                int rowsBefore = grid.Items.Count;
                var looksBefore = Looks(plot);
                var before = Pixels(canvas, out int width);

                // The user clicks the row of one run.
                var row = grid.Items.OfType<SelectedPointData>().Skip(4).First();
                grid.SelectedItem = row;
                plot.UpdateLayout();
                var after = Pixels(canvas, out _);
                var point = plot.DataPoints.Single(p => p.RunName == row.RunName);

                int outside = 0, around = 0;
                for (int i = 0; i < before.Length; i += 4)
                {
                    if (before[i] == after[i] && before[i + 1] == after[i + 1] && before[i + 2] == after[i + 2] && before[i + 3] == after[i + 3])
                        continue;
                    int x = (i / 4) % width, y = (i / 4) / width;
                    if (Math.Abs(x - point.XScreen) <= 11 && Math.Abs(y - point.YScreen) <= 11) around++;
                    else outside++;
                }
                return (Run: row.RunName, Highlighted: plot.HighlightedRuns.ToList(), RowsBefore: rowsBefore, RowsAfter: grid.Items.Count,
                    LooksBefore: looksBefore, LooksAfter: Looks(plot), Outside: outside, Around: around);
            });

            Assert.True(result.RowsBefore > 0);
            Assert.Equal(new[] { result.Run }, result.Highlighted);
            Assert.Equal(result.RowsBefore, result.RowsAfter);
            Assert.Equal(result.LooksBefore, result.LooksAfter);
            Assert.Equal(0, result.Outside);
            Assert.True(result.Around > 0, "the ring is drawn around the clicked run's point");
        }

        [Fact]
        public async Task RingedPointHiddenInPlace_LosesItsRing_AndGetsItBackWhenShownAgain()
        {
            var data = SyntheticProject.Create(20, 10, seed: 244);
            for (int i = 0; i < data.RawFileNames.Count; i++)
                data.BiologicalConditionPerFile[data.RawFileNames[i]] = i < 10 ? "A" : "B";
            var (control, plot) = Sta.Run(() =>
            {
                var c = new PeptideTicControl();
                c.Measure(new Size(1400, 900));
                c.Arrange(new Rect(0, 0, 1400, 900));
                c.UpdateLayout();
                c.EnableBioConditionClassification(true);
                c.UpdateChart(data);
                var colour = (ComboBox)c.FindName("ColorModeComboBox");
                colour.SelectedItem = colour.Items.OfType<ComboBoxItem>().First(i => (string)i.Tag == "BioCondition");
                ((CheckBox)c.FindName("HideGreyDotsCheckBox")).IsChecked = true;
                return (c, (ScatterPlotControl)c.FindName("ScatterPlot"));
            });
            await Sta.RunAsync(() => control.WhenChartIdleAsync());
            Sta.WaitForIdle();

            // A row of condition A is clicked: its point is ringed.
            string run = Sta.Run(() =>
            {
                var grid = (DataGrid)((SelectedPointsGridControl)control.FindName("SelectedPointsGridPanel")).FindName("SelectedPointsGrid");
                var row = grid.Items.OfType<SelectedPointData>().First(r => r.BiologicalCondition == "A");
                grid.SelectedItem = row;
                return row.RunName;
            });
            void SetA(bool ticked) => ((Panel)control.FindName("BioConditionCheckboxes")).Children.OfType<CheckBox>()
                .First(b => (string)b.Tag == "A").IsChecked = ticked;
            (bool RingShown, int OrangePixels, bool PointHidden) Look() => Sta.Run(() =>
            {
                plot.UpdateLayout();
                var canvas = (Canvas)plot.FindName("PlotCanvas");
                var overlay = canvas.Children.OfType<Canvas>().Single();
                var point = plot.DataPoints.Single(p => p.RunName == run);
                bool shown = overlay.Children.OfType<Ellipse>().Any(e => e.Width == 18 && e.StrokeThickness == 2 && e.Visibility == Visibility.Visible);
                var pixels = Pixels(canvas, out int width);
                int orange = 0;
                for (int i = 0; i < pixels.Length; i += 4)
                {
                    int x = (i / 4) % width, y = (i / 4) / width;
                    if (Math.Abs(x - point.XScreen) > 11 || Math.Abs(y - point.YScreen) > 11) continue;
                    int b = pixels[i], g = pixels[i + 1], r = pixels[i + 2];
                    if (Math.Abs(r - 232) < 30 && Math.Abs(g - 89) < 40 && b < 60) orange++;
                }
                return (shown, orange, point.IsHidden);
            });

            var ringed = Look();
            // Condition A is unticked while grey dots are hidden: the point is hidden in place, and so is its ring.
            Sta.Run(() => SetA(false));
            await Sta.RunAsync(() => control.WhenChartIdleAsync());
            Sta.WaitForIdle();
            var hidden = Look();
            // Ticked again: the point and its ring are back.
            Sta.Run(() => SetA(true));
            await Sta.RunAsync(() => control.WhenChartIdleAsync());
            Sta.WaitForIdle();
            var back = Look();

            Assert.True(ringed.RingShown);
            Assert.True(ringed.OrangePixels > 0);
            Assert.True(hidden.PointHidden);
            Assert.False(hidden.RingShown);
            Assert.Equal(0, hidden.OrangePixels);
            Assert.False(back.PointHidden);
            Assert.True(back.RingShown);
            Assert.True(back.OrangePixels > 0);
        }

        [Fact]
        public void Ring_FollowsItsRunThroughARedraw_AndGoesWithOtherData()
        {
            var data = SyntheticProject.Create(20, 10, seed: 242);
            var plot = Sta.Run(() =>
            {
                var p = new ScatterPlotControl();
                p.Measure(new Size(800, 600));
                p.Arrange(new Rect(0, 0, 800, 600));
                p.UpdateLayout();
                p.UpdatePlot(data, new ScatterPlotOptions { UseLogLog = true });
                return p;
            });
            string run = data.RawFileNames[6];
            int redraws = Sta.Run(() =>
            {
                plot.HighlightPoints(new List<string> { run });
                int count = plot.RedrawCount;
                plot.Measure(new Size(1000, 700));
                plot.Arrange(new Rect(0, 0, 1000, 700));
                plot.UpdateLayout();
                return count;
            });
            Eventually.Until(() => plot.RedrawCount > redraws, "the redraw at the new size");

            var (ringCentre, pointCentre, afterOtherData) = Sta.Run(() =>
            {
                var overlay = ((Canvas)plot.FindName("PlotCanvas")).Children.OfType<Canvas>().Single();
                var ring = overlay.Children.OfType<Ellipse>().Single(e => e.StrokeThickness == 2 && e.Visibility == Visibility.Visible && e.Width == 18);
                var centre = new Point(Canvas.GetLeft(ring) + ring.Width / 2, Canvas.GetTop(ring) + ring.Height / 2);
                var point = plot.DataPoints.Single(p => p.RunName == run);
                plot.UpdatePlot(SyntheticProject.Create(20, 10, seed: 243), new ScatterPlotOptions { UseLogLog = true });
                return (centre, new Point(point.XScreen, point.YScreen), plot.HighlightedRuns.Count);
            });

            Assert.Equal(pointCentre.X, ringCentre.X, 6);
            Assert.Equal(pointCentre.Y, ringCentre.Y, 6);
            Assert.Equal(0, afterOtherData);
        }
    }
}
