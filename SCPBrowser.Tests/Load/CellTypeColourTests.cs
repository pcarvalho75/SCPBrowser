using System.Reflection;
using System.Windows.Media;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.State;

namespace SCPBrowser.Tests.Load;

/// <summary>
/// A cell type the user recoloured keeps its colour when the cells are classified again and after the project is
/// reopened: on the points and in the legend, which both draw from the Explorer's cell-type colour map.
/// </summary>
[Collection(TimingLogCollection.Name)] // serial with the other tests that open the main window
public sealed class CellTypeColourTests : IDisposable
{
    private readonly string _folder = TestData.NewScratchFolder("celltypecolour");
    private static readonly Color Chosen = Color.FromRgb(0x12, 0x34, 0x56);
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private sealed class NoProgress : IProgressReporter
    {
        public void ReportMessage(string message) { }
        public void ReportProgress(string progressDetail) { }
    }

    /// <summary>The colour the Explorer's map gives cell type <paramref name="cellType"/> (points and legend read it).</summary>
    private static Color? ExplorerColourOf(PeptideTicControl explorer, string cellType) =>
        ProjectWindow.Field<Dictionary<string, Color>>(explorer, "_cellTypeColorMap").TryGetValue(cellType, out var c) ? c : null;

    private static string LastDrawn = "";

    /// <summary>Brings the Explorer's tab to the front, as a user looking at the points has it, so that it lays out and draws.</summary>
    private static void ShowExplorerTab(MainWindow window, PeptideTicControl explorer)
    {
        var tabs = ProjectWindow.Field<System.Windows.Controls.TabControl>(window, "MainTabControl");
        tabs.SelectedItem = tabs.Items.OfType<System.Windows.Controls.TabItem>().Single(t => ReferenceEquals(t.Content, explorer)
            || (t.Content is System.Windows.DependencyObject d && IsAncestorOf(d, explorer)));
        window.UpdateLayout();
    }

    private static bool IsAncestorOf(System.Windows.DependencyObject root, System.Windows.DependencyObject node) =>
        System.Windows.LogicalTreeHelper.GetChildren(root).OfType<System.Windows.DependencyObject>()
            .Any(child => ReferenceEquals(child, node) || IsAncestorOf(child, node));

    /// <summary>The fill colours of the points the Explorer drew for the cells labelled <paramref name="cellType"/>.</summary>
    private static async Task<HashSet<Color>> DrawnColoursOfAsync(PeptideTicControl explorer, string cellType)
    {
        await explorer.WhenChartIdleAsync();
        var labels = explorer.GetCellTypePredictions() ?? [];
        var plot = ProjectWindow.Field<ScatterPlotControl>(explorer, "ScatterPlot");
        LastDrawn = $"{plot.DataPoints.Count} points; labels " + string.Join(",", labels.Values.GroupBy(r => r.TopCellType).Select(g => $"{g.Key}={g.Count()}"));
        return plot.DataPoints.Where(p => labels.TryGetValue(p.RunName, out var r) && r.TopCellType == cellType)
            .Select(p => p.FillColor).ToHashSet();
    }

