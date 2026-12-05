using System.Reflection;
using System.Windows;
using Microsoft.Data.Sqlite;
using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Views;

/// <summary>
/// Re-importing a report that is already in the project: the earlier import is removed only when the new one is
/// written, so choosing to replace it and then closing the dialog keeps it. The dialog is never shown; its messages
/// are answered through <see cref="ImportParquetDialog.ShowMessage"/>.
/// </summary>
public class ReimportTests
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    private sealed record Project(string Folder, string Path, string Report, int PlateId, int OldImportId);

    /// <summary>A project whose report (runs r1 and r2) is imported once and sits in the project's imports folder.</summary>
    private static async Task<Project> ProjectWithImportedReportAsync()
    {
        string folder = TestData.NewScratchFolder("reimport");
        string project = Path.Combine(folder, "project.db");
        string imports = Path.Combine(folder, "imports");
        Directory.CreateDirectory(imports);
        string report = Path.Combine(imports, "report.parquet");
        await SyntheticReport.WriteAsync(report, new List<ReportRow>
        {
            new("r1", "P1", "PEPTIDEA", 100), new("r1", "P2", "PEPTIDEB", 200), new("r2", "P1", "PEPTIDEA", 300),
        });

        await new ProjectDatabaseService(project).CreateProjectAsync("test project", "");
        int plate = await new PlateService(project).CreatePlateAsync(new PlateInfo { PlateName = "Plate 1" });
        string hash = new ParquetDataService().CalculateFileHash(report);
        await SyntheticReport.StoreImportAsync(project, "report.parquet", plate,
            new Dictionary<string, int> { ["r1"] = plate, ["r2"] = plate }, hash);
        int importId = (await new ParquetDataService(project).GetRawFilesAsync()).Select(rf => rf.ImportId).Distinct().Single();
        SqliteConnection.ClearAllPools();
        return new Project(folder, project, report, plate, importId);
    }

    /// <summary>Runs of the project as (name, import id), and the number of import records.</summary>
    private static async Task<(List<(string Run, int ImportId)> Runs, int Imports)> StoredAsync(string project)
    {
        var runs = (await new ParquetDataService(project).GetRawFilesAsync())
            .Select(rf => (rf.RawFileName, rf.ImportId)).OrderBy(r => r.RawFileName).ToList();
        await using var connection = new SqliteConnection($"Data Source={project}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM parquet_imports";
        int imports = Convert.ToInt32(await command.ExecuteScalarAsync());
        SqliteConnection.ClearAllPools();
        return (runs, imports);
    }

    /// <summary>
    /// Opens the import dialog on the project (not shown), answers every question with <paramref name="answer"/>, and
    /// picks the report the way Browse does. Returns the dialog and the captions of the messages it raised.
    /// </summary>
    private static async Task<(ImportParquetDialog Dialog, List<string> Messages)> PickReportAsync(Project p, MessageBoxResult answer)
    {
        var messages = new List<string>();
        var dialog = await Sta.RunAsync(async () =>
        {
            var d = new ImportParquetDialog(new ParquetDataService(p.Path), new PlateService(p.Path), p.Folder);
            d.ShowMessage = (text, caption, buttons, image) => { messages.Add(caption); return answer; };
            for (int i = 0; i < 100 && d.SelectedPlate == null; i++)
                await Task.Delay(20);
            var pick = typeof(ImportParquetDialog).GetMethod("ValidateAndLoadParquetFileAsync", Private)
                ?? throw new InvalidOperationException("ImportParquetDialog.ValidateAndLoadParquetFileAsync not found.");
            await (Task)pick.Invoke(d, [p.Report])!;
            return d;
        });
        return (dialog, messages);
    }

    [Fact]
    public async Task ChoosingToReplaceAnImportAndThenClosingKeepsItsRuns()
    {
        var p = await ProjectWithImportedReportAsync();
        var before = await StoredAsync(p.Path);

        var (dialog, messages) = await PickReportAsync(p, MessageBoxResult.Yes);
        Sta.Run(() => dialog.Close());

        Assert.Equal(new[] { "File Already Imported" }, messages);
        var after = await StoredAsync(p.Path);
        Assert.Equal(new[] { ("r1", p.OldImportId), ("r2", p.OldImportId) }, after.Runs);
        Assert.Equal(before.Runs, after.Runs);
        Assert.Equal(1, after.Imports);
    }

    [Fact]
    public async Task ImportingAfterChoosingToReplaceSwapsTheEarlierImportForTheNewOne()
    {
        var p = await ProjectWithImportedReportAsync();
        var (dialog, messages) = await PickReportAsync(p, MessageBoxResult.Yes);

        var result = await Sta.RunAsync(async () =>
        {
            foreach (var run in dialog.RawFiles)
                run.BiologicalCondition = "A";
            var conflicts = (List<string>)typeof(ImportParquetDialog).GetField("_conflictingRunNames", Private)!.GetValue(dialog)!;
            int conflictsAfterPick = conflicts.Count;
            var write = typeof(ImportParquetDialog).GetMethod("WriteImportAsync", Private)
                ?? throw new InvalidOperationException("ImportParquetDialog.WriteImportAsync not found.");
            bool written = await (Task<bool>)write.Invoke(dialog, [])!;
            dialog.Close();
            return (conflictsAfterPick, written);
        });

        Assert.Equal(new[] { "File Already Imported" }, messages);
        Assert.Equal(0, result.conflictsAfterPick);
        Assert.True(result.written);

        var after = await StoredAsync(p.Path);
        Assert.Equal(1, after.Imports);
        Assert.Equal(new[] { "r1", "r2" }, after.Runs.Select(r => r.Run));
        Assert.All(after.Runs, r => Assert.NotEqual(p.OldImportId, r.ImportId));
        Assert.Single(after.Runs.Select(r => r.ImportId).Distinct());

        // The new runs carry their protein quantities.
        await using var connection = new SqliteConnection($"Data Source={p.Path}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM protein_quant_summary";
        Assert.Equal(3, Convert.ToInt32(await command.ExecuteScalarAsync()));
        SqliteConnection.ClearAllPools();
    }

    [Fact]
    public async Task DecliningToReplaceLeavesTheImportAndPicksNothing()
    {
        var p = await ProjectWithImportedReportAsync();
        var before = await StoredAsync(p.Path);

        var (dialog, messages) = await PickReportAsync(p, MessageBoxResult.No);
        string picked = Sta.Run(() =>
        {
            string text = ((System.Windows.Controls.TextBlock)dialog.FindName("FilePathTextBox")).Text;
            dialog.Close();
            return text;
        });

        Assert.Equal(new[] { "File Already Imported" }, messages);
        Assert.Equal(string.Empty, picked);
        var after = await StoredAsync(p.Path);
        Assert.Equal(before.Runs, after.Runs);
        Assert.Equal(before.Imports, after.Imports);
    }
}
