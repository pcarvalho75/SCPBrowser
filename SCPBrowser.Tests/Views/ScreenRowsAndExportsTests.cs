using System.ComponentModel;
using System.Globalization;
using System.Reflection;
using System.Windows.Controls;
using System.Windows.Media;
using ScottPlot.Plottables;
using ScottPlot.WPF;
using SCPBrowser.Controls;
using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.Plot;

namespace SCPBrowser.Tests.Views;

/// <summary>
/// What leaves the program is what the screen shows: the copied identification values say which runs the box and its n
/// count, the protein list of a run is written as filtered and sorted on screen, number columns sort as numbers and are
/// copied in the order shown, and runs without a plate have an entry of their own in the plate legends.
/// </summary>
public class ScreenRowsAndExportsTests
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    // ---- copied identification values ----

    /// <summary>One plate: six cells (r6 excluded by hand) and two blanks (b2 left out of the estimate), each with a removal.</summary>
    private static IdentificationsPanel Panel(IdentificationGrouping grouping)
    {
        var names = new[] { "r1", "r2", "r3", "r4", "r5", "r6", "b1", "b2" };
        var data = new ProteomicsData();
        var removal = new Dictionary<string, RunRemovalSummary>();
        for (int i = 0; i < names.Length; i++)
        {
            data.RawFileNames.Add(names[i]);
            data.ProteinCountPerFile[names[i]] = names[i].StartsWith('b') ? 40 + i : 1000 + 50 * i;
            data.PeptideCountPerFile[names[i]] = 4 * data.ProteinCountPerFile[names[i]];
        }
        var panel = new IdentificationsPanel { Grouping = grouping };
        panel.SetNegativeControls(new NegativeControlOverlay { BlankRuns = new HashSet<string> { "b1", "b2" }, LeftOutBlanks = new HashSet<string> { "b2" }, Removal = removal }, rebuild: false);
        panel.SetData(names.Select((n, i) => new RawFileInfo
        {
            RawFileId = i + 1, ImportId = 1, PlateId = 1, RawFileName = n, BiologicalCondition = n.StartsWith('b') ? "blank" : "cell",
        }).ToList(), [new PlateInfo { PlateId = 1, PlateName = "Plate 1" }], data, new HashSet<string> { "r6" });
        return panel;
    }

    [Theory]
    [InlineData(IdentificationGrouping.Plate, "r1,r2,r3,r4,r5")]
    [InlineData(IdentificationGrouping.Condition, "b1,r1,r2,r3,r4,r5")]
    public void CopiedValuesSayWhichRunsCountInN(IdentificationGrouping grouping, string counted)
    {
        var (text, n, medianOnScreen) = Sta.Run(() =>
        {
            var panel = Panel(grouping);
            var boxes = ((IdentificationBoxPlot)panel.FindName("Plot")).Categories.SelectMany(c => c.Boxes).ToList();
            var cells = boxes.First(b => b.Runs.Any(r => r.RunName == "r1")).Runs.Where(r => r.InStatistics).Select(r => r.Value).Order().ToList();
            return ((string)typeof(IdentificationsPanel).GetMethod("BuildValuesText", Private)!.Invoke(panel, null)!, boxes.Sum(b => b.StatisticsCount), cells[cells.Count / 2]);
        });

        var lines = text.Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries).Select(l => l.Split('\t')).ToList();
        int inN = Array.IndexOf(lines[0], "Counted in n"), blank = Array.IndexOf(lines[0], "Blank"), value = Array.IndexOf(lines[0], "Protein groups");
        Assert.True(inN > 0 && blank > 0, string.Join(" | ", lines[0]));
        var rows = lines.Skip(1).ToList();
        Assert.Equal(8, rows.Count);
        Assert.Equal(counted, string.Join(",", rows.Where(r => r[inN] == "yes").Select(r => r[0])));
        Assert.Equal(n, rows.Count(r => r[inN] == "yes"));
        Assert.Equal(new[] { "b1", "b2" }, rows.Where(r => r[blank] == "yes").Select(r => r[0]));
        var values = rows.Where(r => r[inN] == "yes" && r[0].StartsWith('r')).Select(r => double.Parse(r[value], CultureInfo.InvariantCulture)).Order().ToList();
        Assert.Equal(medianOnScreen, values[values.Count / 2]);
    }

    // ---- the protein list of a run ----

    /// <summary>Eight proteins, the first three removed, every other one of gene ACTB.</summary>
    private static List<RunProteinRow> Proteins() => Enumerable.Range(0, 8).Select(i =>
    {
        // The list is made by the program alone, so its rows have no public setters.
        var row = new RunProteinRow();
        void Set(string property, object value) => typeof(RunProteinRow).GetProperty(property)!.SetValue(row, value);
        Set(nameof(RunProteinRow.Protein), $"P{i}");
        Set(nameof(RunProteinRow.Genes), i % 2 == 0 ? "ACTB" : "GAPDH");
        Set(nameof(RunProteinRow.Removed), i < 3);
        Set(nameof(RunProteinRow.Status), i < 3 ? "removed" : "kept");
        Set(nameof(RunProteinRow.Intensity), 1000.0 * (i + 1));
        Set(nameof(RunProteinRow.RunToBlank), i + 1.0);
        return row;
    }).ToList();

    [Theory]
    [InlineData("Removed", "", false)]
    [InlineData("Kept", "", false)]
    [InlineData("All", "actb", false)]
    [InlineData("All", "", true)]
    public void TheCsvOfARunHoldsTheRowsShown_InTheOrderShown(string part, string search, bool sorted)
    {
        var (shown, written, button) = Sta.Run(() =>
        {
            var window = new RunProteinsWindow("run", Proteins(), showRemoved: false, "note");
            var grid = (DataGrid)typeof(RunProteinsWindow).GetField("_grid", Private)!.GetValue(window)!;
            ((RadioButton)typeof(RunProteinsWindow).GetField($"_{part.ToLowerInvariant()}", Private)!.GetValue(window)!).IsChecked = true;
            ((TextBox)typeof(RunProteinsWindow).GetField("_filter", Private)!.GetValue(window)!).Text = search;
            if (sorted)
                grid.Items.SortDescriptions.Add(new SortDescription(nameof(RunProteinRow.Protein), ListSortDirection.Descending));
            string path = Path.Combine(TestData.NewScratchFolder("runproteinsshown"), "proteins.csv");
            Assert.True(window.WriteCsv(path));
            return (grid.Items.OfType<RunProteinRow>().Select(r => r.Protein).ToList(), File.ReadLines(path).Skip(1).Select(l => l.Split(',')[1]).ToList(),
                (string)((Button)typeof(RunProteinsWindow).GetField("_export", Private)!.GetValue(window)!).Content);
        });

        Assert.Equal(shown, written);
        Assert.Equal(part switch { "Removed" => 3, "Kept" => 5, _ => search.Length > 0 ? 4 : 8 }, written.Count);
        Assert.Equal("Export shown as CSV...", button);
    }

    // ---- number columns ----

    private static List<SelectedPointData> Cells() => new[] { 0.095, 0.5, 0.02, 0.1, 0.004 }.Select((ratio, i) => new SelectedPointData
    {
        RunName = $"r{i}", ContaminantRatio = ratio, ContaminantRatioPercent = $"{ratio * 100:F2}%", Score = 20 * ratio, CompositeScore = $"{20 * ratio:F3}",
    }).ToList();

    private static List<string> SortedBy(DataGrid grid, string header)
    {
        string path = grid.Columns.Single(c => c.Header as string == header).SortMemberPath;
        grid.Items.SortDescriptions.Clear();
        grid.Items.SortDescriptions.Add(new SortDescription(path, ListSortDirection.Descending));   // what a click on the header does
        return grid.Items.OfType<SelectedPointData>().Select(r => r.RunName).ToList();
    }

    [Fact]
    public void ContaminantRatioAndScoreSortAsNumbers_AndACopyKeepsTheOrder()
    {
        var (selected, score, excluded, copied) = Sta.Run(() =>
        {
            var control = new SelectedPointsGridControl();
            control.UpdateGrid(Cells());
            var grid = (DataGrid)control.FindName("SelectedPointsGrid");
            var byScore = SortedBy(grid, "Classification Score");
            var byRatio = SortedBy(grid, "Contaminant Ratio");
            var rows = (IEnumerable<SelectedPointData>)typeof(SelectedPointsGridControl).GetMethod("RowsToCopy", Private)!.Invoke(control, null)!;
            var excludedGrid = (DataGrid)new PeptideTicControl().FindName("ExcludedRunsGrid");
            excludedGrid.ItemsSource = Cells();
            return (byRatio, byScore, SortedBy(excludedGrid, "Contaminant Ratio"), rows.Select(r => r.RunName).ToList());
        });

        var highestFirst = new[] { "r1", "r3", "r0", "r2", "r4" };
        Assert.Equal(highestFirst, selected);
        Assert.Equal(highestFirst, score);
        Assert.Equal(highestFirst, excluded);
        Assert.Equal(highestFirst, copied);
    }

    // ---- runs without a plate ----

    [Theory]
    [InlineData(1, true)]
    [InlineData(0, true)]    // a plate whose number is 0 is a plate like any other
    [InlineData(1, false)]
    public void RunsWithoutAPlateHaveTheirOwnLegendEntry(int firstPlate, bool someWithout)
    {
        var data = SyntheticProject.Create(12, 5, seed: 191);
        for (int i = 0; i < 12; i++)
            data.ProteinCountPerFile[data.RawFileNames[i]] = 1000 + 10 * i;
        // Four runs each on two plates, and four on none (or on the second plate).
        var plates = data.RawFileNames.Select((run, i) => (run, i)).Where(x => !someWithout || x.i < 8)
            .ToDictionary(x => x.run, x => firstPlate + Math.Min(1, x.i / 4));
        var names = new Dictionary<int, string> { [firstPlate] = "Plate A", [firstPlate + 1] = "Plate B", [firstPlate + 2] = "Not drawn" };
        var colours = new Dictionary<int, Color> { [firstPlate] = Colors.SteelBlue, [firstPlate + 1] = Colors.IndianRed, [firstPlate + 2] = Colors.Gold };

        var (distribution, curves, cells, histogram, bars) = Sta.Run(() =>
        {
            var perPlate = new ProteinDistributionControl();
            perPlate.SetPlateColorMap(colours);
            perPlate.UpdateChart(data, plates, names);
            var plot = ((WpfPlot)perPlate.FindName("DistributionChart")).Plot;
            var perRun = new ProteinHistogramControl();
            perRun.SetPlateColorMap(colours);
            perRun.UpdateChart(data, cutoff: 0, rawFileToPlateId: plates, plateIdToName: names);
            var runPlot = ((WpfPlot)perRun.FindName("ProteinChart")).Plot;
            static List<(string, string)> Legend(ScottPlot.Plot p) => p.Legend.ManualItems.Select(i => (i.LabelText, i.FillColor.ToHex())).ToList();
            return (Legend(plot), plot.GetPlottables().OfType<Scatter>().Select(s => s.Color.ToHex()).ToList(),
                plot.GetPlottables().OfType<Scatter>().Select(s => s.Data.GetScatterPoints().Sum(p => p.Y)).ToList(),
                Legend(runPlot), runPlot.GetPlottables().OfType<BarPlot>().Single().Bars.Select(b => b.FillColor.ToHex()).Distinct().ToList());
        });

        var expected = new List<(string, string)> { ("Plate A", "#4682B4"), ("Plate B", "#CD5C5C") };
        if (someWithout)
            expected.Add(("No plate", "#8A8F98"));
        Assert.Equal(expected, distribution);
        Assert.Equal(expected.Select(e => e.Item2), curves);
        Assert.Equal(someWithout ? [4.0, 4.0, 4.0] : new[] { 4.0, 8.0 }, cells);
        Assert.Equal(expected, histogram);
        Assert.Equal(expected.Select(e => e.Item2).Order(), bars.Order());
    }
}
