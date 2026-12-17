using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Data.Sqlite;
using SCPBrowser.Controls;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.State;

namespace SCPBrowser.Tests.Load;

/// <summary>
/// A load of the open project that finds no data, or fails, leaves no run in any view: the analysis data, the filter
/// service, the Explorer, the labels, the Protein Matrix and the export panel are emptied together, and a failure reaches
/// the caller instead of passing for a reload that worked.
/// </summary>
[Collection(TimingLogCollection.Name)] // serial with the other tests that open the main window
public sealed class EmptyReloadTests : IDisposable
{
    private readonly string _folder = TestData.NewScratchFolder("emptyreload");

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static void Execute(string project, string sql)
    {
        using var connection = new SqliteConnection($"Data Source={project};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    /// <summary>The two-plate project with its runs split between conditions A (even runs) and B (odd runs).</summary>
    private async Task<string> ProjectWithConditionsAsync()
    {
        string project = await LoadProject.CreateTwoPlateProjectAsync(_folder);
        Execute(project, "UPDATE raw_files SET biological_condition = CASE WHEN raw_file_id % 2 = 0 THEN 'A' ELSE 'B' END");
        return project;
    }

    /// <summary>Every view of the window that holds a run of the project, by name; empty when none does.</summary>
    private static List<string> ViewsHoldingRuns(MainWindow window)
    {
        var held = new List<string>();
        var main = ProjectWindow.Field<MainControl>(window, "MainControlTab");
        if (main.AnalysisData != null) held.Add($"analysis data ({main.AnalysisData.RawFileNames.Count} runs)");
        if (main.LoadedData != null) held.Add($"loaded data ({main.LoadedData.RawFileNames.Count} runs)");
        var filters = LoadProject.Filters(window);
        if (filters.OriginalData != null) held.Add("filter service: loaded data");
        if (filters.PlateFilteredData != null) held.Add("filter service: plate stage");
        if (filters.ProteinCutoffFilteredData != null) held.Add("filter service: protein cutoff stage");
        if (filters.FilteredData != null) held.Add("filter service: filtered data");
        var explorer = ProjectWindow.Field<PeptideTicControl>(window, "PeptideTicTab");
        if (explorer.GetCurrentData() != null) held.Add($"Explorer ({explorer.GetCurrentData().RawFileNames.Count} runs)");
        if ((explorer.GetCellTypePredictions()?.Count ?? 0) > 0) held.Add("Explorer labels");
        if (ProjectWindow.Field<ProjectSession>(window, "_session").Predictions != null) held.Add("session labels");
        if (ProjectWindow.Field<ProteinMatrixControl>(window, "ProteinMatrixTab").DescribeState().HasData) held.Add("Protein Matrix");
        if (ProjectWindow.Field<ExportPLPControl>(window, "ExportPLPControl").DescribeState().HasData) held.Add("export panel");
        if (BrowserPlotsHoldData(window)) held.Add("Project Browser plots");
        return held;
    }

    /// <summary>
    /// Whether a plot of the Project Browser (identifications per run, on its Plate Data and Conditions tabs) holds loaded
    /// data. The browser's run lists are the project's database, not the loaded data.
    /// </summary>
    private static bool BrowserPlotsHoldData(MainWindow window)
    {
        var browser = ProjectWindow.Field<ProjectBrowser2>(window, "ProjectBrowserDialog");
        var data = typeof(IdentificationsPanel).GetField("_data", BindingFlags.Instance | BindingFlags.NonPublic)!;
        return data.GetValue(ProjectWindow.Field<IdentificationsPanel>(ProjectWindow.Field<PlateBrowserControl>(browser, "PlateBrowser"), "IdentificationsPlot")) != null
            || data.GetValue(ProjectWindow.Field<IdentificationsPanel>(ProjectWindow.Field<ConditionsBrowserControl>(browser, "ConditionsBrowser"), "IdentificationsPlot")) != null;
    }

    /// <summary>
    /// Opens the project with the export panel built and, unless asked not to, the Project Browser open, and checks that
    /// every view holds its runs.
    /// </summary>
    private static async Task OpenWithEveryViewFilledAsync(MainWindow window, string project, bool openBrowser = true)
    {
        await LoadProject.OpenAsync(window, project);
        await ProjectWindow.Field<PeptideTicControl>(window, "PeptideTicTab").WhenChartIdleAsync();
        Assert.True(await ProjectWindow.Field<ExportPLPControl>(window, "ExportPLPControl").RebuildNowAsync(), "The export panel found no data.");
        if (openBrowser)
        {
            await ProjectWindow.RunActionAsync(window, new ScriptAction { Do = "openProjectBrowser" });
            Assert.True(await LoadProject.UntilAsync(() => BrowserPlotsHoldData(window)), "The Project Browser did not show the loaded data.");
        }
        Assert.Equal(openBrowser ? 12 : 11, ViewsHoldingRuns(window).Count);   // every view checked holds the runs
    }

    /// <summary>Waits until no view holds a run (the Project Browser reads again after the data changed); returns those that still do.</summary>
    private static async Task<List<string>> ViewsHoldingRunsOnceSettledAsync(MainWindow window)
    {
        await LoadProject.UntilAsync(() => ViewsHoldingRuns(window).Count == 0);
        return ViewsHoldingRuns(window);
    }

    /// <summary>Whether <paramref name="element"/> is on screen within <paramref name="root"/>: it and every parent up to the root are visible.</summary>
    private static bool OnScreen(FrameworkElement element, FrameworkElement root)
    {
        for (FrameworkElement? e = element; e != null; e = e.Parent as FrameworkElement)
        {
            if (e.Visibility != Visibility.Visible)
                return false;
            if (ReferenceEquals(e, root))
                return true;
        }
        return false;
    }

    /// <summary>Text of the blank-run checklist, including the protein counts drawn inside each checkbox.</summary>
    private static List<string> BlankRunLines(Panel panel)
    {
        var lines = new List<string>();
        foreach (object child in panel.Children)
        {
            if (child is TextBlock block)
                lines.Add(block.Text);
            else if (child is CheckBox box && box.Content is TextBlock content)
            {
                var text = "";
                foreach (var inline in content.Inlines)
                    if (inline is System.Windows.Documents.Run run)
                        text += run.Text;
                lines.Add(text);
            }
        }
        return lines;
    }

    [Fact]
    public async Task DeletingTheLastConditionLeavesNoRunInAnyView()
    {
        string project = await ProjectWithConditionsAsync();
        List<string> held = [];
        await Sta.RunAsync(async () =>
        {
            MainWindow window = ProjectWindow.Create();
            try
            {
                await OpenWithEveryViewFilledAsync(window, project);

                // What the Project Browser does on Delete: the cascade, then the reload of the project's data.
                var parquet = new ParquetDataService(project);
                await parquet.DeleteConditionCascadeAsync("A");
                await parquet.DeleteConditionCascadeAsync("B");
                await window.ReloadProjectDataAsync();

                held = await ViewsHoldingRunsOnceSettledAsync(window);
                Assert.False(await ProjectWindow.Field<ExportPLPControl>(window, "ExportPLPControl").RebuildNowAsync(),
                    "The export panel still has data to export.");
                Assert.True(await LoadProject.UntilAsync(() => !ProjectWindow.Field<ProjectBrowser2>(window, "ProjectBrowserDialog").DescribeState().HasData),
                    "The Project Browser still lists runs the project no longer has.");
            }
            finally
            {
                window.Close();
            }
        });
        SqlitePools.Release(project);
        Assert.Empty(held);
    }

    [Fact]
    public async Task AReloadWhoseDataFileCannotBeReadFailsAndLeavesNoRunInAnyView()
    {
        string project = await ProjectWithConditionsAsync();
        List<string> held = [];
        Exception? failure = null;
        int messages = -1;
        bool browserOpen = false, browserEnabled = false;
        int browserRuns = -1;
        await Sta.RunAsync(async () =>
        {
            MainWindow window = ProjectWindow.Create();
            try
            {
                await OpenWithEveryViewFilledAsync(window, project);

                File.WriteAllBytes(Path.Combine(_folder, "imports", "report.parquet"), "not a report"u8.ToArray());
                int before = AppMessageBox.RecordedMessages.Count;
                failure = await Record.ExceptionAsync(() => window.ReloadProjectDataAsync());
                // The reload's caller tells the user, once: the reload itself shows nothing.
                messages = AppMessageBox.RecordedMessages.Count - before;
                held = await ViewsHoldingRunsOnceSettledAsync(window);
                // The project's runs are still registered: the browser lists them, so the import can be deleted or replaced.
                var browser = ProjectWindow.Field<ProjectBrowser2>(window, "ProjectBrowserDialog");
                browserOpen = browser.Visibility == Visibility.Visible;
                browserEnabled = ProjectWindow.Field<MenuItem>(window, "ProjectBrowserMenuItem").IsEnabled;
                browserRuns = browser.DescribeState().RunsShown.Count;
            }
            finally
            {
                window.Close();
            }
        });
        SqlitePools.Release(project);
        Assert.IsType<InvalidOperationException>(failure);
        Assert.Contains("could not be read", failure!.Message);
        Assert.Equal(0, messages);
        Assert.Empty(held);
        Assert.True(browserOpen && browserEnabled, "The Project Browser, the way to delete the import, is no longer reachable.");
        Assert.Equal(LoadProject.Runs, browserRuns);
    }

    [Fact]
    public async Task AFailedReloadDropsTheBlankChecklistProteinCounts()
    {
        string project = await ProjectWithConditionsAsync();
        int proteinLines = -1, checks = -1;
        bool browserOpen = false, browserEnabled = false, overlapGone = false;
        await Sta.RunAsync(async () =>
        {
            MainWindow window = ProjectWindow.Create();
            try
            {
                await OpenWithEveryViewFilledAsync(window, project);
                var browser = ProjectWindow.Field<ProjectBrowser2>(window, "ProjectBrowserDialog");
                var conditions = ProjectWindow.Field<ConditionsBrowserControl>(browser, "ConditionsBrowser");
                var list = (ListBox)conditions.FindName("ConditionsListBox");
                list.SelectedItem = list.Items[0];
                ((CheckBox)conditions.FindName("NegativeControlCheckBox")).IsChecked = true;
                var panel = (Panel)conditions.FindName("BlankRunsPanel");
                Assert.True(await LoadProject.UntilAsync(() => BlankRunLines(panel).Any(t => t.Contains("protein groups"))),
                    "The blank checklist did not show protein counts from the loaded data.");
                // The other parts of the tab drawn from the loaded data: the chart of proteins left after removing each
                // condition, and the selected condition's "proteins after removal" tile.
                var chart = (FrameworkElement)conditions.FindName("OverlapChartSection");
                var tile = (TextBlock)conditions.FindName("StatProteinsAfterText");
                Assert.True(await LoadProject.UntilAsync(() => OnScreen(chart, conditions) && OnScreen(tile, conditions) && tile.Text != "n/a"),
                    "The Conditions tab did not show the overlap of the loaded data.");

                File.WriteAllBytes(Path.Combine(_folder, "imports", "report.parquet"), "not a report"u8.ToArray());
                await Record.ExceptionAsync(() => window.ReloadProjectDataAsync());
                Assert.True(await LoadProject.UntilAsync(() =>
                        ((TextBlock)conditions.FindName("NcIntroText")).Text ==
                        "Negative controls are available when the project data is loaded."),
                    "The blank checklist did not switch to the unloaded state.");
                var lines = BlankRunLines(panel);
                proteinLines = lines.Count(t => t.Contains("protein groups"));
                checks = panel.Children.OfType<CheckBox>().Count();
                overlapGone = await LoadProject.UntilAsync(() => !OnScreen(chart, conditions) && (!OnScreen(tile, conditions) || tile.Text == "n/a"));
                browserOpen = browser.Visibility == Visibility.Visible;
                browserEnabled = ProjectWindow.Field<MenuItem>(window, "ProjectBrowserMenuItem").IsEnabled;
            }
            finally
            {
                window.Close();
            }
        });
        SqlitePools.Release(project);
        Assert.Equal(0, proteinLines);
        Assert.Equal(0, checks);
        Assert.True(overlapGone, "The overlap chart or the proteins-after-removal tile still shows the earlier load.");
        Assert.True(browserOpen && browserEnabled, "The Project Browser, the way to delete the import, is no longer reachable.");
    }

    [Fact]
    public async Task AFailedRebuildForTheNegativeControlsIsReportedAndLeavesNoRunInAnyView()
    {
        string project = await ProjectWithConditionsAsync();
        List<string> held = [], problems = [];
        await Sta.RunAsync(async () =>
        {
            MainWindow window = ProjectWindow.Create();
            try
            {
                // The Project Browser stays closed: this test takes away the plates table it reads.
                await OpenWithEveryViewFilledAsync(window, project, openBrowser: false);

                // The rebuild reads the project's plates; without them it fails after the data is in memory.
                using (var connection = new SqliteConnection($"Data Source={project};Pooling=False"))
                {
                    connection.Open();
                    using var command = connection.CreateCommand();
                    command.CommandText = "PRAGMA foreign_keys = OFF; DROP TABLE plates;";
                    command.ExecuteNonQuery();
                }
                int before = AppMessageBox.RecordedMessages.Count;
                typeof(MainWindow).GetMethod("ProjectBrowserDialog_NegativeControlsApplied", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(window, [window, EventArgs.Empty]);
                Assert.True(await LoadProject.UntilAsync(() => AppMessageBox.RecordedMessages.Skip(before).Any(m => m.IsProblem)),
                    "The failed rebuild was not reported.");
                await ProjectWindow.RunActionAsync(window, new ScriptAction { Do = "wait", Value = 0 });

                problems = AppMessageBox.RecordedMessages.Skip(before).Where(m => m.IsProblem).Select(m => m.Caption).ToList();
                held = ViewsHoldingRuns(window);
            }
            finally
            {
                window.Close();
            }
        });
        SqlitePools.Release(project);
        Assert.Equal(["Negative Controls"], problems);
        Assert.Empty(held);
    }

    [Fact]
    public async Task AProjectWhoseDataFileCannotBeReadOpensWithNoRunAndOneMessage()
    {
        string project = await ProjectWithConditionsAsync();
        File.WriteAllBytes(Path.Combine(_folder, "imports", "report.parquet"), "not a report"u8.ToArray());
        List<string> held = [], problems = [];
        bool open = false;
        await Sta.RunAsync(async () =>
        {
            MainWindow window = ProjectWindow.Create();
            try
            {
                int before = AppMessageBox.RecordedMessages.Count;
                await ProjectWindow.OpenAsync(window, project);
                problems = AppMessageBox.RecordedMessages.Skip(before).Where(m => m.IsProblem).Select(m => m.Text).ToList();
                open = window.HasOpenProject;
                held = ViewsHoldingRuns(window);
            }
            finally
            {
                window.Close();
            }
        });
        SqlitePools.Release(project);
        // The project stays open, so that its import can be deleted or replaced from it.
        Assert.True(open);
        Assert.Single(problems);
        Assert.StartsWith("Error reading file:", problems[0]);
        Assert.Empty(held);
    }
}
