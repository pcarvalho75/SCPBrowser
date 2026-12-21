using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using SCPBrowser.Controls;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Plot
{
    /// <summary>
    /// One rule says which cells are selected, whatever is on screen: the ticked cell types, conditions and plates, the
    /// contaminant cutoff, the runs excluded by hand and the lasso, all together. The same cells are handed on in every
    /// view and colour mode, right after a lasso or Select All as after a redraw; they are the runs the PLP export takes,
    /// and the line above the grid says which they are. The expected cells are computed here from the data alone.
    /// </summary>
    [Collection(UmapCollection.Name)]
    public class OneSelectionRuleTests
    {
        private static readonly string[] Views = ["PeptideTic", "PCA", "UMAP"];
        private static readonly string[] Colours = ["TargetRatio", "BioCondition", "Plate", "CellType", "KMeans"];

        private static readonly HashSet<string> OverCutoff = ["run00", "run01", "run02"];
        private static readonly HashSet<string> ByHand = ["run05"];

        private static string ConditionOf(int i) => i < 10 ? "A" : i < 20 ? "B" : "Blank";
        private static string PlateOf(int i) => i % 2 == 0 ? "Plate 1" : "Plate 2";
        private static string TypeOf(int i) => "T" + i % 3;

        /// <summary>Thirty runs with a condition, a plate and a cell type each; three over the contaminant cutoff of 30%, one excluded by hand.</summary>
        private static async Task<(PeptideTicControl Control, ProteomicsData Data)> ExplorerAsync()
        {
            var data = SyntheticProject.Create(30, 40, seed: 471);
            for (int i = 0; i < 30; i++)
            {
                data.BiologicalConditionPerFile[data.RawFileNames[i]] = ConditionOf(i);
                data.TargetProteinRatioPerFile[data.RawFileNames[i]] = OverCutoff.Contains(data.RawFileNames[i]) ? 0.5 : 0.01;
            }
            var control = Sta.Run(() =>
            {
                var c = new PeptideTicControl();
                c.Measure(new Size(1400, 900));
                c.Arrange(new Rect(0, 0, 1400, 900));
                c.UpdateLayout();
                c.EnableBioConditionClassification(true);
                c.SetPlateColorMap(new Dictionary<string, Color> { ["Plate 1"] = Colors.SteelBlue, ["Plate 2"] = Colors.IndianRed });
                c.SetPlateMapping(data.RawFileNames.Select((run, i) => (run, i)).ToDictionary(x => x.run, x => x.i % 2 + 1),
                    new Dictionary<int, string> { [1] = "Plate 1", [2] = "Plate 2" });
                c.SetContaminantRatioExcludedRuns(OverCutoff);
                c.RestoreContaminantCutoff(0.3);
                c.SetExcludedRuns(ByHand);
                c.UpdateChart(data);
                c.SetCellTypePredictions(data.RawFileNames.Select((run, i) => (run, i)).ToDictionary(x => x.run, x => new CellTypePredictionResult
                {
                    TopCellType = TypeOf(x.i),
                    Confidence = 1.0,
                    Scores = new Dictionary<string, CellTypeScore>(),
                }), new Dictionary<string, Color> { ["T0"] = Colors.Teal, ["T1"] = Colors.Orange, ["T2"] = Colors.Purple });
                return c;
            });
            await IdleAsync(control);
            return (control, data);
        }

        private static async Task IdleAsync(PeptideTicControl control)
        {
            await Sta.RunAsync(() => control.WhenChartIdleAsync());
            Sta.WaitForIdle();   // the plot tells its selection after the redraw
        }

        private static void Pick(PeptideTicControl control, string combo, string tag)
        {
            var box = (ComboBox)control.FindName(combo);
            box.SelectedItem = box.Items.OfType<ComboBoxItem>().First(i => (string)i.Tag == tag);
        }

        /// <summary>Unticks a value in the legend of its colour mode, as a user does.</summary>
        private static async Task UntickAsync(PeptideTicControl control, string colour, string value)
        {
            Sta.Run(() => Pick(control, "ColorModeComboBox", colour));
            await IdleAsync(control);
            Sta.Run(() => ((Panel)control.FindName("BioConditionCheckboxes")).Children.OfType<CheckBox>().First(b => (string)b.Tag == value).IsChecked = false);
            await IdleAsync(control);
        }

        private static List<string> Expected(Func<int, bool> ticked) =>
            Enumerable.Range(0, 30).Where(ticked).Select(i => $"run{i:D2}").Where(run => !OverCutoff.Contains(run) && !ByHand.Contains(run)).ToList();

        /// <summary>The runs handed on, sorted; the runs the PLP export takes of them; the line above the grid.</summary>
        private static (List<string> HandedOn, List<string> Exported, string Rule) Now(PeptideTicControl control, ProteomicsData data) => Sta.Run(() =>
        {
            var selected = control.GetSelectedRunNames();
            var export = new ExportPLPControl();
            export.Initialize(data, [], null, null, null, null, control.CheckedBioConditions, control.CheckedCellTypes, control.CheckedPlates, selected?.ToList());
            var exported = (List<string>)typeof(ExportPLPControl).GetMethod("GetSelectedRuns", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(export, null)!;
            var rule = (TextBlock)((SelectedPointsGridControl)control.FindName("SelectedPointsGridPanel")).FindName("SelectionRuleText");
            return (selected!.Order(StringComparer.Ordinal).ToList(), exported.Order(StringComparer.Ordinal).ToList(), rule.Text);
        });

        /// <summary>Every view in every colour mode hands on the expected runs under the same rule line; lists where not.</summary>
        private static async Task<string> DifferencesAsync(PeptideTicControl control, ProteomicsData data, List<string> expected, string rule)
        {
            var wrong = new List<string>();
            foreach (string view in Views)
                foreach (string colour in Colours)
                {
                    Sta.Run(() =>
                    {
                        Pick(control, "ViewModeComboBox", view);
                        Pick(control, "ColorModeComboBox", colour);
                    });
                    await IdleAsync(control);
                    var now = Now(control, data);
                    if (!now.HandedOn.SequenceEqual(expected) || !now.Exported.SequenceEqual(expected) || now.Rule != rule)
                        wrong.Add($"{view} by {colour}: handed on {now.HandedOn.Count}, exported {now.Exported.Count} of {expected.Count}, extra {string.Join(",", now.HandedOn.Except(expected))}, \"{now.Rule}\"");
                }
            return string.Join("\n", wrong);
        }

        [Fact]
        public async Task TheTicksHoldInEveryViewAndColourMode()
        {
            var (control, data) = await ExplorerAsync();
            await UntickAsync(control, "BioCondition", "Blank");
            Assert.Equal("", await DifferencesAsync(control, data, Expected(i => i < 20), "📋 (A ∪ B) ∩ contaminant ratio ≤ 30% → 16 runs"));

            await UntickAsync(control, "Plate", "Plate 2");
            await UntickAsync(control, "CellType", "T1");
            Assert.Equal("", await DifferencesAsync(control, data, Expected(i => i < 20 && i % 2 == 0 && i % 3 != 1),
                "📋 (T0 ∪ T2) ∩ (A ∪ B) ∩ (Plate 1) ∩ contaminant ratio ≤ 30% → 5 runs"));
        }

        [Fact]
        public async Task ALassoTakesOnlyTickedCellsUnderTheCutoff_AtOnceAndInEveryView()
        {
            var (control, data) = await ExplorerAsync();
            await UntickAsync(control, "Plate", "Plate 2");
            await UntickAsync(control, "CellType", "T1");
            await UntickAsync(control, "BioCondition", "Blank");

            // A lasso round everything takes the ticked cells, no other.
            var expected = Expected(i => i < 20 && i % 2 == 0 && i % 3 != 1);
            Sta.Run(() => ((ScatterPlotControl)control.FindName("ScatterPlot")).SelectByLasso([new(0, 0), new(5000, 0), new(5000, 5000), new(0, 5000)]));
            var atOnce = Now(control, data);
            Assert.Equal(expected, atOnce.HandedOn);
            Assert.Equal(expected, atOnce.Exported);

            const string rule = "📋 Lasso ∩ (T0 ∪ T2) ∩ (A ∪ B) ∩ (Plate 1) ∩ contaminant ratio ≤ 30% → 5 runs";
            Assert.Equal(rule, atOnce.Rule);
            Assert.Equal("", await DifferencesAsync(control, data, expected, rule));
        }

        [Fact]
        public async Task ALassoRoundSomeCells_KeepsThoseCellsInEveryView_AndTheLegendStaysInUse()
        {
            var (control, data) = await ExplorerAsync();
            await UntickAsync(control, "CellType", "T1");
            // The runs lie on a rising line in Peptide vs TIC: the outline takes run00 to run14.
            Sta.Run(() =>
            {
                var plot = (ScatterPlotControl)control.FindName("ScatterPlot");
                double edge = (plot.DataPoints.Single(p => p.RunName == "run14").XScreen + plot.DataPoints.Single(p => p.RunName == "run15").XScreen) / 2;
                plot.SelectByLasso([new(0, 0), new(edge, 0), new(edge, 5000), new(0, 5000)]);
            });
            var expected = Expected(i => i < 15 && i % 3 != 1);
            Assert.Equal(expected, Now(control, data).HandedOn);
            Assert.All(Sta.Run(() => ((Panel)control.FindName("BioConditionCheckboxes")).Children.OfType<CheckBox>().Select(b => b.IsEnabled).ToList()), Assert.True);
            Assert.Equal("", await DifferencesAsync(control, data, expected, "📋 Lasso ∩ (T0 ∪ T2) ∩ contaminant ratio ≤ 30% → 7 runs"));
        }

        [Fact]
        public async Task SelectAllKeepsRunsOverTheCutoffOut_AndTheExcludedRunsListed()
        {
            var (control, data) = await ExplorerAsync();
            await UntickAsync(control, "BioCondition", "Blank");

            Sta.Run(() => ((Button)control.FindName("SelectAllButton")).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent)));

            var expected = Expected(_ => true);
            var atOnce = Now(control, data);
            string tab = Sta.Run(() => (string)((TabItem)control.FindName("ExcludedRunsTab")).Header);
            Assert.Equal(expected, atOnce.HandedOn);
            Assert.Equal("Excluded Runs (4)", tab);
            Assert.Equal("", await DifferencesAsync(control, data, expected, "📋 contaminant ratio ≤ 30% → 26 runs"));
        }

        [Fact]
        public async Task ALabelWithoutALegendEntryIsNotLeftOut()
        {
            // A label the colours do not name has no box, so nobody unticked it.
            var (control, data) = await ExplorerAsync();
            Sta.Run(() => control.SetCellTypePredictions(data.RawFileNames.ToDictionary(run => run, _ => new CellTypePredictionResult
            {
                TopCellType = "Unnamed", Confidence = 1.0, Scores = new Dictionary<string, CellTypeScore>(),
            }), []));
            await IdleAsync(control);

            Assert.Equal("", await DifferencesAsync(control, data, Expected(_ => true), "📋 contaminant ratio ≤ 30% → 26 runs"));
        }
    }
}
