using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using Microsoft.Data.Sqlite;
using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.State;

/// <summary>
/// In the Reconcile Cells dialog the rows, the run names and the run written to always belong together: a slow read of a
/// run left meanwhile shows nothing, the actions are off while a run is read or links are saved, and a long message
/// leaves every button inside the window. The dialog is built, never shown.
/// </summary>
public sealed class ReconcileRunSwitchTests : IDisposable
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private readonly string _folder = TestData.NewScratchFolder("reconcileswitch");
    private string ProjectPath => Path.Combine(_folder, "project.db");

    public void Dispose()
    {
        SqlitePools.ReleaseFolder(_folder);
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    /// <summary>
    /// Two cellenONE runs, each on its own plate: run 1 with drops 101 and 102 and MS runs a1 and a2, run 2 with drops 201
    /// and 202 and MS runs b1 and b2. Drop 101 is linked to a1 and drop 201 to b1.
    /// </summary>
    private async Task ProjectAsync()
    {
        var database = new ProjectDatabaseService(ProjectPath);
        await database.CreateProjectAsync("two runs", "");
        int one = await new PlateService(ProjectPath).CreatePlateAsync(new PlateInfo { PlateName = "Plate 1" });
        int two = await new PlateService(ProjectPath).CreatePlateAsync(new PlateInfo { PlateName = "Plate 2" });
        await database.EnsureCellenOneTablesExistAsync();
        using (var connection = new SqliteConnection($"Data Source={ProjectPath};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = $@"
                INSERT INTO parquet_imports (import_id, plate_id, file_name, file_hash, import_timestamp, row_count, protein_count, cell_count, column_mapping)
                    VALUES (1, {one}, 'a.parquet', 'x', '2026-12-17', 0, 0, 2, '{{}}'), (2, {two}, 'b.parquet', 'y', '2026-12-17', 0, 0, 2, '{{}}');
                INSERT INTO raw_files (raw_file_id, import_id, plate_id, raw_file_name, biological_condition)
                    VALUES (1, 1, {one}, 'a1', 'A'), (2, 1, {one}, 'a2', 'A'), (3, 2, {two}, 'b1', 'A'), (4, 2, {two}, 'b2', 'A');
                INSERT INTO cellenone_runs (cellenone_run_id, plate_id) VALUES (1, {one}), (2, {two});
                INSERT INTO isolated_cells (cellenone_run_id, plate_id, drop_no, target_well, raw_file_id, link_method, link_confidence)
                    VALUES (1, {one}, 101, 'A1', 1, 'name', 0.9), (1, {one}, 102, 'A2', NULL, NULL, NULL),
                           (2, {two}, 201, 'A1', 3, 'name', 0.9), (2, {two}, 202, 'A2', NULL, NULL, NULL);";
            command.ExecuteNonQuery();
        }
        SqlitePools.Release(ProjectPath);
    }

    /// <summary>The MS run each drop is linked to in the project, "-" for none, in drop order.</summary>
    private string StoredLinks()
    {
        using var connection = new SqliteConnection($"Data Source={ProjectPath};Mode=ReadOnly;Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = @"SELECT c.drop_no, rf.raw_file_name FROM isolated_cells c
                                LEFT JOIN raw_files rf ON rf.raw_file_id = c.raw_file_id ORDER BY c.drop_no";
        using var reader = command.ExecuteReader();
        var links = new List<string>();
        while (reader.Read())
            links.Add($"{reader.GetInt32(0)}:{(reader.IsDBNull(1) ? "-" : reader.GetString(1))}");
        return string.Join(" ", links);
    }

    private static T Named<T>(ReconcileCellsDialog dialog, string name) where T : class => (T)dialog.FindName(name);

    private static void BeforeEachRead(ReconcileCellsDialog dialog, Func<Task>? gate) =>
        typeof(ReconcileCellsDialog).GetField("_beforeRunReadForTest", Private)!.SetValue(dialog, gate);

    private static void Choose(ReconcileCellsDialog dialog, int runId)
    {
        var combo = Named<ComboBox>(dialog, "RunCombo");
        combo.SelectedItem = combo.Items.OfType<CellRunSummary>().Single(r => r.CellenOneRunId == runId);
    }

    /// <summary>The dialog open on run 2, as it is after its own first load.</summary>
    private async Task<ReconcileCellsDialog> OnRunTwoAsync()
    {
        var dialog = new ReconcileCellsDialog();
        await dialog.Initialize(ProjectPath, preselectRunId: 2);
        Assert.Equal(new[] { 201, 202 }, dialog.Rows.Select(r => r.DropNo));
        return dialog;
    }

    [Fact]
    public async Task ARunReadThatEndsLateNeitherReplacesTheRowsNorCostsTheSelectedRunItsLinks()
    {
        await ProjectAsync();
        var (drops, names) = await Sta.RunAsync(async () =>
        {
            var dialog = await OnRunTwoAsync();
            try
            {
                // Run 1 is chosen and its read hangs; run 2 is chosen again and read at once; then run 1's read ends.
                var slow = new TaskCompletionSource();
                BeforeEachRead(dialog, () => slow.Task);
                Choose(dialog, 1);
                BeforeEachRead(dialog, null);
                Choose(dialog, 2);
                await Dispatcher.Yield(DispatcherPriority.ContextIdle);
                slow.SetResult();
                await Dispatcher.Yield(DispatcherPriority.ContextIdle);

                var shown = (dialog.Rows.Select(r => r.DropNo).ToArray(), dialog.RawFileNames.ToArray());
                await dialog.ApplyAsync();
                return shown;
            }
            finally
            {
                dialog.Close();
            }
        });
        SqlitePools.Release(ProjectPath);

        Assert.Equal(new[] { 201, 202 }, drops);
        Assert.Equal(new[] { "(none)", "b1", "b2" }, names);
        Assert.Equal("101:a1 102:- 201:b1 202:-", StoredLinks());
    }

    [Fact]
    public async Task WhileARunIsReadNoRowOfAnotherIsShownAndNothingCanBeApplied()
    {
        await ProjectAsync();
        await Sta.RunAsync(async () =>
        {
            var dialog = await OnRunTwoAsync();
            try
            {
                var slow = new TaskCompletionSource();
                BeforeEachRead(dialog, () => slow.Task);
                Choose(dialog, 1);

                Assert.Empty(dialog.Rows);
                foreach (string button in new[] { "SuggestButton", "ApplyButton", "ClearAllButton" })
                    Assert.False(Named<Button>(dialog, button).IsEnabled, button);
                await dialog.ApplyAsync();   // what Apply would do if it were reached all the same

                slow.SetResult();
                await Dispatcher.Yield(DispatcherPriority.ContextIdle);
                Assert.Equal(new[] { 101, 102 }, dialog.Rows.Select(r => r.DropNo));
                Assert.True(Named<Button>(dialog, "ApplyButton").IsEnabled);
            }
            finally
            {
                dialog.Close();
            }
        });
        SqlitePools.Release(ProjectPath);

        Assert.Equal("101:a1 102:- 201:b1 202:-", StoredLinks());
    }

    [Fact]
    public async Task TheRunListAndTheButtonsWaitWhileLinksAreSaved()
    {
        await ProjectAsync();
        await Sta.RunAsync(async () =>
        {
            var dialog = await OnRunTwoAsync();
            try
            {
                dialog.Rows.Single(r => r.DropNo == 202).RawFileName = "b2";
                var readBack = new TaskCompletionSource();
                BeforeEachRead(dialog, () => readBack.Task);   // the read after the links are written
                var applying = dialog.ApplyAsync();
                await Dispatcher.Yield(DispatcherPriority.ContextIdle);
                bool[] meanwhile = { Named<ComboBox>(dialog, "RunCombo").IsEnabled, Named<Button>(dialog, "SuggestButton").IsEnabled,
                    Named<Button>(dialog, "ApplyButton").IsEnabled, Named<Button>(dialog, "ClearAllButton").IsEnabled };
                readBack.SetResult();
                await applying;

                Assert.Equal(new[] { false, false, false, false }, meanwhile);
                Assert.True(Named<ComboBox>(dialog, "RunCombo").IsEnabled);
                Assert.True(Named<Button>(dialog, "ApplyButton").IsEnabled);
                Assert.Equal("Applied 2 links.", Named<TextBlock>(dialog, "InfoText").Text);
            }
            finally
            {
                dialog.Close();
            }
        });
        SqlitePools.Release(ProjectPath);

        Assert.Equal("101:a1 102:- 201:b1 202:b2", StoredLinks());
    }

    [Theory]
    [InlineData(844, 581, "wide")]
    [InlineData(544, 341, "smallest")]
    public async Task ALongMessageLeavesEveryButtonInsideTheWindow(double width, double height, string name)
    {
        await ProjectAsync();
        await Sta.RunAsync(async () =>
        {
            var dialog = await OnRunTwoAsync();
            try
            {
                Named<TextBlock>(dialog, "InfoText").Text = "Could not load the selected run: " +
                    string.Join(" ", Enumerable.Repeat("the project database could not be read because another program is using it.", 12));
                var buttons = new[] { "SuggestButton", "ClearAllButton", "ApplyButton" }.Select(b => Named<Button>(dialog, b)).ToList();
                var grid = Named<DataGrid>(dialog, "MatchGrid");
                buttons.Add(((Panel)Named<Button>(dialog, "ApplyButton").Parent).Children.OfType<Button>().Single(b => b.Content as string == "Close"));
                var content = Renders.TakeContent(dialog);
                await Renders.SaveAsync(content, "reconcile-long-message-" + name, width, height);

                foreach (var button in buttons)
                {
                    var bounds = button.TransformToAncestor(content).TransformBounds(new Rect(button.RenderSize));
                    Assert.True(bounds.Top >= 0 && bounds.Left >= 0 && bounds.Bottom <= height && bounds.Right <= width, $"{button.Content} lies at {bounds}.");
                    Assert.True(bounds.Height is > 20 and < 45, $"{button.Content} is {bounds.Height} high.");
                }
                Assert.True(grid.ActualHeight > 60, $"The rows have {grid.ActualHeight}.");
            }
            finally
            {
                dialog.Close();
            }
        });
    }
}
