using System.Globalization;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using SCPBrowser.Controls;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.Load;

namespace SCPBrowser.Tests.State;

/// <summary>
/// One number of selected cells: after runs are unticked in the Selected Points grid, the header above the plot, the
/// pie, the line above the grid and the grid's own status give the cells the analyses take, and the status says how many
/// of the runs it lists are left out. Driven in the hidden window, as a user's untick runs.
/// </summary>
[Collection(TimingLogCollection.Name)] // serial with the other tests that open the main window
public sealed class SelectedCountTests : IDisposable
{
    private readonly string _folder = TestData.NewScratchFolder("selectedcount");

    public void Dispose()
    {
        SqlitePools.ReleaseFolder(_folder);
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private sealed record Counts(int Header, int Pie, string Rule, string Status, int HandedOn);

    private static Counts Read(PeptideTicControl explorer)
    {
        string header = ((TextBlock)explorer.FindName("PlotGroupBoxHeader")).Text;
        var grid = (SelectedPointsGridControl)explorer.FindName("SelectedPointsGridPanel");
        var pie = (Canvas)((PieChartControl)explorer.FindName("DistributionPieChart")).FindName("PieCanvas");
        int slices = pie.Children.OfType<FrameworkElement>().Select(s => (string)((ToolTip)s.ToolTip).Content)
            .Sum(t => int.Parse(t.Split('\n')[1].Split(' ')[0], CultureInfo.InvariantCulture));
        return new Counts(int.Parse(Regex.Match(header, @"\((\d+) selected\)").Groups[1].Value, CultureInfo.InvariantCulture), slices,
            ((TextBlock)grid.FindName("SelectionRuleText")).Text, ((TextBlock)grid.FindName("SelectionStatusText")).Text, explorer.GetSelectedRunNames()!.Count);
    }

    [Fact]
    public async Task HeaderPieRuleAndStatusAgreeAfterRunsAreUnticked()
    {
        string project = await LoadProject.CreateTwoPlateProjectAsync(_folder, withReference: false);
        Counts all = null!, unticked = null!, restored = null!;

        await Sta.RunAsync(async () =>
        {
            MainWindow window = ProjectWindow.Create();
            try
            {
                Task Do(string verb, string? mode = null, string? tab = null, string? run = null, string? from = null) =>
                    ProjectWindow.RunActionAsync(window, new ScriptAction { Do = verb, Mode = mode, Tab = tab, Run = run, From = from });
                await LoadProject.OpenAsync(window, project);
                var explorer = ProjectWindow.Field<PeptideTicControl>(window, "PeptideTicTab");
                await Do("showTab", tab: "Explorer");
                await Do("setView", mode: "PeptideTic");
                await Do("setColour", mode: "Plate");
                all = Read(explorer);
                await Do("excludeRun", run: "run03", from: "explorer");
                await Do("excludeRun", run: "run07", from: "explorer");
                unticked = Read(explorer);
                await Do("restoreRun", run: "run03", from: "explorer");
                await Do("restoreRun", run: "run07", from: "explorer");
                restored = Read(explorer);
            }
            finally { window.Close(); }
        });

        const string hint = " Click a row to find its point in the plot. Uncheck to leave the run out of the analyses.";
        Assert.Equal(new Counts(24, 24, "📋 All runs → 24 runs", "24 selected runs." + hint, 24), all);
        Assert.Equal(new Counts(22, 22, "📋 All runs → 22 runs", "22 of 24 selected runs, 2 left out." + hint, 22), unticked);
        Assert.Equal(all, restored);
    }

    [Fact]
    public void TheStatusFollowsTheIncludeBoxesOfTheRowsListed()
    {
        var texts = Sta.Run(() =>
        {
            var grid = new SelectedPointsGridControl();
            string Status() => ((TextBlock)grid.FindName("SelectionStatusText")).Text.Split('.')[0];
            var seen = new List<string>();
            grid.UpdateGrid(Enumerable.Range(0, 100).Select(i => new SelectedPointData { RunName = $"r{i}", IsIncluded = i >= 5 }).ToList());
            seen.Add(Status());
            grid.ConfirmExclusionsCleared();
            seen.Add(Status());
            grid.UpdateGrid([new SelectedPointData { RunName = "only" }]);
            seen.Add(Status());
            return seen;
        });

        Assert.Equal(new[] { "95 of 100 selected runs, 5 left out", "100 selected runs", "1 selected run" }, texts);
    }
}
