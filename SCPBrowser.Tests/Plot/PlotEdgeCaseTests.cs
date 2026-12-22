using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Plot
{
    /// <summary>
    /// The Explorer's plot where it used to go wrong at the edges: one run or runs with equal values are drawn, on screen
    /// and in the SVG; the tooltip sits beside its point and inside the plot; a grey dot follows Hide Grey Dots whatever
    /// made it grey; a lasso broken off leaves no outline and no selection behind.
    /// </summary>
    public class PlotEdgeCaseTests
    {
        private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

        private static ScatterPlotControl Plot(ProteomicsData data, ScatterPlotOptions options, double width = 800, double height = 600)
        {
            var plot = new ScatterPlotControl();
            plot.Measure(new Size(width, height));
            plot.Arrange(new Rect(0, 0, width, height));
            plot.UpdateLayout();
            plot.UpdatePlot(data, options);
            plot.UpdateLayout();
            return plot;
        }

        private static ProteomicsData Runs(params (int Peptides, double Tic)[] runs)
        {
            var data = SyntheticProject.Create(runs.Length, 5, seed: 731);
            for (int i = 0; i < runs.Length; i++)
            {
                data.PeptideCountPerFile[data.RawFileNames[i]] = runs[i].Peptides;
                data.TotalIonCurrentPerFile[data.RawFileNames[i]] = runs[i].Tic;
            }
            return data;
        }

        public static TheoryData<string, bool> EqualValues
        {
            get
            {
                var cases = new TheoryData<string, bool>();
                foreach (string name in new[] { "one run", "equal runs", "equal peptides", "no peptide", "TIC below 1" })
                    foreach (bool logLog in new[] { true, false })
                        cases.Add(name, logLog);
                return cases;
            }
        }

        [Theory]
        [MemberData(nameof(EqualValues))]
        public void RunsWithoutASpreadAreDrawnInsideTheAxes(string name, bool logLog)
        {
            var data = name switch
            {
                "one run" => Runs((1200, 3e8)),
                "equal runs" => Runs((1200, 3e8), (1200, 3e8)),
                "equal peptides" => Runs((1200, 1e8), (1200, 3e8)),
                "no peptide" => Runs((0, 1e8), (0, 3e8)),
                _ => Runs((1200, 0.1), (1500, 0.5)),
            };

            var (points, labels, svg, minX, maxX, minY, maxY, png) = Sta.Run(() =>
            {
                var plot = Plot(data, new ScatterPlotOptions { UseLogLog = logLog });
                var canvas = (Canvas)plot.FindName("PlotCanvas");
                var renderer = (PlotRenderer)typeof(ScatterPlotControl).GetField("_plotRenderer", Private)!.GetValue(plot)!;
                return (plot.VisiblePoints.Select(p => new Point(p.XScreen, p.YScreen)).ToList(),
                    canvas.Children.OfType<TextBlock>().Select(t => t.Text).ToList(), plot.BuildExportSvg()!,
                    renderer.MinX, renderer.MaxX, renderer.MinY, renderer.MaxY,
                    Renders.Save(plot, $"edge_{name.Replace(' ', '_')}_{(logLog ? "log" : "linear")}", 800, 600));
            });

            Assert.Equal(data.RawFileNames.Count, points.Count);
            Assert.True(minX < maxX && minY < maxY, $"axes did not rise: X=[{minX}, {maxX}], Y=[{minY}, {maxY}]");
            Assert.All(points, p => Assert.True(p.X is >= 80 and <= 780 && p.Y is >= 20 and <= 540, $"drawn at {p}"));
            Assert.DoesNotContain("NaN", svg);
            Assert.DoesNotContain("∞", svg);
            Assert.DoesNotContain(labels, text => text.Contains("NaN") || text.Contains('∞'));
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void AxesRiseAndCoverTheRunsDrawn_NotTheOnesLeftOut(bool logLog)
        {
            // The run without a total intensity is not drawn, so its peptide count shapes no axis.
            var data = Runs((1000, 1e8), (2000, 3e8), (50_000, 0));
            var (minX, maxX, minY, maxY, count) = Sta.Run(() =>
            {
                var plot = Plot(data, new ScatterPlotOptions { UseLogLog = logLog });
                var renderer = (PlotRenderer)typeof(ScatterPlotControl).GetField("_plotRenderer", Private)!.GetValue(plot)!;
                return (renderer.MinX, renderer.MaxX, renderer.MinY, renderer.MaxY, plot.VisiblePoints.Count);
            });

            Assert.Equal(2, count);
            Assert.Equal(logLog ? (3.0, Math.Log10(2000), 8.0, Math.Log10(3e8)) : (1000, 2000, 1e8, 3e8), (minX, maxX, minY, maxY));
        }

        private static (Rect Tooltip, Point Dot, Size Plot) Hover(ScatterPlotControl plot, DataPoint point)
        {
            typeof(ScatterPlotControl).GetMethod("ShowHoverEffectAndTooltip", Private)!.Invoke(plot, [point, new Point(point.XScreen, point.YScreen)]);
            plot.UpdateLayout();
            var tooltip = (FrameworkElement)plot.FindName("TooltipBorder");
            var canvas = (FrameworkElement)plot.FindName("PlotCanvas");
            Point at = tooltip.TranslatePoint(new Point(0, 0), canvas);
            return (new Rect(at, new Size(tooltip.ActualWidth, tooltip.ActualHeight)), new Point(point.XScreen, point.YScreen), new Size(canvas.ActualWidth, canvas.ActualHeight));
        }

        [Fact]
        public void TheTooltipSitsBesideItsPointAndInsideThePlot()
        {
            // Runs at the four corners of the axes and one in the middle.
            var data = Runs((1000, 1e8), (1000, 9e8), (9000, 1e8), (9000, 9e8), (5000, 5e8));
            var hovers = Sta.Run(() =>
            {
                var plot = Plot(data, new ScatterPlotOptions { UseLogLog = false });
                var seen = plot.DataPoints.Select(p => (p.RunName, Hover: Hover(plot, p))).ToList();
                Renders.Save(plot, "tooltip_middle", 800, 600);
                return seen;
            });

            Assert.All(hovers, h =>
            {
                var (tooltip, dot, plot) = h.Hover;
                Assert.True(tooltip.Width > 50 && tooltip.Left >= 0 && tooltip.Top >= 0 && tooltip.Right <= plot.Width && tooltip.Bottom <= plot.Height,
                    $"{h.RunName}: tooltip at {tooltip} in a plot of {plot}");
                Assert.False(tooltip.Contains(dot), $"{h.RunName}: tooltip at {tooltip} covers the point at {dot}");
                double beside = Math.Min(Math.Abs(tooltip.Left - dot.X), Math.Abs(tooltip.Right - dot.X));
                Assert.InRange(beside, 1, 20);
            });
        }

        [Fact]
        public void ATooltipTallerThanTheRoomBelowMovesUp_AndOneTallerThanThePlotStartsAtItsTop()
        {
            var data = Runs((1000, 1e8), (9000, 9e8));
            data.BiologicalConditionPerFile[data.RawFileNames[0]] = string.Join("\n", Enumerable.Repeat("line", 12));
            data.BiologicalConditionPerFile[data.RawFileNames[1]] = string.Join("\n", Enumerable.Repeat("line", 80));
            var (low, tall) = Sta.Run(() =>
            {
                var plot = Plot(data, new ScatterPlotOptions { UseLogLog = false, BioConditionPerFile = data.BiologicalConditionPerFile });
                return (Hover(plot, plot.DataPoints[0]), Hover(plot, plot.DataPoints[1]));
            });

            Assert.True(low.Tooltip.Bottom <= low.Plot.Height && low.Tooltip.Top > 0, $"tooltip at {low.Tooltip}");
            Assert.True(tall.Tooltip.Height > tall.Plot.Height);
            Assert.Equal(0, tall.Tooltip.Top);
        }

        [Fact]
        public void ADotExcludedByHandFollowsHideGreyDots()
        {
            var data = SyntheticProject.Create(6, 5, seed: 732);
            var (hidden, shownAgain, drawnHidden, shownAfterThat) = Sta.Run(() =>
            {
                var options = new ScatterPlotOptions
                {
                    ExcludedByHandRuns = ["run02"], BioConditionPerFile = data.RawFileNames.ToDictionary(r => r, r => r == "run04" ? "B" : "A"),
                    CheckedBioConditions = ["A"],
                };
                var plot = Plot(data, options);
                List<string> Hidden() => plot.DataPoints.Where(p => p.IsHidden).Select(p => p.RunName).ToList();
                plot.SetHideUnselected(true);
                var a = Hidden();
                plot.SetHideUnselected(false);
                var b = Hidden();
                plot.SetHideUnselected(true);
                plot.UpdatePlot(data, options);   // drawn with the dots hidden, then shown
                var c = Hidden();
                plot.SetHideUnselected(false);
                return (a, b, c, Hidden());
            });

            Assert.Equal(new[] { "run02", "run04" }, hidden);
            Assert.Empty(shownAgain);
            Assert.Equal(new[] { "run02", "run04" }, drawnHidden);
            Assert.Empty(shownAfterThat);
        }

        /// <summary>The Exclusion Reason column of the Explorer after a load whose project holds these reasons.</summary>
        private static async Task<Dictionary<string, string>> ReasonsAsync(double cutoff, double ratio, Dictionary<string, string> stored)
        {
            var data = SyntheticProject.Create(6, 5, seed: 736);
            data.TargetProteinRatioPerFile["run05"] = ratio;
            var control = Sta.Run(() =>
            {
                var saved = System.Globalization.CultureInfo.CurrentCulture;
                System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.InvariantCulture;
                try
                {
                    var c = new PeptideTicControl();
                    c.Measure(new Size(1400, 900));
                    c.Arrange(new Rect(0, 0, 1400, 900));
                    c.UpdateLayout();
                    c.SetContaminantRatioExcludedRuns(["run05"]);
                    c.RestoreContaminantCutoff(cutoff);
                    c.SetExcludedRuns(stored);
                    c.UpdateChart(data);
                    return c;
                }
                finally { System.Globalization.CultureInfo.CurrentCulture = saved; }
            });
            await Sta.RunAsync(() => control.WhenChartIdleAsync());
            return Sta.Run(() => ((DataGrid)control.FindName("ExcludedRunsGrid")).Items.OfType<SelectedPointData>().ToDictionary(r => r.RunName, r => r.ExclusionReason));
        }

        [Fact]
        public async Task AnExcludedRunSaysTheReasonTheProjectHolds()
        {
            var reasons = await ReasonsAsync(0.3, 0.5, new Dictionary<string, string>
            {
                ["run01"] = "cellenONE QC: discarded", ["run02"] = DataFilterService.ExcludedByHandReason, ["run03"] = "",
            });

            Assert.Equal("Excluded: cellenONE QC: discarded", reasons["run01"]);
            Assert.Equal("Excluded by hand", reasons["run02"]);
            Assert.Equal("Excluded by hand", reasons["run03"]);   // excluded before reasons were recorded
        }

        [Theory]
        [InlineData(0.30, 0.5, "Contaminant ratio 50.0% > 30% cutoff")]
        [InlineData(0.306, 0.309, "Contaminant ratio 30.9% > 30.6% cutoff")]
        [InlineData(0.296, 0.298, "Contaminant ratio 29.8% > 29.6% cutoff")]
        [InlineData(0.2503, 0.25034, "Contaminant ratio 25.034% > 25.03% cutoff")]
        public async Task TheRatioShownIsAboveTheCutoffShown(double cutoff, double ratio, string expected)
        {
            Assert.Equal(expected, (await ReasonsAsync(cutoff, ratio, []))["run05"]);
        }

        [Fact]
        public void HoverTooltipStatesStoredExclusionReasonOnceAndHandlesNonFiniteRatio()
        {
            var data = SyntheticProject.Create(6, 5, seed: 737);
            data.TargetProteinRatioPerFile["run03"] = 0.309;
            data.TargetProteinRatioPerFile["run04"] = double.NaN;

            var (qcTip, handTip, contamTip, ptBrTip, nanTip) = Sta.Run(() =>
            {
                var saved = System.Globalization.CultureInfo.CurrentCulture;
                try
                {
                    System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.InvariantCulture;
                    var options = new ScatterPlotOptions
                    {
                        ExcludedByHandRuns = ["run01", "run02"],
                        ExclusionReasons = new Dictionary<string, string>
                        {
                            ["run01"] = "cellenONE QC: discarded",
                            ["run02"] = DataFilterService.ExcludedByHandReason,
                        },
                        ContaminantRatioExcludedRuns = ["run03", "run04"],
                        ContaminantRatioCutoff = 0.306,
                    };
                    var plot = Plot(data, options);
                    string TooltipOf(string run)
                    {
                        var pt = plot.DataPoints.Single(p => p.RunName == run);
                        Hover(plot, pt);
                        return ((TextBlock)plot.FindName("TooltipText")).Text;
                    }
                    string qc = TooltipOf("run01");
                    string hand = TooltipOf("run02");
                    string contam = TooltipOf("run03");
                    string nan = TooltipOf("run04");

                    System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.GetCultureInfo("pt-BR");
                    var ptPlot = Plot(data, options);
                    var ptPoint = ptPlot.DataPoints.Single(p => p.RunName == "run03");
                    Hover(ptPlot, ptPoint);
                    string ptBr = ((TextBlock)ptPlot.FindName("TooltipText")).Text;
                    return (qc, hand, contam, ptBr, nan);
                }
                finally { System.Globalization.CultureInfo.CurrentCulture = saved; }
            });

            Assert.Contains("Excluded: cellenONE QC: discarded", qcTip);
            Assert.DoesNotContain("Excluded: Excluded", qcTip);
            Assert.Contains("Excluded by hand", handTip);
            Assert.DoesNotContain("Excluded: Excluded", handTip);
            Assert.Contains("Excluded: Contaminant ratio 30.9% > 30.6% cutoff", contamTip);
            Assert.Contains("Excluded: Contaminant ratio 30,9% > 30,6% cutoff", ptBrTip);
            Assert.Contains("Contaminant ratio", nanTip);
        }

        [Fact]
        public async Task ResetForNewProjectClearsStoredExclusionsAndReasons()
        {
            var dataA = SyntheticProject.Create(6, 5, seed: 738);
            var dataB = SyntheticProject.Create(6, 5, seed: 739);
            dataA.TargetProteinRatioPerFile["run05"] = 0.5;

            var control = Sta.Run(() =>
            {
                var c = new PeptideTicControl();
                c.Measure(new Size(1400, 900));
                c.Arrange(new Rect(0, 0, 1400, 900));
                c.UpdateLayout();
                c.SetContaminantRatioExcludedRuns(["run05"]);
                c.RestoreContaminantCutoff(0.3);
                c.SetExcludedRuns(new Dictionary<string, string> { ["run01"] = "cellenONE QC: discarded" });
                c.UpdateChart(dataA);
                return c;
            });
            await Sta.RunAsync(() => control.WhenChartIdleAsync());

            Sta.Run(() =>
            {
                control.ResetForNewProject();
                control.UpdateChart(dataB);
            });
            await Sta.RunAsync(() => control.WhenChartIdleAsync());

            var excludedAfterSwitch = Sta.Run(() =>
            {
                var rows = ((DataGrid)control.FindName("ExcludedRunsGrid")).Items.OfType<SelectedPointData>().ToList();
                control.SetExcludedRuns((IReadOnlyDictionary<string, string>)null!);
                return rows;
            });
            Assert.Empty(excludedAfterSwitch);
        }

        private static SelectionManager Selection(ScatterPlotControl plot) =>
            (SelectionManager)typeof(ScatterPlotControl).GetField("_selectionManager", Private)!.GetValue(plot)!;

        private static void LoseTheMouse(ScatterPlotControl plot) =>
            ((Canvas)plot.FindName("PlotCanvas")).RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, Environment.TickCount) { RoutedEvent = Mouse.LostMouseCaptureEvent });

        private static readonly Point[] AroundEverything = [new(0, 0), new(800, 0), new(800, 600), new(0, 600)];

        [Fact]
        public void ALassoBrokenOffLeavesNothingBehind()
        {
            var data = SyntheticProject.Create(10, 5, seed: 733);
            var result = Sta.Run(() =>
            {
                var plot = Plot(data, new ScatterPlotOptions());
                var selection = Selection(plot);
                selection.StartDrawing(new Point(90, 30));
                foreach (var p in new[] { new Point(300, 30), new Point(300, 300), new Point(90, 300) })
                    selection.UpdateDrawing(p);
                LoseTheMouse(plot);
                bool drawing = selection.IsDrawing;
                int left = selection.PolygonPointsScreen.Count;
                plot.UpdatePlot(data, new ScatterPlotOptions());
                return (drawing, left, Lasso: plot.LassoRunNames, Selected: plot.DataPoints.Count(p => p.IsSelected), plot.IsLassoOutlineShown);
            });

            Assert.False(result.drawing);
            Assert.Equal(0, result.left);
            Assert.Null(result.Lasso);
            Assert.Equal(10, result.Selected);
            Assert.False(result.IsLassoOutlineShown);
        }

        [Fact]
        public void ALassoBrokenOffPutsTheOutlineOfTheOneBeforeBack()
        {
            var data = SyntheticProject.Create(10, 5, seed: 734);
            var (outlineBefore, outlineAfter, shown, lasso) = Sta.Run(() =>
            {
                var plot = Plot(data, new ScatterPlotOptions());
                plot.SelectByLasso(AroundEverything);
                var before = plot.LassoOutline.ToList();
                var selection = Selection(plot);
                selection.StartDrawing(new Point(90, 30));
                selection.UpdateDrawing(new Point(300, 30));
                selection.UpdateDrawing(new Point(300, 300));
                LoseTheMouse(plot);
                return (before, plot.LassoOutline.ToList(), plot.IsLassoOutlineShown, plot.LassoRunNames!.Count);
            });

            Assert.True(shown);
            Assert.Equal(10, lasso);
            Assert.Equal(outlineBefore, outlineAfter, (a, b) => (a - b).Length < 0.01);
        }

        [Fact]
        public void ALassoTakesOnlyTheDotsThatAreShown()
        {
            var data = SyntheticProject.Create(10, 5, seed: 735);
            var ticked = new HashSet<string> { "A" };
            var conditions = data.RawFileNames.Select((r, i) => (r, i)).ToDictionary(x => x.r, x => x.i < 6 ? "A" : "B");
            var lasso = Sta.Run(() =>
            {
                var plot = Plot(data, new ScatterPlotOptions { BioConditionPerFile = conditions, CheckedBioConditions = ticked });
                plot.SetHideUnselected(true);
                plot.SelectByLasso(AroundEverything);
                return plot.LassoRunNames!.Order(StringComparer.Ordinal).ToList();
            });

            Assert.Equal(Enumerable.Range(0, 6).Select(i => $"run{i:D2}"), lasso);
        }
    }
}
