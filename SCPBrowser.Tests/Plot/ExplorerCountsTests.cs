using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using SCPBrowser.Controls;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Plot
{
    /// <summary>
    /// The Explorer's counts say what they count, inside the data it shows: "N files (S selected), M with cell type
    /// predictions" counts M among those N files only (predictions of runs the filters left out do not count, so M never
    /// exceeds N), S is the selection the pie adds up to, also after the selection changes in place, the plate count is
    /// that of the plates those files come from, and the Excluded Runs tab lists the runs excluded by hand.
    /// </summary>
    public class ExplorerCountsTests
    {
        private static PeptideTicControl Explorer(ProteomicsData data)
        {
            var control = new PeptideTicControl();
            control.Measure(new Size(1400, 900));
            control.Arrange(new Rect(0, 0, 1400, 900));
            control.UpdateLayout();
            control.UpdateChart(data);
            return control;
        }

        private static string Header(PeptideTicControl control) => ((TextBlock)control.FindName("PlotGroupBoxHeader")).Text;

        [Fact]
        public async Task PredictionsAreCounted_OnlyAmongTheFilesTheExplorerShows()
        {
            var data = SyntheticProject.Create(10, 10, seed: 261);
            // A prediction for each of the ten runs (one without a type) and for four runs the filters left out. Each is
            // fully confident, so no position of the confidence slider (0 to 1) labels it Undetermined: the slider starts at
            // the saved threshold, one setting for the whole process, which a test running beside this one may have moved.
            var predictions = data.RawFileNames.Concat(new[] { "gone_1", "gone_2", "gone_3", "gone_4" })
                .Select((run, i) => (run, i))
                .ToDictionary(x => x.run, x => new CellTypePredictionResult
                {
                    TopCellType = x.i == 2 ? null : x.i % 2 == 0 ? "T1" : "T2",
                    Confidence = 1.0,
                    Scores = new Dictionary<string, CellTypeScore> { ["T1"] = new CellTypeScore(), ["T2"] = new CellTypeScore() },
                });
            var control = Sta.Run(() =>
            {
                var c = Explorer(data);
                c.SetCellTypePredictions(predictions, new Dictionary<string, Color> { ["T1"] = Colors.SteelBlue, ["T2"] = Colors.IndianRed },
                    selectCellTypeMode: true);
                return c;
            });
            await Sta.RunAsync(() => control.WhenChartIdleAsync());

            var (header, counts, facts) = Sta.Run(() => (Header(control), control.ExplorerCounts(), control.DescribeState().Facts));

            Assert.Contains("(10 files (10 selected), 9 with cell type predictions)", header);
            Assert.Equal(10, counts.Files);
            Assert.Equal(9, counts.WithPredictions);
            // The state dump says the same, so a scenario can check that M never exceeds N.
            Assert.Equal("10", facts["files"]);
            Assert.Equal("9", facts["withPredictions"]);
        }

        [Fact]
        public async Task PlatesAreCounted_AmongThePlatesOfTheFilesShown()
        {
            var data = SyntheticProject.Create(10, 10, seed: 262);
            var runToPlate = data.RawFileNames.Select((run, i) => (run, i)).ToDictionary(x => x.run, x => x.i < 5 ? 1 : 2);
            var control = Sta.Run(() =>
            {
                var c = Explorer(data);
                // The project has three plates; the files shown come from two of them.
                c.SetPlateMapping(runToPlate, new Dictionary<int, string> { [1] = "Plate 1", [2] = "Plate 2", [3] = "Plate 3" });
                c.SetPlateColorMap(new Dictionary<string, Color> { ["Plate 1"] = Colors.Teal, ["Plate 2"] = Colors.Goldenrod, ["Plate 3"] = Colors.Gray });
                var colour = (ComboBox)c.FindName("ColorModeComboBox");
                colour.SelectedItem = colour.Items.OfType<ComboBoxItem>().First(i => (string)i.Tag == "Plate");
                return c;
            });
            await Sta.RunAsync(() => control.WhenChartIdleAsync());

            var (header, counts) = Sta.Run(() => (Header(control), control.ExplorerCounts()));

            Assert.Contains("(10 files (10 selected), 2 plates)", header);
            Assert.Equal(2, counts.Plates);
        }

        [Fact]
        public async Task ExcludedRuns_ListsTheRunsExcludedByHand()
        {
            var data = SyntheticProject.Create(10, 10, seed: 263);
            string excluded = data.RawFileNames[3];
            var control = Sta.Run(() =>
            {
                var c = Explorer(data);
                c.SetExcludedRuns(new HashSet<string> { excluded });
                c.UpdateChart(data, clearSelections: false);
                return c;
            });
            await Sta.RunAsync(() => control.WhenChartIdleAsync());

            var rows = Sta.Run(() => ((DataGrid)control.FindName("ExcludedRunsGrid")).Items.OfType<SelectedPointData>()
                .Select(r => (r.RunName, r.ExclusionReason)).ToList());

            Assert.Contains((excluded, "Excluded by hand"), rows);
        }

        [Fact]
        public async Task SelectedCount_IsWhatThePieAddsUpTo_AlsoAfterALegendUntick()
        {
            var data = SyntheticProject.Create(10, 10, seed: 264);
            for (int i = 0; i < data.RawFileNames.Count; i++)
                data.BiologicalConditionPerFile[data.RawFileNames[i]] = i < 6 ? "A" : "B";
            var control = Sta.Run(() =>
            {
                var c = Explorer(data);
                c.EnableBioConditionClassification(true);
                var colour = (ComboBox)c.FindName("ColorModeComboBox");
                colour.SelectedItem = colour.Items.OfType<ComboBoxItem>().First(i => (string)i.Tag == "BioCondition");
                return c;
            });
            await Sta.RunAsync(() => control.WhenChartIdleAsync());
            Sta.WaitForIdle();

            // The pie's slices, read from their tooltips: the category, then "6 cells (60.0%)" on the next line.
            int PieTotal() => ((Canvas)((PieChartControl)control.FindName("DistributionPieChart")).FindName("PieCanvas")).Children
                .OfType<FrameworkElement>().Select(e => (e.ToolTip as ToolTip)?.Content as string).Where(t => t != null)
                .Sum(t => int.Parse(t!.Split('\n')[1].Split(' ')[0], System.Globalization.CultureInfo.InvariantCulture));
            var before = Sta.Run(() => (Header(control), PieTotal()));

            // B is unticked in the legend: the selection changes in place.
            Sta.Run(() => ((Panel)control.FindName("BioConditionCheckboxes")).Children.OfType<CheckBox>()
                .First(b => (string)b.Tag == "B").IsChecked = false);
            await Sta.RunAsync(() => control.WhenChartIdleAsync());
            Sta.WaitForIdle();
            var after = Sta.Run(() => (Header(control), PieTotal()));

            Assert.Contains("(10 files (10 selected), 2 biological conditions)", before.Item1);
            Assert.Equal(10, before.Item2);
            Assert.Contains("(10 files (6 selected), 2 biological conditions)", after.Item1);
            Assert.Equal(6, after.Item2);
        }
    }
}
