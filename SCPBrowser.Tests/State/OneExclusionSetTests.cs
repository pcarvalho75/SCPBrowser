using System.Windows.Media;
using SCPBrowser.Controls;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.State;

/// <summary>
/// Every view excludes through one set, the project's excluded runs: a run unticked in the Explorer's Selected Points
/// grid leaves the embedding and the classification, its histogram bar and its point are grey, and all of that holds
/// after the project is opened again.
/// </summary>
[Collection(TimingLogCollection.Name)] // serial with the other tests that create the main window
public sealed class OneExclusionSetTests : IDisposable
{
    private const string Run = "20230929_yzc_A549_4.raw.dia";
    private static readonly Color Grey = Color.FromRgb(210, 210, 210);
    private readonly string _folder = TestData.NewScratchFolder("oneexclusionset");

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    /// <summary>
    /// What the window shows of the run and the cohort at one moment: the embedding (UMAP) and the run's point there,
    /// then the Peptide vs TIC view, where every run has a point, with the run's point and its Selected Points row.
    /// </summary>
    private sealed record Seen(int EmbeddingCells, bool InEmbedding, int Labelled, bool HistogramGrey, bool PointSelected,
        bool PointGrey, bool? RowIncluded, bool InFilteredData, string ExcludedInProject);

    /// <summary>The rows of the Selected Points grid; null before it listed any.</summary>
    private static List<SelectedPointData>? Rows(SelectedPointsGridControl grid) =>
        typeof(SelectedPointsGridControl).GetField("_currentGridData", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(grid) as List<SelectedPointData>;

    private static Task ViewAsync(MainWindow window, string mode) =>
        ProjectWindow.RunActionAsync(window, new ScriptAction { Do = "setView", Mode = mode });

    /// <summary>Looks at the embedding first, then leaves the Explorer in Peptide vs TIC, where the grid can be used.</summary>
    private static async Task<Seen> LookAsync(MainWindow window, string project)
    {
        var explorer = ProjectWindow.Field<PeptideTicControl>(window, "PeptideTicTab");
        var scatter = ProjectWindow.Field<ScatterPlotControl>(explorer, "ScatterPlot");
        var grid = ProjectWindow.Field<SelectedPointsGridControl>(explorer, "SelectedPointsGridPanel");
        var main = ProjectWindow.Field<MainControl>(window, "MainControlTab");
        var filters = ProjectWindow.Field<DataFilterService>(window, "_dataFilterService");

        await ViewAsync(window, "UMAP");
        int embeddingCells = scatter.EmbeddingCohortSize;
        bool inEmbedding = scatter.DataPoints.Any(p => p.RunName == Run);

        await ViewAsync(window, "PeptideTic");
        DataPoint point = scatter.DataPoints.Single(p => p.RunName == Run);
        var histogram = window.DescribeViews().Single(v => v.View == "Protein Groups");
        var stored = await new ProjectDatabaseService(project).LoadExcludedRunsAsync();
        return new Seen(
            embeddingCells,
            inEmbedding,
            main.GetCellTypePredictions()?.Count ?? 0,
            histogram.RunSets["excludedByHand"].Contains(Run),
            point.IsSelected,
            point.FillColor == Grey,
            Rows(grid)?.SingleOrDefault(r => r.RunName == Run)?.IsIncluded,
            filters.FilteredData.RawFileNames.Contains(Run),
            string.Join(",", stored.Keys.OrderBy(k => k, StringComparer.Ordinal)));
    }

    /// <summary>
    /// Untick a run in Selected Points: embedding count and classification count each drop by 1, its histogram bar is
    /// grey, and all three hold after reopen. In Peptide vs TIC the run's point stays selected and grey and its row stays
    /// unticked, so it can be ticked back, and ticking it back counts it again.
    /// </summary>
    [DataFact]
    public async Task UntickInSelectedPointsLeavesTheAnalysesAndHoldsAfterReopenUntilTickedBack()
    {
        string project = ProjectWindow.CopyGroundTruth2(_folder);
        await ProjectWindow.WriteGroundTruth2ReferenceAsync(_folder, project);
        Seen before = null!, unticked = null!, reopened = null!, tickedBack = null!;
        AppMessageBox.ClearRecorded();

        await Sta.RunAsync(async () =>
        {
            MainWindow window = ProjectWindow.Create();
            try
            {
                await ProjectWindow.RunActionAsync(window, new ScriptAction { Do = "open", Project = project });
                await ProjectWindow.RunActionAsync(window, new ScriptAction { Do = "showTab", Tab = "Explorer" });
                before = await LookAsync(window, project);

                await ProjectWindow.RunActionAsync(window, new ScriptAction { Do = "excludeRun", Run = Run, From = "explorer" });
                unticked = await LookAsync(window, project);

                await ProjectWindow.RunActionAsync(window, new ScriptAction { Do = "open", Project = project });
                await ProjectWindow.RunActionAsync(window, new ScriptAction { Do = "showTab", Tab = "Explorer" });
                reopened = await LookAsync(window, project);

                await ProjectWindow.RunActionAsync(window, new ScriptAction { Do = "restoreRun", Run = Run, From = "explorer" });
                tickedBack = await LookAsync(window, project);
            }
            finally
            {
                window.Close();
            }
        });

        Assert.Empty(AppMessageBox.RecordedMessages.Where(m => m.IsProblem));
        Assert.True(before.EmbeddingCells > 0 && before.Labelled > 0 && before.InEmbedding, $"nothing to count: {before}");
        Assert.False(before.HistogramGrey || before.PointGrey, $"grey before any exclusion: {before}");
        Assert.True(before.PointSelected && before.RowIncluded == true && before.InFilteredData, $"not listed and counted: {before}");
        Assert.Equal("", before.ExcludedInProject);

        foreach (var (name, seen) in new[] { ("unticked", unticked), ("reopened", reopened) })
        {
            Assert.True(before.EmbeddingCells - 1 == seen.EmbeddingCells, $"{name}: embedding {before.EmbeddingCells} -> {seen.EmbeddingCells}");
            Assert.False(seen.InEmbedding, $"{name}: still in the embedding");
            Assert.True(before.Labelled - 1 == seen.Labelled, $"{name}: labelled {before.Labelled} -> {seen.Labelled}");
            Assert.True(seen.HistogramGrey, $"{name}: histogram bar not grey");
            Assert.True(seen.PointGrey && seen.PointSelected, $"{name}: point grey {seen.PointGrey}, selected {seen.PointSelected}");
            Assert.True(seen.RowIncluded == false, $"{name}: grid row {seen.RowIncluded?.ToString() ?? "missing"}");
            Assert.False(seen.InFilteredData, name);
            Assert.Equal(Run, seen.ExcludedInProject);
        }

        Assert.Equal(before, tickedBack);
    }

    /// <summary>
    /// The histogram's right-click writes the same set: the project holds the run with the reason "excluded by hand", the
    /// Explorer's grid shows it unticked, and the histogram's clear empties the project's set.
    /// </summary>
    [DataFact]
    public async Task HistogramExclusionIsWrittenToTheProjectAndClearedWithTheSameSet()
    {
        string project = ProjectWindow.CopyGroundTruth2(_folder);
        IReadOnlyDictionary<string, string> afterExclude = null!, afterClear = null!;
        bool? rowAfterExclude = null, rowAfterClear = null;

        await Sta.RunAsync(async () =>
        {
            MainWindow window = ProjectWindow.Create();
            try
            {
                await ProjectWindow.RunActionAsync(window, new ScriptAction { Do = "open", Project = project });
                await ProjectWindow.RunActionAsync(window, new ScriptAction { Do = "showTab", Tab = "Explorer" });
                await ViewAsync(window, "PeptideTic");
                var explorer = ProjectWindow.Field<PeptideTicControl>(window, "PeptideTicTab");
                var grid = ProjectWindow.Field<SelectedPointsGridControl>(explorer, "SelectedPointsGridPanel");

                await ProjectWindow.RunActionAsync(window, new ScriptAction { Do = "excludeRun", Run = Run, From = "histogram" });
                afterExclude = await new ProjectDatabaseService(project).LoadExcludedRunsAsync();
                rowAfterExclude = Rows(grid)?.SingleOrDefault(r => r.RunName == Run)?.IsIncluded;

                // The histogram's clear button, after its confirmation.
                typeof(MainWindow).GetMethod("MainControlTab_ClearExclusionsRequested",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                    .Invoke(window, [ProjectWindow.Field<MainControl>(window, "MainControlTab"), EventArgs.Empty]);
                await ProjectWindow.RunActionAsync(window, new ScriptAction { Do = "wait", Value = 0 });
                afterClear = await new ProjectDatabaseService(project).LoadExcludedRunsAsync();
                rowAfterClear = Rows(grid)?.SingleOrDefault(r => r.RunName == Run)?.IsIncluded;
            }
            finally
            {
                window.Close();
            }
        });

        Assert.Equal(DataFilterService.ExcludedByHandReason, afterExclude[Run]);
        Assert.Single(afterExclude);
        Assert.True(rowAfterExclude == false, $"Explorer grid row after the histogram's exclusion: {rowAfterExclude?.ToString() ?? "missing"}");
        Assert.Empty(afterClear);
        Assert.True(rowAfterClear == true, $"Explorer grid row after the clear: {rowAfterClear?.ToString() ?? "missing"}");
    }
}
