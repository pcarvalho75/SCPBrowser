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
/// The Cell Plate Viewer shows the run that is selected: a reanalysis turns the run selector off while it runs, and its
/// reload, like any run load, is shown only for the run still selected, so the tiles, the bounds and the counts on screen
/// always belong to the run that Save zones and Apply discards write to. The viewer is built, never shown.
/// </summary>
public sealed class CellViewerReanalysisTests(Xunit.Abstractions.ITestOutputHelper output) : IDisposable
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private readonly string _folder = TestData.NewScratchFolder("cellviewer");

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    /// <summary>Two cellenONE runs on two plates: run 1 with two cells and an ejection bound of 100, run 2 with three and 200.</summary>
    private async Task<string> ProjectAsync()
    {
        string path = Path.Combine(_folder, "project.db");
        var database = new ProjectDatabaseService(path);
        await database.CreateProjectAsync("cells", "");
        var plates = new PlateService(path);
        int plate1 = await plates.CreatePlateAsync(new PlateInfo { PlateName = "Plate 1" });
        int plate2 = await plates.CreatePlateAsync(new PlateInfo { PlateName = "Plate 2" });
        await database.EnsureCellenOneTablesExistAsync();
        using (var connection = new SqliteConnection($"Data Source={path};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = $@"
                INSERT INTO cellenone_runs (cellenone_run_id, plate_id, ejection_bound) VALUES (1, {plate1}, 100), (2, {plate2}, 200);
                INSERT INTO isolated_cells (cellenone_run_id, plate_id, drop_no, target_well)
                    VALUES (1, {plate1}, 1, 'A1'), (1, {plate1}, 2, 'A2'),
                           (2, {plate2}, 1, 'B1'), (2, {plate2}, 2, 'B2'), (2, {plate2}, 3, 'B3');";
            command.ExecuteNonQuery();
        }
        SqlitePools.Release(path);
        return path;
    }

    private static CellRunSummary? Current(CellPlateViewerControl viewer) =>
        (CellRunSummary?)typeof(CellPlateViewerControl).GetField("_currentRun", Private)!.GetValue(viewer);

    private static int CellsShown(CellPlateViewerControl viewer) =>
        ((System.Collections.ICollection)typeof(CellPlateViewerControl).GetField("_cells", Private)!.GetValue(viewer)!).Count;

    /// <summary>
    /// Run 1 is reanalyzed; while its work runs the selector is off, and run 2 is chosen (in code, as nothing else can).
    /// When the work ends, the viewer still shows run 2: its three cells and its bound of 200.
    /// </summary>
    [Fact]
    public async Task ARunChosenDuringAReanalysisKeepsItsTilesAndBounds()
    {
        string path = await ProjectAsync();
        bool selectorOnDuringWork = true, selectorOnAfter = false;
        int currentAfter = -1, cellsAfter = -1;
        int? boundAfter = null;

        var clock = System.Diagnostics.Stopwatch.StartNew();
        var phases = new List<string>();
        await Sta.RunAsync(async () =>
        {
            phases.Add($"on the window thread {clock.ElapsedMilliseconds} ms");
            var viewer = new CellPlateViewerControl();
            phases.Add($"viewer built {clock.ElapsedMilliseconds} ms");
            await viewer.Initialize(path);
            var runs = (ComboBox)viewer.FindName("RunCombo");
            Assert.True(await LoadProject.UntilAsync(() => Current(viewer) != null && CellsShown(viewer) > 0), "The viewer did not load its runs.");
            var items = ((IEnumerable<CellRunSummary>)runs.ItemsSource).ToList();
            var run1 = items.Single(r => r.CellenOneRunId == 1);
            var run2 = items.Single(r => r.CellenOneRunId == 2);
            runs.SelectedItem = run1;
            Assert.True(await LoadProject.UntilAsync(() => Current(viewer)?.CellenOneRunId == 1 && CellsShown(viewer) == 2), "Run 1 did not load.");
            phases.Add($"run 1 shown {clock.ElapsedMilliseconds} ms");

            typeof(CellPlateViewerControl).GetField("_afterReanalysisWorkForTest", Private)!.SetValue(viewer, new Func<Task>(async () =>
            {
                selectorOnDuringWork = runs.IsEnabled;
                runs.SelectedItem = run2;   // run 2 chosen while run 1's work ran
                await LoadProject.UntilAsync(() => CellsShown(viewer) == 3);
            }));
            await (Task)typeof(CellPlateViewerControl).GetMethod("ReanalyzeRunAsync", Private)!.Invoke(viewer, [])!;

            phases.Add($"reanalysis done {clock.ElapsedMilliseconds} ms");
            selectorOnAfter = runs.IsEnabled;
            currentAfter = Current(viewer)!.CellenOneRunId;
            cellsAfter = CellsShown(viewer);
            boundAfter = ((Xceed.Wpf.Toolkit.IntegerUpDown)viewer.FindName("EjBoundBox")).Value;
        });
        SqlitePools.Release(path);
        output.WriteLine(string.Join("; ", phases));

        Assert.False(selectorOnDuringWork);
        Assert.True(selectorOnAfter);
        Assert.Equal(2, currentAfter);
        Assert.Equal(3, cellsAfter);
        Assert.Equal(200, boundAfter);
    }
}
