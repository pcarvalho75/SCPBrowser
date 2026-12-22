using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Data.Sqlite;
using SCPBrowser.Controls;
using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.Load;

namespace SCPBrowser.Tests.State;

/// <summary>
/// A save of zones, an apply of discards or a review that ends after another run or cell was chosen is written for the run
/// or cell it was made for, and changes nothing of what is shown for the one chosen since. The write is held back at the
/// viewer's own gate; the viewer is built, never shown.
/// </summary>
public sealed class CellViewerLateWritesTests : IDisposable
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private readonly string _folder = TestData.NewScratchFolder("cellviewerlate");
    private string ProjectPath => Path.Combine(_folder, "project.db");

    public void Dispose()
    {
        SqlitePools.ReleaseFolder(_folder);
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    /// <summary>Two cellenONE runs: run 1 with two linked cells, both discarded, and an ejection line at 100; run 2 with three cells and 200.</summary>
    private async Task<CellPlateViewerControl> ViewerOnRun1Async()
    {
        var database = new ProjectDatabaseService(ProjectPath);
        await database.CreateProjectAsync("cells", "");
        var plates = new PlateService(ProjectPath);
        int plate1 = await plates.CreatePlateAsync(new PlateInfo { PlateName = "Plate 1" });
        int plate2 = await plates.CreatePlateAsync(new PlateInfo { PlateName = "Plate 2" });
        await database.EnsureCellenOneTablesExistAsync();
        await database.EnsureExcludedRunsTableExistsAsync();
        using (var connection = new SqliteConnection($"Data Source={ProjectPath};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = $@"
                INSERT INTO parquet_imports (plate_id, file_name, file_hash, import_timestamp, row_count, protein_count, cell_count, column_mapping)
                    VALUES ({plate1}, 'report.parquet', 'x', '2026-12-21', 0, 0, 2, '{{}}');
                INSERT INTO raw_files (import_id, plate_id, raw_file_name, biological_condition) VALUES (1, {plate1}, 'r1', 'A'), (1, {plate1}, 'r2', 'A');
                INSERT INTO cellenone_runs (cellenone_run_id, plate_id, ejection_bound) VALUES (1, {plate1}, 100), (2, {plate2}, 200);
                INSERT INTO isolated_cells (cellenone_run_id, plate_id, drop_no, target_well, raw_file_id, review_status)
                    VALUES (1, {plate1}, 1, 'A1', 1, 'discard'), (1, {plate1}, 2, 'A2', 2, 'discard'),
                           (2, {plate2}, 1, 'B1', NULL, NULL), (2, {plate2}, 2, 'B2', NULL, NULL), (2, {plate2}, 3, 'B3', NULL, NULL);";
            command.ExecuteNonQuery();
        }
        var viewer = new CellPlateViewerControl();
        await viewer.Initialize(ProjectPath);
        await ShowRunAsync(viewer, 1);
        return viewer;
    }

    private static List<IsolatedCell> Cells(CellPlateViewerControl viewer) =>
        (List<IsolatedCell>)typeof(CellPlateViewerControl).GetField("_cells", Private)!.GetValue(viewer)!;

    private static async Task ShowRunAsync(CellPlateViewerControl viewer, int run)
    {
        var runs = (ComboBox)viewer.FindName("RunCombo");
        runs.SelectedItem = ((IEnumerable<CellRunSummary>)runs.ItemsSource).Single(r => r.CellenOneRunId == run);
        Assert.True(await LoadProject.UntilAsync(() => Cells(viewer).Count == run + 1), $"Run {run} did not load.");
    }

    /// <summary>Holds the <paramref name="nth"/> use of the project by a button (counted from 1) until it is released.</summary>
    private static (Task Reached, TaskCompletionSource Release) Hold(CellPlateViewerControl viewer, int nth)
    {
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int uses = 0;
        typeof(CellPlateViewerControl).GetField("_beforeProjectUseForTest", Private)!.SetValue(viewer, new Func<Task>(() =>
        {
            if (++uses != nth)
                return Task.CompletedTask;
            reached.TrySetResult();
            return release.Task;
        }));
        return (reached.Task, release);
    }

    private sealed record Shown(string Info, string Counts, int? Ejection, object ApplyButton, bool ApplyEnabled);

    private static Shown Look(CellPlateViewerControl viewer)
    {
        var apply = (Button)viewer.FindName("ApplyDiscardsButton");
        return new Shown(((TextBlock)viewer.FindName("InfoText")).Text, ((TextBlock)viewer.FindName("ReviewCountText")).Text,
            ((Xceed.Wpf.Toolkit.IntegerUpDown)viewer.FindName("EjBoundBox")).Value, apply.Content, apply.IsEnabled);
    }

    private string Read(string sql)
    {
        using var connection = new SqliteConnection($"Data Source={ProjectPath};Mode=ReadOnly;Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar()?.ToString() ?? "";
    }

    [Fact]
    public async Task ZonesSavedLateAreTheOldRuns_AndTheNewRunKeepsItsLineAndCounts()
    {
        Shown before = null!, after = null!;
        await Sta.RunAsync(async () =>
        {
            var viewer = await ViewerOnRun1Async();
            ((Xceed.Wpf.Toolkit.IntegerUpDown)viewer.FindName("EjBoundBox")).Value = 150;
            var (reached, release) = Hold(viewer, 1);
            var saving = (Task)typeof(CellPlateViewerControl).GetMethod("SaveBoundsAsync", Private)!.Invoke(viewer, null)!;
            await reached;
            await ShowRunAsync(viewer, 2);
            before = Look(viewer);
            release.SetResult();
            await saving;
            after = Look(viewer);
        });

        Assert.Contains("Plate 2", before.Info);
        Assert.Equal(before, after);
        Assert.Equal(("150", "200"), (Read("SELECT ejection_bound FROM cellenone_runs WHERE cellenone_run_id = 1"), Read("SELECT ejection_bound FROM cellenone_runs WHERE cellenone_run_id = 2")));
    }

    [Theory]
    [InlineData(1, "0", 0)]   // another run is chosen before the question: it is not asked, and nothing is excluded
    [InlineData(2, "2", 1)]   // after it was answered: the runs are excluded, and the window is told
    public async Task DiscardsAppliedLateChangeNothingShownOfTheNewRun(int heldAt, string excluded, int told)
    {
        Shown before = null!, after = null!;
        int raised = 0;
        List<AppMessage> asked = [];
        await Sta.RunAsync(async () =>
        {
            var viewer = await ViewerOnRun1Async();
            viewer.RunsExcluded += (_, _) => raised++;
            var (reached, release) = Hold(viewer, heldAt);
            using var messages = TestMessages.Start();
            ((Button)viewer.FindName("ApplyDiscardsButton")).RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            await reached;
            await ShowRunAsync(viewer, 2);
            before = Look(viewer);
            release.SetResult();
            var applying = typeof(CellPlateViewerControl).GetField("_applyingDiscards", Private);
            await LoadProject.UntilAsync(() => applying == null || !(bool)applying.GetValue(viewer)!);
            await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            after = Look(viewer);
            asked = messages.ToList();
        });

        Assert.Equal(before, after);
        Assert.Equal(excluded, Read("SELECT COUNT(*) FROM excluded_runs"));
        Assert.Equal(told, raised);
        Assert.Equal(told, asked.Count);
    }

    [Fact]
    public async Task AReviewSavedLateIsNotShownOnTheCellChosenSince()
    {
        string state = "", note = "", stored = "";
        await Sta.RunAsync(async () =>
        {
            var viewer = await ViewerOnRun1Async();
            await ShowRunAsync(viewer, 2);
            var select = typeof(CellPlateViewerControl).GetMethod("SelectCellAsync", Private)!;
            var cells = Cells(viewer).OrderBy(c => c.DropNo).ToList();
            await (Task)select.Invoke(viewer, [cells[0]])!;
            var (reached, release) = Hold(viewer, 1);
            ((TextBox)viewer.FindName("ReviewNoteBox")).Text = "two nuclei";
            var saving = (Task)typeof(CellPlateViewerControl).GetMethod("SetSelectedReviewAsync", Private)!.Invoke(viewer, ["discard"])!;
            await reached;
            typeof(CellPlateViewerControl).GetField("_selected", Private)!.SetValue(viewer, cells[1]);
            typeof(CellPlateViewerControl).GetMethod("UpdateReviewDetail", Private)!.Invoke(viewer, [cells[1]]);
            release.SetResult();
            await saving;
            state = ((TextBlock)viewer.FindName("ReviewStateText")).Text;
            note = ((TextBox)viewer.FindName("ReviewNoteBox")).Text;
        });
        stored = Read("SELECT group_concat(drop_no || ' ' || IFNULL(review_status, '-') || ' ' || IFNULL(review_note, '-'), '; ') FROM (SELECT * FROM isolated_cells WHERE cellenone_run_id = 2 ORDER BY drop_no)");

        Assert.Equal("not flagged", state);
        Assert.Equal("", note);
        Assert.Equal("1 discard two nuclei; 2 - -; 3 - -", stored);
    }
}
