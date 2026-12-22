using System.Windows.Controls;
using Microsoft.Data.Sqlite;
using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.State;

/// <summary>
/// The Reconcile Cells dialog links an MS run to the cells of one well only, and asks before choices that were not applied
/// are dropped (a question is answered No here, its default). Never shown.
/// </summary>
public sealed class ReconcileChoicesTests : IDisposable
{
    private readonly string _folder = TestData.NewScratchFolder("reconcilechoices");
    private string ProjectPath => Path.Combine(_folder, "project.db");

    public void Dispose()
    {
        SqlitePools.Release(ProjectPath);
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    /// <summary>Two plates with a cellenONE run each; run 1 has cells in wells A1, A2 and two in A3, and MS runs a1 to a3.</summary>
    private async Task ProjectAsync()
    {
        var database = new ProjectDatabaseService(ProjectPath);
        await database.CreateProjectAsync("choices", "");
        var plates = new PlateService(ProjectPath);
        int one = await plates.CreatePlateAsync(new PlateInfo { PlateName = "One" });
        int two = await plates.CreatePlateAsync(new PlateInfo { PlateName = "Two" });
        await database.EnsureCellenOneTablesExistAsync();
        using (var connection = new SqliteConnection($"Data Source={ProjectPath};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = $@"
                INSERT INTO parquet_imports (import_id, plate_id, file_name, file_hash, import_timestamp, row_count, protein_count, cell_count, column_mapping)
                    VALUES (1, {one}, 'a.parquet', 'x', '2026-12-21', 0, 0, 3, '{{}}');
                INSERT INTO raw_files (raw_file_id, import_id, plate_id, raw_file_name, biological_condition)
                    VALUES (1, 1, {one}, 'a1', 'A'), (2, 1, {one}, 'a2', 'A'), (3, 1, {one}, 'a3', 'A');
                INSERT INTO cellenone_runs (cellenone_run_id, plate_id) VALUES (1, {one}), (2, {two});
                INSERT INTO isolated_cells (cellenone_run_id, plate_id, drop_no, target_well) VALUES
                    (1, {one}, 1, 'A1'), (1, {one}, 2, 'A2'), (1, {one}, 3, 'A3'), (1, {one}, 4, 'A3'), (2, {two}, 9, 'B1');";
            command.ExecuteNonQuery();
        }
        SqlitePools.Release(ProjectPath);
    }

    private long Links()
    {
        using var connection = new SqliteConnection($"Data Source={ProjectPath};Mode=ReadOnly;Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM isolated_cells WHERE raw_file_id IS NOT NULL";
        return (long)command.ExecuteScalar()!;
    }

    private async Task<T> OnRunOneAsync<T>(Func<ReconcileCellsDialog, TestMessages, Task<T>> act)
    {
        await ProjectAsync();
        return await Sta.RunAsync(async () =>
        {
            using var messages = TestMessages.Start();
            var dialog = new ReconcileCellsDialog();
            await dialog.Initialize(ProjectPath, preselectRunId: 1);
            return await act(dialog, messages);
        });
    }

    [Fact]
    public async Task ARunChosenForTwoWellsIsNotApplied()
    {
        var (captions, links, linksAfterCorrection) = await OnRunOneAsync(async (dialog, messages) =>
        {
            dialog.Rows[0].RawFileName = "a1";
            dialog.Rows[1].RawFileName = "a1";
            await dialog.ApplyAsync();
            var said = messages.Select(m => m.Caption).ToArray();
            long first = Links();
            dialog.Rows[1].RawFileName = "a2";
            await dialog.ApplyAsync();
            long corrected = Links();
            dialog.Rows[1].RawFileName = "a1";
            await dialog.ApplyAsync();
            await Renders.SaveAsync(Renders.TakeContent(dialog), "reconcile-run-chosen-twice", 900, 420);
            return (said, first, corrected);
        });

        Assert.Equal(["MS Run Chosen Twice"], captions);
        Assert.Equal(0, links);
        Assert.Equal(2, linksAfterCorrection);
    }

    [Fact]
    public async Task CellsOfOneWellShareTheirRun()
    {
        var (said, links) = await OnRunOneAsync(async (dialog, messages) =>
        {
            dialog.Rows[2].RawFileName = "a3";
            dialog.Rows[3].RawFileName = "a3";
            await dialog.ApplyAsync();
            dialog.Close();
            return (messages.Count, Links());
        });

        Assert.Equal(0, said);
        Assert.Equal(2, links);
    }

    [Fact]
    public async Task ChoicesNotAppliedAreNotDroppedWithoutAQuestion()
    {
        var (shownRun, row, closedWithChoices, questions, closedAfterApply) = await OnRunOneAsync(async (dialog, messages) =>
        {
            bool closed = false;
            dialog.Closed += (_, _) => closed = true;
            dialog.Rows[0].RawFileName = "a2";
            dialog.SuggestMatches();
            var combo = (ComboBox)dialog.FindName("RunCombo");
            combo.SelectedItem = combo.Items.OfType<CellRunSummary>().Single(r => r.CellenOneRunId == 2);
            int run = ((CellRunSummary)combo.SelectedItem).CellenOneRunId;
            string kept = dialog.Rows[0].RawFileName;
            dialog.Close();
            bool early = closed;
            int asked = messages.Count(m => m.Caption == "Links Not Applied");
            if (!closed)
            {
                await dialog.ApplyAsync();
                dialog.Close();
            }
            return (run, kept, early, asked, closed);
        });

        Assert.Equal(1, shownRun);
        Assert.Equal("a2", row);
        Assert.False(closedWithChoices);
        Assert.Equal(3, questions);   // the suggestions, the other run, the close
        Assert.True(closedAfterApply);
    }
}
