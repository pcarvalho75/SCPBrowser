using System.Reflection;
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
        return held;
    }

    /// <summary>Opens the project with the export panel built, and checks that every view holds its runs.</summary>
    private static async Task OpenWithEveryViewFilledAsync(MainWindow window, string project)
    {
        await LoadProject.OpenAsync(window, project);
        await ProjectWindow.Field<PeptideTicControl>(window, "PeptideTicTab").WhenChartIdleAsync();
        Assert.True(await ProjectWindow.Field<ExportPLPControl>(window, "ExportPLPControl").RebuildNowAsync(), "The export panel found no data.");
        Assert.Equal(11, ViewsHoldingRuns(window).Count);   // every view checked holds the runs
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

                held = ViewsHoldingRuns(window);
                Assert.False(await ProjectWindow.Field<ExportPLPControl>(window, "ExportPLPControl").RebuildNowAsync(),
                    "The export panel still has data to export.");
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
                held = ViewsHoldingRuns(window);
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
                await OpenWithEveryViewFilledAsync(window, project);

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
