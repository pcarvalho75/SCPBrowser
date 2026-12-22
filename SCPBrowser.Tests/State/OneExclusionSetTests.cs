using SCPBrowser.Tests.Load;
using System.Windows.Media;
using SCPBrowser.Controls;
using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Classification;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.Plot;

namespace SCPBrowser.Tests.State;

/// <summary>
/// Every view excludes through one set, the project's excluded runs: a run unticked in the Explorer's Selected Points
/// grid leaves the embedding and the counted labels without any run being classified again, its histogram bar and its
/// point are grey, and all of that holds after the project is opened again.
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

    /// <summary>The rows of the Selected Points grid; null before it listed any.</summary>
    private static List<SelectedPointData>? Rows(SelectedPointsGridControl grid) =>
        typeof(SelectedPointsGridControl).GetField("_currentGridData", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(grid) as List<SelectedPointData>;

    private static Task DoAsync(MainWindow window, string verb, string? mode = null, string? tab = null, string? run = null, string? from = null) =>
        ProjectWindow.RunActionAsync(window, new ScriptAction { Do = verb, Mode = mode, Tab = tab, Run = run, From = from });

    /// <summary>
    /// What the window shows of the run in Peptide vs TIC, where every run has a point: the labels the Explorer counts
    /// (run, label and score), its colour mode, the histogram, the run's point and its Selected Points row.
    /// </summary>
    private sealed record Seen(IReadOnlyDictionary<string, string> Labels, string ColourMode, bool HistogramGrey,
        bool PointSelected, bool PointGrey, bool? RowIncluded, bool InFilteredData, string ExcludedInProject);

    private static async Task<Seen> LookAsync(MainWindow window, string project)
    {
        var explorer = ProjectWindow.Field<PeptideTicControl>(window, "PeptideTicTab");
        var scatter = ProjectWindow.Field<ScatterPlotControl>(explorer, "ScatterPlot");
        var grid = ProjectWindow.Field<SelectedPointsGridControl>(explorer, "SelectedPointsGridPanel");
        var filters = ProjectWindow.Field<DataFilterService>(window, "_dataFilterService");
        DataPoint point = scatter.DataPoints.Single(p => p.RunName == Run);
        var views = window.DescribeViews();
        var stored = await new ProjectDatabaseService(project).LoadExcludedRunsAsync();
        return new Seen(
            (explorer.GetCellTypePredictions() ?? new()).ToDictionary(p => p.Key,
                p => $"{p.Value.TopCellType} {p.Value.TopScore?.CompositeScore:R}"),
            views.Single(v => v.View == "Explorer").Facts["colourMode"],
            views.Single(v => v.View == "Protein Groups").RunSets["excludedByHand"].Contains(Run),
            point.IsSelected,
            point.FillColor == Grey,
            Rows(grid)?.SingleOrDefault(r => r.RunName == Run)?.IsIncluded,
            filters.FilteredData.RawFileNames.Contains(Run),
            string.Join(",", stored.Keys.OrderBy(k => k, StringComparer.Ordinal)));
    }

    /// <summary>
    /// Untick a run in Selected Points on a plate-coloured Explorer whose reference browser holds other priors than the
    /// ones the labels were made with: the counted labels drop by exactly that run, every other run's label and score
    /// are what they were (nothing is classified again), the colour mode stays Plate, the histogram bar and the point
    /// are grey, the row stays unticked; all of it holds after reopen, and ticking the run back restores the count.
    /// </summary>
    [DataFact]
    public async Task UntickKeepsTheOtherLabelsAndTheColourAndHoldsAfterReopen()
    {
        string project = ProjectWindow.CopyGroundTruth2(_folder);
        await ProjectWindow.WriteGroundTruth2ReferenceAsync(_folder, project);
        await LoadProject.ClassifyAsImportedAsync(project, Classification.GroundTruth2.Data);
        Seen before = null!, unticked = null!, reopened = null!, tickedBack = null!;
        AppMessageBox.ClearRecorded();

        await Sta.RunAsync(async () =>
        {
            MainWindow window = ProjectWindow.Create();
            try
            {
                await ProjectWindow.RunActionAsync(window, new ScriptAction { Do = "open", Project = project });
                await DoAsync(window, "showTab", tab: "Explorer");
                await DoAsync(window, "setView", mode: "PeptideTic");
                await DoAsync(window, "setColour", mode: "Plate");
                before = await LookAsync(window, project);

                // Priors in the reference browser that no stored label was made with, as after a reopen whose browser
                // was not opened: a classification run now would give other labels.
                var browser = ProjectWindow.Field<ProjectBrowser2>(window, "ProjectBrowserDialog");
                var omic = ProjectWindow.Field<OmicBrowserControl>(browser, "OmicBrowser");
                string favoured = before.Labels.Values.Select(v => v.Split(' ')[0]).First(t => t.Length > 0);
                omic.SetPriorWeights(before.Labels.Values.Select(v => v.Split(' ')[0]).Where(t => t.Length > 0).Distinct()
                    .ToDictionary(t => t, t => t == favoured ? 1.0 : 0.01));

                await DoAsync(window, "excludeRun", run: Run, from: "explorer");
                unticked = await LookAsync(window, project);

                await ProjectWindow.RunActionAsync(window, new ScriptAction { Do = "open", Project = project });
                await DoAsync(window, "showTab", tab: "Explorer");
                await DoAsync(window, "setView", mode: "PeptideTic");
                await DoAsync(window, "setColour", mode: "Plate");
                reopened = await LookAsync(window, project);

                await DoAsync(window, "restoreRun", run: Run, from: "explorer");
                tickedBack = await LookAsync(window, project);
            }
            finally
            {
                window.Close();
            }
        });

        Assert.Empty(AppMessageBox.RecordedMessages.Where(m => m.IsProblem));
        Assert.True(before.Labels.ContainsKey(Run) && before.Labels.Count > 1, $"nothing to count: {before.Labels.Count} labels");
        Assert.Equal("Plate", before.ColourMode);
        Assert.False(before.HistogramGrey || before.PointGrey, $"grey before any exclusion: {before}");
        Assert.True(before.PointSelected && before.RowIncluded == true && before.InFilteredData, $"not listed and counted: {before}");
        Assert.Equal("", before.ExcludedInProject);

        var others = before.Labels.Where(kv => kv.Key != Run).ToDictionary(kv => kv.Key, kv => kv.Value);
        foreach (var (name, seen) in new[] { ("unticked", unticked), ("reopened", reopened) })
        {
            Assert.Equal(others, seen.Labels);   // the run's label is not counted, every other is as it was
            Assert.Equal("Plate", seen.ColourMode);
            Assert.True(seen.HistogramGrey, $"{name}: histogram bar not grey");
            Assert.True(seen.PointGrey && seen.PointSelected, $"{name}: point grey {seen.PointGrey}, selected {seen.PointSelected}");
            Assert.True(seen.RowIncluded == false, $"{name}: grid row {seen.RowIncluded?.ToString() ?? "missing"}");
            Assert.False(seen.InFilteredData, name);
            Assert.Equal(Run, seen.ExcludedInProject);
        }

        Assert.Equal(before.Labels, tickedBack.Labels);
        Assert.Equal(before with { Labels = tickedBack.Labels }, tickedBack);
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
                await DoAsync(window, "showTab", tab: "Explorer");
                await DoAsync(window, "setView", mode: "PeptideTic");
                var explorer = ProjectWindow.Field<PeptideTicControl>(window, "PeptideTicTab");
                var grid = ProjectWindow.Field<SelectedPointsGridControl>(explorer, "SelectedPointsGridPanel");

                await DoAsync(window, "excludeRun", run: Run, from: "histogram");
                afterExclude = await new ProjectDatabaseService(project).LoadExcludedRunsAsync();
                rowAfterExclude = Rows(grid)?.SingleOrDefault(r => r.RunName == Run)?.IsIncluded;

                // The histogram's clear button, after its confirmation.
                typeof(MainWindow).GetMethod("MainControlTab_ClearExclusionsRequested",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                    .Invoke(window, [ProjectWindow.Field<MainControl>(window, "MainControlTab"), EventArgs.Empty]);
                await DoAsync(window, "wait");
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

    /// <summary>
    /// The embedding leaves out the runs excluded by hand, from a copy taken when it starts: the cohort is one cell
    /// smaller, the run is not among the embedded runs, a change to the set afterwards does not reach the computation,
    /// and the content key tells the two cohorts apart.
    /// </summary>
    [Fact]
    public void TheEmbeddingLeavesOutRunsExcludedByHand()
    {
        var data = SyntheticProject.Create(30, 40, seed: 151);
        string excluded = data.RawFileNames[7];
        ScatterPlotOptions Options(HashSet<string>? byHand) => new()
        {
            UsePcaView = true,
            ExcludedByHandRuns = byHand,
            DimRedSettings = DimensionReductionSettings.CreateDefaults(),
        };

        var all = new EmbeddingEngine(Options(null), hvpProteinIds: null, hideUnselected: false);
        all.ComputePca(data);
        var set = new HashSet<string> { excluded };
        var options = Options(set);
        var without = new EmbeddingEngine(options, hvpProteinIds: null, hideUnselected: false);
        set.Add(data.RawFileNames[8]);   // after the engine took its copy
        without.ComputePca(data);

        Assert.Equal(30, all.EmbeddingCohortSize);
        Assert.Equal(29, without.EmbeddingCohortSize);
        Assert.DoesNotContain(excluded, without.DimRedRawFiles);
        Assert.Contains(data.RawFileNames[8], without.DimRedRawFiles);
        Assert.NotEqual(EmbeddingEngine.ContentKey(data, Options(null), null, false),
            EmbeddingEngine.ContentKey(data, Options([excluded]), null, false));
    }

    /// <summary>A marker-only project: classifying on markers again scores every run but the excluded one.</summary>
    [DataFact]
    public async Task MarkerClassificationDoesNotScoreAnExcludedRun()
    {
        string project = ProjectWindow.CopyGroundTruth2(_folder);
        var markers = new MarkerClassificationService(project);
        await markers.SaveClassAsync(new MarkerClass { Name = "Epithelial", Genes = ["KRT8", "KRT18", "EPCAM", "KRT19"] });
        await markers.SaveClassAsync(new MarkerClass { Name = "Housekeeping", Genes = ["ACTB", "GAPDH", "TUBB", "PKM"] });

        int scoredBefore = (await markers.ClassifyAndStoreAsync()).Values.Sum();
        var labelsBefore = await new CellTypeClassificationService(project).LoadCellTypeClassificationsAsync();
        Assert.True(await new ProjectDatabaseService(project).ExcludeRunAsync(Run, DataFilterService.ExcludedByHandReason));
        int scoredAfter = (await markers.ClassifyAndStoreAsync()).Values.Sum();
        var labelsAfter = await new CellTypeClassificationService(project).LoadCellTypeClassificationsAsync();

        Assert.Equal(GroundTruth2.Data.RawFileNames.Count, scoredBefore);
        Assert.Contains(Run, labelsBefore.Keys);
        Assert.Equal(scoredBefore - 1, scoredAfter);
        Assert.DoesNotContain(Run, labelsAfter.Keys);
        Assert.Equal(scoredAfter, labelsAfter.Count);
    }

    /// <summary>
    /// The whole round trip with the embedding, on the real window: untick a run in Selected Points, then the UMAP has one
    /// cell less and the run is not in it, the Explorer counts one label less, the histogram bar is grey; all of it holds
    /// after reopen, and ticking the run back puts everything back. Two embeddings of GroundTruth2, so opt-in.
    /// </summary>
    [BenchmarkFact]
    [Trait(TestCategory.Name, TestCategory.Slow)]
    public async Task UntickInSelectedPointsLeavesTheUmapAndHoldsAfterReopenUntilTickedBack()
    {
        string project = ProjectWindow.CopyGroundTruth2(_folder);
        await ProjectWindow.WriteGroundTruth2ReferenceAsync(_folder, project);
        await LoadProject.ClassifyAsImportedAsync(project, Classification.GroundTruth2.Data);
        var seen = new List<(int Cells, bool InUmap, int Labels, bool Grey)>();

        await Sta.RunAsync(async () =>
        {
            MainWindow window = ProjectWindow.Create();
            var explorer = ProjectWindow.Field<PeptideTicControl>(window, "PeptideTicTab");
            var scatter = ProjectWindow.Field<ScatterPlotControl>(explorer, "ScatterPlot");
            async Task LookAtUmapAsync()
            {
                await DoAsync(window, "setView", mode: "UMAP");
                seen.Add((scatter.EmbeddingCohortSize, scatter.DataPoints.Any(p => p.RunName == Run),
                    explorer.GetCellTypePredictions()?.Count ?? 0,
                    window.DescribeViews().Single(v => v.View == "Protein Groups").RunSets["excludedByHand"].Contains(Run)));
                await DoAsync(window, "setView", mode: "PeptideTic");
            }
            try
            {
                await ProjectWindow.RunActionAsync(window, new ScriptAction { Do = "open", Project = project });
                await DoAsync(window, "showTab", tab: "Explorer");
                await LookAtUmapAsync();
                await DoAsync(window, "excludeRun", run: Run, from: "explorer");
                await LookAtUmapAsync();
                await ProjectWindow.RunActionAsync(window, new ScriptAction { Do = "open", Project = project });
                await DoAsync(window, "showTab", tab: "Explorer");
                await LookAtUmapAsync();
                await DoAsync(window, "restoreRun", run: Run, from: "explorer");
                await LookAtUmapAsync();
            }
            finally
            {
                window.Close();
            }
        });

        var (cells, _, labels, _) = seen[0];
        Assert.True(cells > 0 && labels > 0 && seen[0].InUmap && !seen[0].Grey, $"before: {seen[0]}");
        Assert.Equal((cells - 1, false, labels - 1, true), seen[1]);
        Assert.Equal((cells - 1, false, labels - 1, true), seen[2]);
        Assert.Equal(seen[0], seen[3]);
    }
}