    [Fact]
    public async Task ARecolouredCellTypeKeepsItsColourThroughAReclassifyAndAReopen()
    {
        string project = await LoadProject.CreateTwoPlateProjectAsync(_folder);
        Color? beforeRecolour = null, afterReclassify = null, afterReopen = null;
        HashSet<Color> pointsAfterReclassify = [], pointsAfterReopen = [];
        bool matrixTakesTheLegendColours = false;

        await Sta.RunAsync(async () =>
        {
            MainWindow window = ProjectWindow.Create();
            try
            {
                await LoadProject.OpenAsync(window, project);
                var explorer = ProjectWindow.Field<PeptideTicControl>(window, "PeptideTicTab");
                ShowExplorerTab(window, explorer);
                beforeRecolour = ExplorerColourOf(explorer, "A");

                // What the legend's colour picker does: set the colour in the map, then save the maps with the project.
                ProjectWindow.Field<Dictionary<string, Color>>(explorer, "_cellTypeColorMap")["A"] = Chosen;
                typeof(PeptideTicControl).GetMethod("SaveColorMapsAsync", Private)!.Invoke(explorer, null);
                var db = new ProjectDatabaseService(project);
                Assert.True(await LoadProject.UntilAsync(async () => ((await db.GetSettingAsync("CellTypeColors")) ?? "").Contains("A=123456")),
                    "The chosen colour was not saved with the project.");

                // Reclassify, as the reference browser's Reclassify button does.
                MethodInfo reclassify = typeof(MainWindow).GetMethod("ReclassifyAllRunsAsync", Private)!;
                await (Task<Dictionary<string, CellTypePredictionResult>?>)reclassify.Invoke(window,
                    ["Quantitative", null, null, null, new NoProgress()])!;
                afterReclassify = ExplorerColourOf(explorer, "A");
                pointsAfterReclassify = await DrawnColoursOfAsync(explorer, "A");
                matrixTakesTheLegendColours = ProjectWindow.Field<ProteinMatrixControl>(window, "ProteinMatrixTab").ConditionColorSource != null;
            }
            finally
            {
                window.Close();
            }

            MainWindow reopened = ProjectWindow.Create();
            try
            {
                await LoadProject.OpenAsync(reopened, project);
                var explorer = ProjectWindow.Field<PeptideTicControl>(reopened, "PeptideTicTab");
                ShowExplorerTab(reopened, explorer);
                afterReopen = ExplorerColourOf(explorer, "A");
                pointsAfterReopen = await DrawnColoursOfAsync(explorer, "A");
            }
            finally
            {
                reopened.Close();
            }
        });

        Assert.NotNull(beforeRecolour);
        Assert.NotEqual(Chosen, beforeRecolour);
        Assert.Equal(Chosen, afterReclassify);
        Assert.True(pointsAfterReclassify.SetEquals([Chosen]), LastDrawn + " / " + string.Join(",", pointsAfterReclassify));
        Assert.Equal(Chosen, afterReopen);
        Assert.Equal([Chosen], pointsAfterReopen);
        Assert.True(matrixTakesTheLegendColours, "The Protein Matrix is not given the Explorer's condition colours.");
    }
    [Fact]
    public async Task ARecolouredCellTypeIsDrawnInItsColourWhenTheProjectReopens()
    {
        // The restore puts the saved colours on after the cells are classified; its last redraw must draw them.
        string project = await LoadProject.CreateTwoPlateProjectAsync(_folder);
        await new ProjectDatabaseService(project).SetSettingAsync("CellTypeColors", "A=123456,B=AA0000");
        HashSet<Color> drawn = [];

        await Sta.RunAsync(async () =>
        {
            MainWindow window = ProjectWindow.Create();
            try
            {
                await LoadProject.OpenAsync(window, project);
                var explorer = ProjectWindow.Field<PeptideTicControl>(window, "PeptideTicTab");
                ShowExplorerTab(window, explorer);
                drawn = await DrawnColoursOfAsync(explorer, "A");
            }
            finally
            {
                window.Close();
            }
        });

        Assert.True(drawn.SetEquals([Chosen]), LastDrawn + " / " + string.Join(",", drawn));
    }
    [Fact]
    public async Task AReopenedProjectsMatrixHeadersTakeTheRestoredConditionColour()
    {
        // Runs of condition Cond1 (even) and Cond2 (odd); Cond1 saved in a colour the legend would not give it.
        string project = await LoadProject.CreateTwoPlateProjectAsync(_folder);
        using (var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={project};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE raw_files SET biological_condition = CASE raw_file_id % 2 WHEN 0 THEN 'Cond2' ELSE 'Cond1' END";
            command.ExecuteNonQuery();
        }
        await new ProjectDatabaseService(project).SetSettingAsync("BioConditionColors", "Cond1=123456");
        Color expected = Color.FromRgb(255 - (255 - 0x12) * 3 / 10, 255 - (255 - 0x34) * 3 / 10, 255 - (255 - 0x56) * 3 / 10);

        Color? header = null;
        string? cond1Run = null;
        await Sta.RunAsync(async () =>
        {
            MainWindow window = ProjectWindow.Create();
            try
            {
                await LoadProject.OpenAsync(window, project);
                var tabs = ProjectWindow.Field<System.Windows.Controls.TabControl>(window, "MainTabControl");
                var matrix = ProjectWindow.Field<ProteinMatrixControl>(window, "ProteinMatrixTab");
                tabs.SelectedItem = tabs.Items.OfType<System.Windows.Controls.TabItem>().Single(t => ReferenceEquals(t.Content, matrix));
                window.UpdateLayout();
                // The matrix builds when its tab is shown: wait until it is in step with the session and has its columns.
                var matrixData = typeof(ProteinMatrixControl).GetField("_currentData", Private)!;
                var matrixGrid = ProjectWindow.Field<System.Windows.Controls.DataGrid>(matrix, "ProteinMatrixGrid");
                Assert.True(await LoadProject.UntilAsync(() => !matrix.IsBehindSession && matrixData.GetValue(matrix) != null && matrixGrid.Columns.Count > 1),
                    "The Protein Matrix was not built after its tab was shown.");

                var conditions = ProjectWindow.Field<ProteomicsData>(matrix, "_currentData").BiologicalConditionPerFile;
                cond1Run = conditions.First(kv => kv.Value == "Cond1").Key;
                var grid = ProjectWindow.Field<System.Windows.Controls.DataGrid>(matrix, "ProteinMatrixGrid");
                var column = grid.Columns.Single(c => Equals(c.Header?.ToString(), cond1Run));
                header = column.HeaderStyle?.Setters.OfType<System.Windows.Setter>()
                    .Where(st => st.Property == System.Windows.Controls.Control.BackgroundProperty)
                    .Select(st => ((SolidColorBrush)st.Value).Color).Cast<Color?>().SingleOrDefault();
            }
            finally
            {
                window.Close();
            }
        });

        Assert.NotNull(cond1Run);
        Assert.Equal(expected, header);
    }
}
