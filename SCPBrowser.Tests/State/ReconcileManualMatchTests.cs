using Microsoft.Data.Sqlite;
using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.Load;

namespace SCPBrowser.Tests.State;

/// <summary>
/// In the Reconcile Cells dialog a raw file picked by hand is a manual match: the row's method becomes manual, the
/// matcher's confidence goes, and the link is stored that way, with no confidence. A suggestion, or a link as the project
/// holds it, keeps its own method and confidence until the user changes it. The dialog is built, never shown.
/// </summary>
public sealed class ReconcileManualMatchTests : IDisposable
{
    private readonly string _folder = TestData.NewScratchFolder("reconcilemanual");
    private string ProjectPath => Path.Combine(_folder, "project.db");

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    /// <summary>One cellenONE run with two cells and two runs on its plate; the second cell is linked as a name match.</summary>
    private async Task ProjectAsync()
    {
        var database = new ProjectDatabaseService(ProjectPath);
        await database.CreateProjectAsync("reconcile", "");
        int plate = await new PlateService(ProjectPath).CreatePlateAsync(new PlateInfo { PlateName = "Plate 1" });
        await database.EnsureCellenOneTablesExistAsync();
        Execute($@"
            INSERT INTO parquet_imports (plate_id, file_name, file_hash, import_timestamp, row_count, protein_count, cell_count, column_mapping)
                VALUES ({plate}, 'report.parquet', 'x', '2026-12-17', 0, 0, 2, '{{}}');
            INSERT INTO raw_files (import_id, plate_id, raw_file_name, biological_condition) VALUES (1, {plate}, 'r1', 'A'), (1, {plate}, 'r2', 'A');
            INSERT INTO cellenone_runs (cellenone_run_id, plate_id) VALUES (1, {plate});
            INSERT INTO isolated_cells (cellenone_run_id, plate_id, drop_no, target_well, raw_file_id, link_method, link_confidence)
                VALUES (1, {plate}, 1, 'A1', NULL, NULL, NULL), (1, {plate}, 2, 'A2', 2, 'name', 0.9);");
        SqlitePools.Release(ProjectPath);
    }

    private void Execute(string sql)
    {
        using var connection = new SqliteConnection($"Data Source={ProjectPath};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    /// <summary>The stored link of the cell with this drop number: raw file, method and confidence.</summary>
    private (string? RawFile, string? Method, double? Confidence) StoredLink(int dropNo)
    {
        using var connection = new SqliteConnection($"Data Source={ProjectPath};Mode=ReadOnly;Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = @"SELECT rf.raw_file_name, c.link_method, c.link_confidence FROM isolated_cells c
                                LEFT JOIN raw_files rf ON rf.raw_file_id = c.raw_file_id WHERE c.drop_no = @drop";
        command.Parameters.AddWithValue("@drop", dropNo);
        using var reader = command.ExecuteReader();
        Assert.True(reader.Read());
        return (reader.IsDBNull(0) ? null : reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1),
            reader.IsDBNull(2) ? null : reader.GetDouble(2));
    }

    private static async Task<ReconcileCellsDialog> DialogAsync(string projectPath)
    {
        var dialog = new ReconcileCellsDialog();
        await dialog.Initialize(projectPath);
        Assert.True(await LoadProject.UntilAsync(() => dialog.Rows.Count == 2), "The dialog did not load its run.");
        return dialog;
    }

    [Fact]
    public async Task EditingASuggestedMatchMakesItManualWithNoConfidence()
    {
        await ProjectAsync();
        string? suggestedMethod = null, suggestedConfidence = null, editedMethod = null, editedConfidence = null;

        await Sta.RunAsync(async () =>
        {
            var dialog = await DialogAsync(ProjectPath);
            try
            {
                ((System.Windows.Controls.ComboBox)dialog.FindName("StrategyCombo")).SelectedIndex = 1;   // by order
                dialog.SuggestMatches();
                var first = dialog.Rows.Single(r => r.DropNo == 1);
                suggestedMethod = first.Method;
                suggestedConfidence = first.ConfidenceText;

                dialog.Rows.Single(r => r.DropNo == 2).RawFileName = "(none)";   // r2 was suggested for it: one run, one well
                first.RawFileName = "r2";   // what the grid's raw-file list sets when the user picks another file
                editedMethod = first.Method;
                editedConfidence = first.ConfidenceText;

                await dialog.ApplyAsync();
            }
            finally
            {
                dialog.Close();
            }
        });
        SqlitePools.Release(ProjectPath);

        Assert.Equal("ordinal", suggestedMethod);
        Assert.NotEqual("", suggestedConfidence);
        Assert.Equal(CellRunReconciliationService.ManualMethod, editedMethod);
        Assert.Equal("", editedConfidence);
        Assert.Equal(("r2", CellRunReconciliationService.ManualMethod, (double?)null), StoredLink(1));
    }

    [Fact]
    public async Task AStoredLinkEditedByHandIsStoredManualAndAnUntouchedOneKeepsItsMethod()
    {
        await ProjectAsync();

        await Sta.RunAsync(async () =>
        {
            var dialog = await DialogAsync(ProjectPath);
            try
            {
                var second = dialog.Rows.Single(r => r.DropNo == 2);
                Assert.Equal(("r2", "name", "0.90"), (second.RawFileName, second.Method, second.ConfidenceText));
                dialog.Rows.Single(r => r.DropNo == 1).RawFileName = "r1";
                await dialog.ApplyAsync();

                // Applying again after the reload changes nothing: the rows read back carry what was stored.
                await dialog.ApplyAsync();
            }
            finally
            {
                dialog.Close();
            }
        });
        SqlitePools.Release(ProjectPath);

        Assert.Equal(("r1", CellRunReconciliationService.ManualMethod, (double?)null), StoredLink(1));
        Assert.Equal(("r2", "name", (double?)0.9), StoredLink(2));
    }

    [Fact]
    public async Task ARowSetBackToNoneHasNoMethodAndANullFromTheListChangesNothing()
    {
        await ProjectAsync();

        await Sta.RunAsync(async () =>
        {
            var dialog = await DialogAsync(ProjectPath);
            try
            {
                var second = dialog.Rows.Single(r => r.DropNo == 2);
                second.RawFileName = null!;
                Assert.Equal(("r2", "name", "0.90"), (second.RawFileName, second.Method, second.ConfidenceText));

                second.RawFileName = "(none)";
                Assert.Equal(("(none)", "", ""), (second.RawFileName, second.Method, second.ConfidenceText));
                await dialog.ApplyAsync();
            }
            finally
            {
                dialog.Close();
            }
        });
        SqlitePools.Release(ProjectPath);

        Assert.Equal(((string?)null, (string?)null, (double?)null), StoredLink(2));
    }
}
