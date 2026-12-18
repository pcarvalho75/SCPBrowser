using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Data.Sqlite;
using SCPBrowser.Controls;
using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.Load;

namespace SCPBrowser.Tests.Orion;

/// <summary>
/// The screens that speak of any engine's runs say "MS run" or "search results", not DIA-NN: the Reconcile Cells
/// dialog, the Cell Plate Viewer, the menus, the About box and the loading hints. DIA-NN is named only where a
/// sentence is about DIA-NN (the import item's "Orion or DIA-NN", the DIA-NN gene matrix). The dialog and the viewer
/// are built and drawn to pictures (Renders), never shown.
/// </summary>
public sealed class EngineWordingTests
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    /// <summary>
    /// A plate with two cells of one cellenONE run; with <paramref name="withRuns"/>, an import with runs r1 and r2,
    /// the second cell linked to r2 by name.
    /// </summary>
    private static async Task<string> ProjectAsync(bool withRuns)
    {
        string path = Path.Combine(TestData.NewScratchFolder("wording"), "project.db");
        var database = new ProjectDatabaseService(path);
        await database.CreateProjectAsync("wording", "");
        int plate = await new PlateService(path).CreatePlateAsync(new PlateInfo { PlateName = "Plate 1" });
        await database.EnsureCellenOneTablesExistAsync();
        using (var connection = new SqliteConnection($"Data Source={path};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = (withRuns ? $@"
                INSERT INTO parquet_imports (plate_id, file_name, file_hash, import_timestamp, row_count, protein_count, cell_count, column_mapping)
                    VALUES ({plate}, 'report.parquet', 'x', '2026-12-18', 0, 0, 2, '{{}}');
                INSERT INTO raw_files (import_id, plate_id, raw_file_name, biological_condition) VALUES (1, {plate}, 'r1', 'A'), (1, {plate}, 'r2', 'A');" : "") + $@"
                INSERT INTO cellenone_runs (cellenone_run_id, plate_id) VALUES (1, {plate});
                INSERT INTO isolated_cells (cellenone_run_id, plate_id, drop_no, target_well, raw_file_id, link_method, link_confidence)
                    VALUES (1, {plate}, 1, 'A1', NULL, NULL, NULL), (1, {plate}, 2, 'A2', {(withRuns ? "2, 'name', 0.9" : "NULL, NULL, NULL")});";
            command.ExecuteNonQuery();
        }
        SqlitePools.Release(path);
        return path;
    }

    private static void NoEngineNamed(IEnumerable<string> texts) =>
        Assert.DoesNotContain(texts, text => text.Contains("DIA-NN", StringComparison.Ordinal));

    [Fact]
    public async Task TheReconcileDialogMatchesCellsToMsRuns()
    {
        string project = await ProjectAsync(withRuns: true);
        var texts = await Sta.RunAsync(async () =>
        {
            var dialog = new ReconcileCellsDialog();
            try
            {
                await dialog.Initialize(project);
                Assert.True(await LoadProject.UntilAsync(() => dialog.Rows.Count == 2), "The dialog did not load its run.");
                var texts = ScreenText.Of(dialog);
                var content = Renders.TakeContent(dialog);
                await Renders.SaveAsync(content, "reconcile-cells", 860, 620);
                texts.AddRange(ScreenText.Of(content));
                return texts;
            }
            finally
            {
                dialog.Close();
            }
        });

        NoEngineNamed(texts);
        Assert.Contains("Reconcile Cells ↔ Runs", texts);
        Assert.Contains("MS run", texts);
        Assert.Contains(texts, text => text.StartsWith("Match each isolated cell to the MS run it became.", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AReconcileOfAPlateWithoutRunsAsksForItsSearchResults()
    {
        string project = await ProjectAsync(withRuns: false);
        string info = await Sta.RunAsync(async () =>
        {
            var dialog = new ReconcileCellsDialog();
            try
            {
                await dialog.Initialize(project);
                var infoText = (TextBlock)dialog.FindName("InfoText");
                Assert.True(await LoadProject.UntilAsync(() => infoText.Text.Length > 0), "The dialog said nothing.");
                return infoText.Text;
            }
            finally
            {
                dialog.Close();
            }
        });

        Assert.Equal("Plate \"Plate 1\" has no MS runs yet: import its search results before reconciling (2 cells waiting).", info);
    }

    [Fact]
    public async Task TheCellPlateViewerLinksCellsToMsRuns()
    {
        string project = await ProjectAsync(withRuns: true);
        var (texts, detail) = await Sta.RunAsync(async () =>
        {
            var viewer = new CellPlateViewerControl();
            await viewer.Initialize(project);
            var cells = (System.Collections.IList)typeof(CellPlateViewerControl).GetField("_cells", Private)!.GetValue(viewer)!;
            Assert.True(await LoadProject.UntilAsync(() => cells.Count == 2), "The viewer did not load its run.");
            var linked = cells.Cast<IsolatedCell>().Single(cell => cell.DropNo == 2);
            await (Task)typeof(CellPlateViewerControl).GetMethod("SelectCellAsync", Private)!.Invoke(viewer, [linked])!;

            await Renders.SaveAsync(viewer, "cell-plate-viewer", 1400, 850);
            return (ScreenText.Of(viewer), ((TextBlock)viewer.FindName("DetailText")).Text);
        });

        NoEngineNamed(texts);
        Assert.Contains("Match these cells to their MS runs", texts);
        Assert.Contains("MS run:      r2  (name, conf 0.90)", detail);
    }

    [Fact]
    public void TheMenusTheAboutBoxAndTheLoadingHintsNameDiannOnlyWhereTheyMeanIt()
    {
        using var messages = TestMessages.Start();
        var (menuTexts, about) = Sta.Run(() =>
        {
            var window = new MainWindow();
            try
            {
                var menu = (Menu)((Panel)window.Content).Children.OfType<Menu>().Single();
                var texts = ScreenText.Of(menu);
                foreach (var item in menu.Items.OfType<MenuItem>())
                    texts.AddRange(item.Items.OfType<MenuItem>().SelectMany(ScreenText.Of));

                int seen = messages.Count;
                var aboutItem = menu.Items.OfType<MenuItem>().SelectMany(item => item.Items.OfType<MenuItem>())
                    .Single(item => (string)item.Header == "_About");
                aboutItem.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, aboutItem));
                return (texts, messages.Skip(seen).Single().Text);
            }
            finally
            {
                window.Close();
            }
        });
        var hints = (string[])typeof(LoadingOverlay).GetField("Hints", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;

        Assert.Equal(
            ["Import a DIA-NN gene/pg matrix from Excel (.xlsx). Cell type is auto-detected from each sample's folder path.",
             "Search _Results (Orion or DIA-NN)..."],
            menuTexts.Where(text => text.Contains("DIA-NN", StringComparison.Ordinal)).Distinct().Order(StringComparer.Ordinal));
        Assert.Contains("Match isolated cells to their MS runs", menuTexts);
        Assert.Contains("A tool for analyzing Orion and DIA-NN search results from single-cell proteomics experiments.", about);
        Assert.Equal(
            ["Import a DIA-NN gene matrix straight from Excel via Import → Excel Gene Matrix; the cell type is read from each sample’s folder."],
            hints.Where(hint => hint.Contains("DIA-NN", StringComparison.Ordinal)));
        Assert.Contains("Reconcile Cells ↔ Runs matches your isolated cells to their MS runs by plate position.", hints);
    }
}
