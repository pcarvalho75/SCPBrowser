using System.Reflection;
using Microsoft.Data.Sqlite;
using SCPBrowser.Controls;
using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.State;

/// <summary>
/// The Cell Plate Viewer and the Reconcile Cells dialog load their first run when they are given a project, and the task
/// they return ends only once that run is shown: a caller that awaits it finds the cells there, with no wait of its own.
/// The run's read is made to yield, as a read from a slow disk does. Both are built on the shared STA thread, never shown.
/// </summary>
public sealed class LoadTaskTests : IDisposable
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private readonly string _folder = TestData.NewScratchFolder("loadtasks");
    private string ProjectPath => Path.Combine(_folder, "project.db");

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    /// <summary>One cellenONE run with three cells and two runs on its plate.</summary>
    private async Task ProjectAsync()
    {
        var database = new ProjectDatabaseService(ProjectPath);
        await database.CreateProjectAsync("load tasks", "");
        int plate = await new PlateService(ProjectPath).CreatePlateAsync(new PlateInfo { PlateName = "Plate 1" });
        await database.EnsureCellenOneTablesExistAsync();
        using (var connection = new SqliteConnection($"Data Source={ProjectPath};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = $@"
                INSERT INTO parquet_imports (plate_id, file_name, file_hash, import_timestamp, row_count, protein_count, cell_count, column_mapping)
                    VALUES ({plate}, 'report.parquet', 'x', '2026-12-17', 0, 0, 3, '{{}}');
                INSERT INTO raw_files (import_id, plate_id, raw_file_name, biological_condition) VALUES (1, {plate}, 'r1', 'A'), (1, {plate}, 'r2', 'A');
                INSERT INTO cellenone_runs (cellenone_run_id, plate_id) VALUES (1, {plate});
                INSERT INTO isolated_cells (cellenone_run_id, plate_id, drop_no, target_well)
                    VALUES (1, {plate}, 1, 'A1'), (1, {plate}, 2, 'A2'), (1, {plate}, 3, 'A3');";
            command.ExecuteNonQuery();
        }
        SqlitePools.Release(ProjectPath);
    }

    [Fact]
    public async Task TheViewersInitializeEndsWithItsFirstRunShown()
    {
        await ProjectAsync();

        int cellsShown = await Sta.RunAsync(async () =>
        {
            var viewer = new CellPlateViewerControl();
            typeof(CellPlateViewerControl).GetField("_beforeRunReadForTest", Private)!.SetValue(viewer, new Func<Task>(() => Task.Delay(50)));
            await viewer.Initialize(ProjectPath);
            return ((List<IsolatedCell>)typeof(CellPlateViewerControl).GetField("_cells", Private)!.GetValue(viewer)!).Count;
        });
        SqlitePools.Release(ProjectPath);

        Assert.Equal(3, cellsShown);
    }

    [Fact]
    public async Task TheReconcileDialogsInitializeEndsWithItsRunLoaded()
    {
        await ProjectAsync();

        int rows = await Sta.RunAsync(async () =>
        {
            var dialog = new ReconcileCellsDialog();
            typeof(ReconcileCellsDialog).GetField("_beforeRunReadForTest", Private)!.SetValue(dialog, new Func<Task>(() => Task.Delay(50)));
            try
            {
                await dialog.Initialize(ProjectPath);
                return dialog.Rows.Count;
            }
            finally
            {
                dialog.Close();
            }
        });
        SqlitePools.Release(ProjectPath);

        Assert.Equal(3, rows);
    }
}
