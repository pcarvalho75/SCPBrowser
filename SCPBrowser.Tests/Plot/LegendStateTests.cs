using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Plot
{
    /// <summary>
    /// The legend's boxes and the plotted selection agree after every refresh: "all ticked" is an explicit state (new
    /// values arrive ticked), an empty legend means nothing is ticked rather than everything, the legend is rebuilt
    /// from the sets on each refresh, and Select All resets every category.
    /// </summary>
    [Collection(UmapCollection.Name)]
    public class LegendStateTests
    {
        private sealed class Explorer
        {
            public PeptideTicControl Control = null!;
            public ScatterPlotControl Plot = null!;
        }

        private static ProteomicsData Conditions(params string[] perCellCondition)
        {
            var data = SyntheticProject.Create(perCellCondition.Length, 30, seed: 91);
            for (int i = 0; i < perCellCondition.Length; i++)
                data.BiologicalConditionPerFile[data.RawFileNames[i]] = perCellCondition[i];
            return data;
        }

        private static string[] Repeat(params (string Condition, int Count)[] groups) =>
            groups.SelectMany(g => Enumerable.Repeat(g.Condition, g.Count)).ToArray();

        private static void Select(PeptideTicControl control, string comboName, string tag)
        {
            var combo = (ComboBox)control.FindName(comboName);
            combo.SelectedItem = combo.Items.OfType<ComboBoxItem>().First(i => (string)i.Tag == tag);
        }

        private static async Task<Explorer> CreateAsync(ProteomicsData data, bool withPlates = false)
        {
            var explorer = Sta.Run(() =>
            {
                var control = new PeptideTicControl();
                control.Measure(new Size(1400, 900));
                control.Arrange(new Rect(0, 0, 1400, 900));
                control.UpdateLayout();
                control.EnableBioConditionClassification(true);
                if (withPlates)
                {
                    // Plate 1 holds the first half of the runs, plate 2 the rest.
                    var runToPlate = data.RawFileNames.Select((r, i) => (r, i)).ToDictionary(x => x.r, x => x.i < data.RawFileNames.Count / 2 ? 1 : 2);
                    control.SetPlateColorMap(new Dictionary<string, Color> { ["Plate 1"] = Colors.SteelBlue, ["Plate 2"] = Colors.IndianRed });
                    control.SetPlateMapping(runToPlate, new Dictionary<int, string> { [1] = "Plate 1", [2] = "Plate 2" });
                }
                control.UpdateChart(data);
                Select(control, "ColorModeComboBox", "BioCondition");
                return new Explorer { Control = control, Plot = (ScatterPlotControl)control.FindName("ScatterPlot") };
            });
            await Idle(explorer);
            return explorer;
        }

        private static Task Idle(Explorer e) => Sta.RunAsync(() => e.Control.WhenChartIdleAsync());

        private static Dictionary<string, bool> LegendBoxes(Explorer e) =>
            ((Panel)e.Control.FindName("BioConditionCheckboxes")).Children.OfType<CheckBox>()
                .ToDictionary(c => (string)c.Tag, c => c.IsChecked == true);

        /// <summary>Every legend value: (box ticked, every point of it selected, no point of it selected).</summary>
        private static Dictionary<string, (bool Ticked, bool AllSelected, bool NoneSelected)> Agreement(Explorer e, Func<DataPoint, string> valueOf)
        {
            var boxes = LegendBoxes(e);
            return boxes.ToDictionary(b => b.Key, b =>
            {
                var points = e.Plot.DataPoints.Where(p => valueOf(p) == b.Key).ToList();
                return (b.Value, points.All(p => p.IsSelected), points.All(p => !p.IsSelected));
            });
        }

        private static void AssertAgree(Dictionary<string, (bool Ticked, bool AllSelected, bool NoneSelected)> agreement)
        {
            Assert.NotEmpty(agreement);
            foreach (var (value, state) in agreement)
                Assert.True(state.Ticked ? state.AllSelected : state.NoneSelected,
                    $"{value}: box {(state.Ticked ? "ticked" : "unticked")}, points all selected {state.AllSelected}, none selected {state.NoneSelected}");
        }

        private static void ToggleLogLog(Explorer e)
        {
            var box = (CheckBox)e.Control.FindName("LogLogCheckBox");
            box.IsChecked = box.IsChecked != true;
        }

        [Fact]
        public async Task BlankClickThenRefresh_LegendAndPlotAgree()
        {
            var explorer = await CreateAsync(Conditions(Repeat(("A", 10), ("B", 10))));

            // A click on blank plot area clears the selection.
            Sta.Run(() => explorer.Plot.ClearSelection());
            Sta.Run(() => ToggleLogLog(explorer));
            await Idle(explorer);

            var agreement = Sta.Run(() => Agreement(explorer, p => p.BiologicalCondition));
            AssertAgree(agreement);
            Assert.All(agreement.Values, s => Assert.False(s.Ticked));
        }

        [Fact]
        public async Task UntickThenRefresh_LegendAndPlotAgree()
        {
            var explorer = await CreateAsync(Conditions(Repeat(("A", 10), ("B", 10))));

            Sta.Run(() => ((Panel)explorer.Control.FindName("BioConditionCheckboxes")).Children.OfType<CheckBox>()
                .First(c => (string)c.Tag == "B").IsChecked = false);
            Sta.Run(() => ToggleLogLog(explorer));
            await Idle(explorer);

            var agreement = Sta.Run(() => Agreement(explorer, p => p.BiologicalCondition));
            AssertAgree(agreement);
            Assert.True(agreement["A"].Ticked);
            Assert.False(agreement["B"].Ticked);
        }

        [Fact]
        public async Task ConditionArrivingLater_IsTickedWhenAllWereTicked()
        {
            var explorer = await CreateAsync(Conditions(Repeat(("A", 10), ("B", 10))));

            // An import into the open project brings a third condition.
            var withC = Conditions(Repeat(("A", 10), ("B", 10), ("C", 5)));
            Sta.Run(() => explorer.Control.UpdateChart(withC, clearSelections: false));
            await Idle(explorer);

            var agreement = Sta.Run(() => Agreement(explorer, p => p.BiologicalCondition));
            AssertAgree(agreement);
            Assert.True(agreement["C"].Ticked);
            Assert.Contains("C", Sta.Run(() => explorer.Control.CheckedBioConditions.ToList()));
        }

        [Fact]
        public async Task SelectAll_ResetsEveryCategory()
        {
            var explorer = await CreateAsync(Conditions(Repeat(("A", 10), ("B", 10))), withPlates: true);

            // Untick condition B, then switch to plates and untick Plate 2.
            Sta.Run(() => ((Panel)explorer.Control.FindName("BioConditionCheckboxes")).Children.OfType<CheckBox>()
                .First(c => (string)c.Tag == "B").IsChecked = false);
            Sta.Run(() => Select(explorer.Control, "ColorModeComboBox", "Plate"));
            await Idle(explorer);
            Sta.Run(() => ((Panel)explorer.Control.FindName("BioConditionCheckboxes")).Children.OfType<CheckBox>()
                .First(c => (string)c.Tag == "Plate 2").IsChecked = false);

            Sta.Run(() => ((Button)explorer.Control.FindName("SelectAllButton")).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent)));
            Sta.Run(() => ToggleLogLog(explorer));
            await Idle(explorer);

            var (conditions, plates, selected, total) = Sta.Run(() => (
                explorer.Control.CheckedBioConditions.OrderBy(x => x).ToList(),
                explorer.Control.CheckedPlates.OrderBy(x => x).ToList(),
                explorer.Plot.DataPoints.Count(p => p.IsSelected), explorer.Plot.DataPoints.Count));
            Assert.Equal(new[] { "A", "B" }, conditions);
            Assert.Equal(new[] { "Plate 1", "Plate 2" }, plates);
            Assert.Equal(total, selected);
            AssertAgree(Sta.Run(() => Agreement(explorer, p => p.PlateName)));
        }

        private static void SetBox(Explorer e, string value, bool ticked) =>
            ((Panel)e.Control.FindName("BioConditionCheckboxes")).Children.OfType<CheckBox>()
                .First(c => (string)c.Tag == value).IsChecked = ticked;

        [Fact]
        public async Task EmptyIntersection_KeepsTheLegendChoices()
        {
            // Condition A lives on Plate 1 only, B on Plate 2 only.
            var explorer = await CreateAsync(Conditions(Repeat(("A", 10), ("B", 10))), withPlates: true);
            Sta.Run(() => SetBox(explorer, "B", false));
            Sta.Run(() => Select(explorer.Control, "ColorModeComboBox", "Plate"));
            await Idle(explorer);

            // A with Plate 2: no run at all. Then Plate 1 back: the A runs return.
            Sta.Run(() => SetBox(explorer, "Plate 1", false));
            Sta.Run(() => SetBox(explorer, "Plate 1", true));
            await Idle(explorer);

            var (conditions, plates, selected, selectedConditions) = Sta.Run(() => (
                explorer.Control.CheckedBioConditions.OrderBy(x => x).ToList(),
                explorer.Control.CheckedPlates.OrderBy(x => x).ToList(),
                explorer.Plot.DataPoints.Count(p => p.IsSelected),
                explorer.Plot.DataPoints.Where(p => p.IsSelected).Select(p => p.BiologicalCondition).Distinct().ToList()));
            Assert.Equal(new[] { "A" }, conditions);
            Assert.Equal(new[] { "Plate 1", "Plate 2" }, plates);
            Assert.Equal(10, selected);
            Assert.Equal(new[] { "A" }, selectedConditions);
        }

        [Fact]
        public async Task SelectAllWithAPopulationLeftOutOfTheUmap_BringsItBack()
        {
            var explorer = await CreateAsync(Conditions(Repeat(("A", 15), ("B", 15))));
            Sta.Run(() =>
            {
                Select(explorer.Control, "ViewModeComboBox", "UMAP");
                ((CheckBox)explorer.Control.FindName("HideGreyDotsCheckBox")).IsChecked = true;
            });
            await Idle(explorer);
            Sta.Run(() => SetBox(explorer, "B", false));
            await Idle(explorer);
            Assert.Equal(15, Sta.Run(() => explorer.Plot.EmbeddingCohortSize));

            Sta.Run(() => ((Button)explorer.Control.FindName("SelectAllButton")).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent)));
            await Idle(explorer);

            var (cohort, visible, selected) = Sta.Run(() => (explorer.Plot.EmbeddingCohortSize,
                explorer.Plot.DataPoints.Count(p => !p.IsHidden),
                explorer.Plot.DataPoints.Count(p => p.IsSelected)));
            Assert.Equal(30, cohort);
            Assert.Equal(30, visible);
            Assert.Equal(30, selected);
        }
    }
}
