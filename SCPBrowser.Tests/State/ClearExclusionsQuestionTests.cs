using System.Reflection;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using SCPBrowser.Controls;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.Load;

namespace SCPBrowser.Tests.State;

/// <summary>
/// Clear Exclusions, in the histogram and in the Explorer's grid, says how many runs it brings back and what each was
/// excluded for, and can bring back the ones excluded by hand alone: the project keeps one list, which also holds the
/// runs of cells discarded in the Cell Plate Viewer.
/// </summary>
public class ClearExclusionsQuestionTests
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private const string Discarded = "cellenONE QC: discarded";

    private static async Task<string> ProjectWithBothKindsAsync()
    {
        string project = await LoadProject.CreateTwoPlateProjectAsync(TestData.NewScratchFolder("clearexclusions"), withReference: false);
        var runs = (await new ParquetDataService(project).GetRawFilesAsync()).OrderBy(run => run.RawFileName, StringComparer.Ordinal).ToList();
        await new ParquetDataService(project).ExcludeRunsAsync(runs.Take(3).Select(run => run.RawFileId).ToList(), Discarded);
        await new ProjectDatabaseService(project).ExcludeRunAsync(runs[5].RawFileName, DataFilterService.ExcludedByHandReason);
        SqlitePools.Release(project);
        return project;
    }

    [Fact]
    public async Task BothButtonsCountTheRunsByTheReasonTheyWereExcludedFor()
    {
        string project = await ProjectWithBothKindsAsync();

        var asked = await Sta.RunAsync(async () =>
        {
            MainWindow window = ProjectWindow.Create();
            try
            {
                await LoadProject.OpenAsync(window, project);
                var main = ProjectWindow.Field<MainControl>(window, "MainControlTab");
                var histogram = ProjectWindow.Field<ProteinHistogramControl>(main, "ProteinHistogram");
                var grid = ProjectWindow.Field<SelectedPointsGridControl>(ProjectWindow.Field<PeptideTicControl>(window, "PeptideTicTab"), "SelectedPointsGridPanel");
                using var messages = TestMessages.Start();
                typeof(ProteinHistogramControl).GetMethod("ClearExclusionsButton_Click", Private)!.Invoke(histogram, [histogram, new RoutedEventArgs()]);
                typeof(SelectedPointsGridControl).GetMethod("ClearExclusionsButton_Click", Private)!.Invoke(grid, [grid, new RoutedEventArgs()]);
                return messages.ToList();
            }
            finally { window.Close(); }
        });
        var still = await new ProjectDatabaseService(project).LoadExcludedRunsAsync();
        SqlitePools.Release(project);

        Assert.Equal(2, asked.Count);
        Assert.All(asked, question =>
        {
            Assert.Contains("all 4 excluded runs", question.Text);
            Assert.Contains($"3  {Discarded}", question.Text);
            Assert.Contains($"1  {DataFilterService.ExcludedByHandReason}", question.Text);
            Assert.DoesNotContain("manually", question.Text);
            Assert.Equal(MessageBoxResult.Cancel, question.Answer);   // what a stray Enter or Esc does
        });
        Assert.Equal(4, still.Count);
    }

    [Theory]
    [InlineData(DataFilterService.ExcludedByHandReason, 3)]
    [InlineData(null, 0)]
    public async Task ClearingTheRunsExcludedByHandLeavesTheDiscardedCellsOut(string? onlyReason, int left)
    {
        string project = await ProjectWithBothKindsAsync();

        var (excluded, filtered) = await Sta.RunAsync(async () =>
        {
            MainWindow window = ProjectWindow.Create();
            try
            {
                await LoadProject.OpenAsync(window, project);
                var filters = LoadProject.Filters(window);
                typeof(MainWindow).GetMethod("MainControlTab_ClearExclusionsRequested", Private)!
                    .Invoke(window, [window, new ClearExclusionsEventArgs { OnlyReason = onlyReason }]);
                await ProjectWindow.RunActionAsync(window, new ScriptAction { Do = "wait" });
                return (filters.StoredExclusions.Values.ToList(), filters.FilteredData.RawFileNames.Count);
            }
            finally { window.Close(); }
        });
        SqlitePools.Release(project);

        Assert.Equal(Enumerable.Repeat(Discarded, left), excluded);
        Assert.Equal(LoadProject.Runs - left, filtered);
    }

    [Fact]
    public void TheQuestionOffersTheHandExcludedRunsAloneOnlyBesideOthers()
    {
        static (string, MessageBoxButton) Ask(params string[] reasons) =>
            ClearExclusionsEventArgs.Question(reasons.Select((reason, i) => (reason, i)).ToDictionary(r => $"run{r.i}", r => r.reason), reasons.Length);

        Assert.Equal(MessageBoxButton.YesNo, Ask("excluded by hand", "excluded by hand").Item2);
        Assert.Equal(MessageBoxButton.YesNo, Ask(Discarded).Item2);
        Assert.Contains("the 1 excluded run ", Ask(Discarded).Item1);
        Assert.Equal(MessageBoxButton.YesNoCancel, Ask("excluded by hand", Discarded, "").Item2);
        Assert.Contains("1  no reason recorded", Ask("excluded by hand", Discarded, "").Item1);
    }

    [Fact]
    public void TheGuideAndTheGridButtonSayTheQuestionCountsEveryReason()
    {
        string guide = Regex.Replace(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Help", "SCPBrowserHelp.html")), @"\s+", " ");
        int at = guide.IndexOf("<h3>Excluding individual cells</h3>", StringComparison.Ordinal);
        Assert.True(at >= 0);
        string paragraph = guide[at..guide.IndexOf("</p>", at, StringComparison.Ordinal)];
        Assert.DoesNotContain("manually excluded", paragraph);
        Assert.Contains("image check discarded", paragraph);
        Assert.Contains("excluded by hand", paragraph);
        Assert.Contains("every excluded run", paragraph);

        string tip = Sta.Run(() => (string)((Button)new SelectedPointsGridControl().FindName("ClearExclusionsButton")).ToolTip);
        Assert.DoesNotContain("individual run exclusions", tip);
        Assert.Contains("what they were excluded for", tip);
    }
}
