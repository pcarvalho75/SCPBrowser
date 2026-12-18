using System.Reflection;
using System.Windows.Controls;
using Microsoft.Data.Sqlite;
using SCPBrowser.Controls;
using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.Load;

namespace SCPBrowser.Tests.State;

/// <summary>
/// The Cell Plate Viewer shows a cell's review and a run's zones only once the project holds them: a review, a note or
/// zones whose save fails leave the cell, the run and the panel as they were. Discards applied as run exclusions are
/// written all together or not at all. Writes are made to fail with a SQLite trigger; the viewer is built, never shown.
/// </summary>
public sealed class CellReviewSaveTests : IDisposable
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private readonly string _folder = TestData.NewScratchFolder("cellreview");
    private string ProjectPath => Path.Combine(_folder, "project.db");

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    /// <summary>One cellenONE run with two cells, each linked to a registered run.</summary>
    private async Task ProjectAsync()
    {
        var database = new ProjectDatabaseService(ProjectPath);
        await database.CreateProjectAsync("review", "");
        int plate = await new PlateService(ProjectPath).CreatePlateAsync(new PlateInfo { PlateName = "Plate 1" });
        await database.EnsureCellenOneTablesExistAsync();
        await database.EnsureExcludedRunsTableExistsAsync();
        Execute($@"
            INSERT INTO parquet_imports (plate_id, file_name, file_hash, import_timestamp, row_count, protein_count, cell_count, column_mapping)
                VALUES ({plate}, 'report.parquet', 'x', '2026-12-17', 0, 0, 2, '{{}}');
            INSERT INTO raw_files (import_id, plate_id, raw_file_name, biological_condition) VALUES (1, {plate}, 'r1', 'A'), (1, {plate}, 'r2', 'A');
            INSERT INTO cellenone_runs (cellenone_run_id, plate_id) VALUES (1, {plate});
            INSERT INTO isolated_cells (cellenone_run_id, plate_id, drop_no, target_well, raw_file_id)
                VALUES (1, {plate}, 1, 'A1', 1), (1, {plate}, 2, 'A2', 2);");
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

    private object? Scalar(string sql)
    {
        using var connection = new SqliteConnection($"Data Source={ProjectPath};Mode=ReadOnly;Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        var value = command.ExecuteScalar();
        return value is DBNull ? null : value;
    }

    private static List<IsolatedCell> Cells(CellPlateViewerControl viewer) =>
        (List<IsolatedCell>)typeof(CellPlateViewerControl).GetField("_cells", Private)!.GetValue(viewer)!;

    /// <summary>Builds the viewer on the project, waits for its run, and selects the first cell.</summary>
    private async Task<(CellPlateViewerControl Viewer, IsolatedCell Cell)> ViewerAsync()
    {
        var viewer = new CellPlateViewerControl();
        await viewer.Initialize(ProjectPath);
        Assert.True(await LoadProject.UntilAsync(() => Cells(viewer).Count == 2), "The viewer did not load its run.");
        var cell = Cells(viewer).OrderBy(c => c.CellId).First();
        typeof(CellPlateViewerControl).GetField("_selected", Private)!.SetValue(viewer, cell);
        return (viewer, cell);
    }

    [Fact]
    public async Task AReviewThatFailsToSaveIsNotShownAndOneThatSavesIs()
    {
        await ProjectAsync();
        Execute("CREATE TRIGGER block_review BEFORE UPDATE OF review_status ON isolated_cells BEGIN SELECT RAISE(ABORT, 'review blocked'); END;");
        string? afterFailure = "unset", afterSuccess = null, info = null;

        await Sta.RunAsync(async () =>
        {
            var (viewer, cell) = await ViewerAsync();
            var setReview = typeof(CellPlateViewerControl).GetMethod("SetSelectedReviewAsync", Private)!;
            await (Task)setReview.Invoke(viewer, ["discard"])!;
            afterFailure = cell.ReviewStatus;
            info = ((TextBlock)viewer.FindName("InfoText")).Text;

            Execute("DROP TRIGGER block_review");
            await (Task)setReview.Invoke(viewer, ["discard"])!;
            afterSuccess = cell.ReviewStatus;
        });
        SqlitePools.Release(ProjectPath);

        Assert.Null(afterFailure);
        Assert.Contains("failed", info);
        Assert.Equal("discard", afterSuccess);
        Assert.Equal("discard", Scalar("SELECT review_status FROM isolated_cells ORDER BY cell_id LIMIT 1"));
    }

    [Fact]
    public async Task ANoteThatFailsToSaveIsPutBackInTheBox()
    {
        await ProjectAsync();
        Execute("CREATE TRIGGER block_note BEFORE UPDATE OF review_note ON isolated_cells BEGIN SELECT RAISE(ABORT, 'note blocked'); END;");
        string? noteOnCell = "unset", noteInBox = "unset";

        await Sta.RunAsync(async () =>
        {
            var (viewer, cell) = await ViewerAsync();
            var box = (TextBox)viewer.FindName("ReviewNoteBox");
            box.Text = "a note that is not saved";
            await (Task)typeof(CellPlateViewerControl).GetMethod("SaveReviewNoteAsync", Private)!.Invoke(viewer, [])!;
            noteOnCell = cell.ReviewNote;
            noteInBox = box.Text;
        });
        SqlitePools.Release(ProjectPath);

        Assert.Null(noteOnCell);
        Assert.Equal("", noteInBox);
        Assert.Null(Scalar("SELECT review_note FROM isolated_cells ORDER BY cell_id LIMIT 1"));
    }

    [Fact]
    public async Task ZonesThatFailToSaveAreNotTheRunsAndTheBoxesShowTheSavedOnes()
    {
        await ProjectAsync();
        Execute("UPDATE cellenone_runs SET ejection_bound = 100, sedimentation_bound = 300");
        Execute("CREATE TRIGGER block_zones BEFORE UPDATE OF ejection_bound ON cellenone_runs BEGIN SELECT RAISE(ABORT, 'zones blocked'); END;");
        int? runEjection = null, boxEjection = null;

        await Sta.RunAsync(async () =>
        {
            var (viewer, _) = await ViewerAsync();
            var box = (Xceed.Wpf.Toolkit.IntegerUpDown)viewer.FindName("EjBoundBox");
            box.Value = 250;
            await (Task)typeof(CellPlateViewerControl).GetMethod("SaveBoundsAsync", Private)!.Invoke(viewer, [])!;
            var run = (CellRunSummary)typeof(CellPlateViewerControl).GetField("_currentRun", Private)!.GetValue(viewer)!;
            runEjection = run.EjectionBound;
            boxEjection = box.Value;
        });
        SqlitePools.Release(ProjectPath);

        Assert.Equal(100, runEjection);
        Assert.Equal(100, boxEjection);
        Assert.Equal(100L, Scalar("SELECT ejection_bound FROM cellenone_runs"));
    }

    [Fact]
    public async Task DiscardsAreExcludedAllTogetherOrNotAtAll()
    {
        await ProjectAsync();
        Execute("CREATE TRIGGER block_second BEFORE INSERT ON excluded_runs WHEN NEW.raw_file_id = 2 BEGIN SELECT RAISE(ABORT, 'blocked'); END;");
        var parquet = new ParquetDataService(ProjectPath);

        await Assert.ThrowsAnyAsync<Exception>(() => parquet.ExcludeRunsAsync([1, 2], "cellenONE QC: discarded"));
        SqlitePools.Release(ProjectPath);
        Assert.Equal(0L, Scalar("SELECT COUNT(*) FROM excluded_runs"));

        Execute("DROP TRIGGER block_second");
        await parquet.ExcludeRunsAsync([1, 2], "cellenONE QC: discarded");
        SqlitePools.Release(ProjectPath);
        Assert.Equal(2L, Scalar("SELECT COUNT(*) FROM excluded_runs WHERE exclusion_reason = 'cellenONE QC: discarded'"));
    }
}
