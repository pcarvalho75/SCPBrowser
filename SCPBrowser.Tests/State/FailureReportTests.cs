using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Data.Sqlite;
using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Classification;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.Load;

namespace SCPBrowser.Tests.State;

/// <summary>
/// A step of the window that fails says so: one message that names what was not done, and a record in the error log beside
/// the project. Before, seven of them were written to a debugger only, and the first wait of some handlers ended in the
/// general "Something went wrong" message. The failures are made by the project database itself (a table that is gone, a
/// write it refuses), so each comes at once.
/// </summary>
[Collection(TimingLogCollection.Name)] // serial with the other tests that open the main window
public sealed class FailureReportTests : IDisposable
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private const string LoseQuantities = "ALTER TABLE protein_quant_summary RENAME TO protein_quant_summary_gone";
    private const string LoseImports = "ALTER TABLE parquet_imports RENAME TO parquet_imports_gone";
    private const string LoseExclusions = "ALTER TABLE excluded_runs RENAME TO excluded_runs_gone";
    private readonly string _folder = TestData.NewScratchFolder("failures");

    public void Dispose()
    {
        SqlitePools.ReleaseFolder(_folder);
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static void Execute(string path, string sql)
    {
        using var connection = new SqliteConnection($"Data Source={path};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static object? Call(MainWindow window, string method, params object?[] arguments) =>
        typeof(MainWindow).GetMethod(method, Private)!.Invoke(window, arguments);

    /// <summary>
    /// Opens <paramref name="project"/>, breaks its database with <paramref name="breakSql"/> and runs
    /// <paramref name="act"/>; returns the messages that came, waiting for the first (a handler cannot be awaited).
    /// </summary>
    private static async Task<List<AppMessage>> MessagesOfAsync(string project, string breakSql, Func<MainWindow, Task> act)
    {
        List<AppMessage> said = [];
        await Sta.RunAsync(async () =>
        {
            MainWindow window = ProjectWindow.Create();
            try
            {
                await LoadProject.OpenAsync(window, project);
                await ProjectWindow.Field<PeptideTicControl>(window, "PeptideTicTab").WhenChartIdleAsync();
                Execute(project, breakSql);
                using var messages = TestMessages.Start();
                await act(window);
                for (int i = 0; i < 500 && messages.Count == 0; i++)
                    await Task.Delay(20);
                said = messages.ToList();
            }
            finally
            {
                window.Close();
            }
        });
        return said;
    }

    /// <summary>One message that says <paramref name="what"/> and why, and the same in the log beside the project.</summary>
    private static void AssertReported(List<AppMessage> messages, string project, string what, string why)
    {
        var message = Assert.Single(messages);
        Assert.True(message.IsProblem);
        Assert.Contains(what, message.Text);
        Assert.Contains(why, message.Text);
        string log = Path.Combine(Path.GetDirectoryName(project)!, "scpbrowser-errors.log");
        Assert.Contains(log, message.Text);
        Assert.Contains(what, File.ReadAllText(log));
    }

    [Fact]
    public async Task ACutoffThatCannotBeSavedIsNotAppliedAndTheSliderGoesBack()
    {
        string project = await LoadProject.CreateTwoPlateProjectAsync(_folder, contaminatedRuns: true);
        double inForce = -1, slider = -1;

        var messages = await MessagesOfAsync(project,
            "CREATE TRIGGER refuse BEFORE INSERT ON project_settings WHEN NEW.setting_key = 'ContaminantRatioCutoff' BEGIN SELECT RAISE(ABORT, 'disk full'); END",
            window =>
            {
                var control = ProjectWindow.Field<Slider>(ProjectWindow.Field<PeptideTicControl>(window, "PeptideTicTab"), "ContaminantCutoffSlider");
                control.Value = 30;
                Call(window, "PeptideTicTab_ContaminantRatioCutoffChanged", null, 0.3);
                inForce = LoadProject.Filters(window).ContaminantRatioCutoff;
                slider = control.Value;
                return Task.CompletedTask;
            });

        AssertReported(messages, project, "could not be saved, so it was not applied", "disk full");
        Assert.Equal(1.0, inForce);    // 0.3 before, with no cell removed
        Assert.Equal(100, slider);
    }

    /// <summary>The labels are cleared before the cells are classified again: when that fails, the user learns why there are none.</summary>
    [Fact]
    public async Task MarkerLabelsThatCannotBeMadeAgainAreReported()
    {
        string project = await LoadProject.CreateTwoPlateProjectAsync(_folder, withReference: false);
        await LoadProject.StoreMarkerLabelsAsync(project);
        await new MarkerClassificationService(project).SaveClassAsync(new MarkerClass { Name = "Alpha", Genes = [TestProjects.Gene(0)] });
        SqlitePools.Release(project);

        var messages = await MessagesOfAsync(project, LoseQuantities, window =>
        {
            // The list the data were filtered with is another one than the list in use: what a new contaminant leaves.
            LoadProject.Filters(window).OriginalData!.ContaminantIds = new(StringComparer.OrdinalIgnoreCase) { "P0000" };
            Call(window, "ProteinMatrixTab_ContaminantsUpdated", null, EventArgs.Empty);
            return Task.CompletedTask;
        });

        var message = Assert.Single(messages);
        Assert.True(message.IsProblem);
        Assert.Contains("protein_quant_summary", message.Text);
    }

    [Fact]
    public async Task MarkerLabelsThatCannotBeShownAreReported()
    {
        string project = await LoadProject.CreateTwoPlateProjectAsync(_folder);

        var messages = await MessagesOfAsync(project, LoseImports, window =>
        {
            Call(window, "ProjectBrowserDialog_MarkerCellsClassified", window, EventArgs.Empty);
            return Task.CompletedTask;
        });

        AssertReported(messages, project, "the Explorer could not show the labels", "parquet_imports");
    }

    [Fact]
    public async Task DiscardsThatDoNotReachTheAnalysesAreReported()
    {
        string project = await LoadProject.CreateTwoPlateProjectAsync(_folder);

        var messages = await MessagesOfAsync(project, LoseExclusions, window => (Task)Call(window, "TakeViewerExclusionsAsync", project)!);

        AssertReported(messages, project, "The discarded cells are stored in the project", "excluded_runs");
    }

    /// <summary>A reference made from this project's runs needs to know which blanks are excluded: unread is not "none".</summary>
    [Fact]
    public async Task ExcludedRunsThatCannotBeReadEndTheReferenceImport()
    {
        string project = await LoadProject.CreateTwoPlateProjectAsync(_folder);
        await new NegativeControlSettings { Conditions = ["Blank"] }.SaveAsync(new ProjectDatabaseService(project));
        SqlitePools.Release(project);
        Exception? failure = null;

        await Sta.RunAsync(async () =>
        {
            MainWindow window = ProjectWindow.Create();
            try
            {
                await LoadProject.OpenAsync(window, project);
                var data = ProjectWindow.Field<MainControl>(window, "MainControlTab").LoadedData!;
                Execute(project, LoseExclusions);
                failure = await Record.ExceptionAsync(() => (Task)Call(window, "ApplyProjectNegativeControlsAsync", data, new Dictionary<string, string>())!);
            }
            finally
            {
                window.Close();
            }
        });

        Assert.IsType<SqliteException>(failure);
    }

    /// <summary>The menu commands that read the project before their dialog opens name the command that failed.</summary>
    [Theory]
    [InlineData("ImportParquet_Click", "The import of search results")]
    [InlineData("ImportGeneMatrix_Click", "The import of an Excel gene matrix")]
    public async Task ACommandWhoseFirstReadFailsIsNamed(string handler, string what)
    {
        string project = await LoadProject.CreateTwoPlateProjectAsync(_folder);

        var messages = await MessagesOfAsync(project, LoseImports, window =>
        {
            Call(window, handler, null, new RoutedEventArgs());
            return Task.CompletedTask;
        });

        AssertReported(messages, project, what, "parquet_imports");
    }

    /// <summary>Work overtaken by newer work did not fail, and a failure of a project closed since is for the log only.</summary>
    [Fact]
    public async Task OvertakenWorkAndAClosedProjectRaiseNoMessage()
    {
        string project = await LoadProject.CreateTwoPlateProjectAsync(_folder);
        int said = -1;

        await Sta.RunAsync(async () =>
        {
            MainWindow window = ProjectWindow.Create();
            try
            {
                await LoadProject.OpenAsync(window, project);
                var session = ProjectWindow.Field<ProjectSession>(window, "_session");
                using var messages = TestMessages.Start();
                Call(window, "ReportFailure", session, "overtaken step", new OperationCanceledException());
                Call(window, "CloseProject");
                App.CurrentProjectPath = project;   // the log of this test stays in its folder
                Call(window, "ReportFailure", session, "late step", new InvalidOperationException("late"));
                App.CurrentProjectPath = null;
                said = messages.Count;
            }
            finally
            {
                window.Close();
            }
        });

        Assert.Equal(0, said);
        string log = File.ReadAllText(Path.Combine(_folder, "scpbrowser-errors.log"));
        Assert.Contains("late step", log);
        Assert.DoesNotContain("overtaken step", log);
    }
}
