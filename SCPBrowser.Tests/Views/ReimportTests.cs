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
/// are answered through <see cref="ImportParquetDialog.ShowMessage"/>. The class runs alone: one test injects a failure
/// into a database write and checks the exact message, which nothing running beside it may disturb.
/// </summary>
[Collection(RunsAloneCollection.Name)]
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
        // What opening the project does to its schema: on a project without duplicate run names, as nearly every one
        // is, it adds the unique index on run names, which a re-import whose runs keep their names must get past.
        await new ProjectDatabaseService(project).EnsureCellenOneTablesExistAsync();
        int importId = (await new ParquetDataService(project).GetRawFilesAsync()).Select(rf => rf.ImportId).Distinct().Single();
        SqlitePools.Release(project);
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
        SqlitePools.Release(project);
        return (runs, imports);
    }

    /// <summary>
    /// Opens the import dialog on the project (not shown), answers every question with <paramref name="answer"/>, and
    /// picks the report the way Browse does. Returns the dialog and the captions of the messages it raised.
    /// </summary>
    // The text of the last message a dialog of these tests raised.
    private static string LastMessageText = string.Empty;

    private static Task<(ImportParquetDialog Dialog, List<string> Messages)> PickReportAsync(Project p, MessageBoxResult answer) =>
        PickAsync(p, p.Report, _ => answer);

    /// <summary>
    /// As <see cref="PickReportAsync"/> for any file, answering each message by its caption with <paramref name="answer"/>.
    /// </summary>
    private static async Task<(ImportParquetDialog Dialog, List<string> Messages)> PickAsync(
        Project p, string file, Func<string, MessageBoxResult> answer)
    {
        var messages = new List<string>();
        var dialog = await Sta.RunAsync(async () =>
        {
            var d = new ImportParquetDialog(new ParquetDataService(p.Path), new PlateService(p.Path), p.Folder);
            d.ShowMessage = (text, caption, buttons, image) => { messages.Add(caption); LastMessageText = text; return answer(caption); };
            await ViewWait.UntilAsync(() => d.SelectedPlate != null, "the dialog's plates");
            var pick = typeof(ImportParquetDialog).GetMethod("ValidateAndLoadParquetFileAsync", Private)
                ?? throw new InvalidOperationException("ImportParquetDialog.ValidateAndLoadParquetFileAsync not found.");
            await (Task)pick.Invoke(d, [file])!;
            return d;
        });
        return (dialog, messages);
    }

    /// <summary>Runs the write Import performs (WriteImportAsync), after giving every run a condition.</summary>
    private static Task<bool> WriteAsync(ImportParquetDialog dialog) => Sta.RunAsync(async () =>
    {
        foreach (var run in dialog.RawFiles)
            run.BiologicalCondition = "A";
        var write = typeof(ImportParquetDialog).GetMethod("WriteImportAsync", Private)
            ?? throw new InvalidOperationException("ImportParquetDialog.WriteImportAsync not found.");
        return await (Task<bool>)write.Invoke(dialog, [])!;
    });

    /// <summary>
    /// A report outside the project with the same name as the imported one and other contents (runs r1 and r2 with
    /// other values), as a newer search of the same runs would be.
    /// </summary>
    private static async Task<string> ExternalReportWithTheSameNameAsync()
    {
        string external = Path.Combine(TestData.NewScratchFolder("external"), "report.parquet");
        await SyntheticReport.WriteAsync(external, new List<ReportRow>
        {
            new("r1", "P1", "PEPTIDEA", 111), new("r1", "P3", "PEPTIDEC", 222), new("r2", "P1", "PEPTIDEA", 333),
        });
        return external;
    }

    /// <summary>Gives the stored runs a classification and an exclusion, as a project that was worked on has.</summary>
    private static async Task AddClassificationsAndExclusionsAsync(string project)
    {
        await using var connection = new SqliteConnection($"Data Source={project}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = @"
            INSERT INTO raw_file_cell_type_classifications
                (raw_file_id, predicted_cell_type, composite_score, spearman_correlation, specificity_score, hypergeometric_pvalue)
            SELECT raw_file_id, 'HeLa', 1, 1, 1, 1 FROM raw_files;
            INSERT INTO excluded_runs (raw_file_id, exclusion_reason) SELECT raw_file_id, 'by hand' FROM raw_files WHERE raw_file_name = 'r2';";
        await command.ExecuteNonQueryAsync();
        SqlitePools.Release(project);
    }

    private static async Task ExecuteAsync(string project, string sql)
    {
        await using var connection = new SqliteConnection($"Data Source={project}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
        SqlitePools.Release(project);
    }

    private static async Task<(int Classifications, int Exclusions, int Quantities)> DependentRowsAsync(string project)
    {
        await using var connection = new SqliteConnection($"Data Source={project}");
        await connection.OpenAsync();
        async Task<int> Count(string table)
        {
            await using var command = connection.CreateCommand();
            command.CommandText = $"SELECT COUNT(*) FROM {table}";
            return Convert.ToInt32(await command.ExecuteScalarAsync());
        }
        var result = (await Count("raw_file_cell_type_classifications"), await Count("excluded_runs"), await Count("protein_quant_summary"));
        SqlitePools.Release(project);
        return result;
    }

    private static MessageBoxResult ReplaceTheFileAndTheImport(string caption) => caption switch
    {
        "File Already Exists" => MessageBoxResult.No,     // do not keep both files
        "Replace Existing File" => MessageBoxResult.Yes,  // replace it with the selected one
        "File Already Imported" => MessageBoxResult.Yes,  // and replace its import
        _ => MessageBoxResult.OK,
    };

    /// <summary>
    /// Windows keeps "report.parquet" and "Report.parquet" as one file, so the second is the first import's file: the
    /// pick asks about that import, by its name, and Import replaces it. Both used to stay listed while the first one's
    /// file was gone, and its runs with it.
    /// </summary>
    [Fact]
    public async Task AReportWhoseNameDiffersOnlyByCaseIsTheEarlierImportsFile()
    {
        var p = await ProjectWithImportedReportAsync();
        string external = Path.Combine(TestData.NewScratchFolder("othercase"), "REPORT.parquet");
        await SyntheticReport.WriteAsync(external, new List<ReportRow> { new("s1", "P1", "PEPTIDEA", 1), new("s2", "P1", "PEPTIDEA", 2) });

        var (dialog, messages) = await PickAsync(p, external, ReplaceTheFileAndTheImport);
        Assert.Equal(new[] { "File Already Exists", "Replace Existing File", "File Already Imported" }, messages);
        Assert.Contains("report.parquet", LastMessageText, StringComparison.Ordinal);   // the earlier import, by its own name
        Assert.True(await WriteAsync(dialog));
        Sta.Run(() => dialog.Close());

        var after = await StoredAsync(p.Path);
        Assert.Equal(1, after.Imports);
        Assert.Equal(["s1", "s2"], after.Runs.Select(r => r.Run));
        Assert.Single(Directory.GetFiles(Path.Combine(p.Folder, "imports")));
    }

    /// <summary>
    /// DIA-NN gives every report the name report.parquet: the report of another plate is kept beside the first, under a free
    /// name, and both imports are in the project. The only offers used to be to import the first file again or replace it.
    /// </summary>
    [Fact]
    public async Task TheReportOfAnotherPlateWithTheSameNameIsKeptBesideTheFirst()
    {
        var p = await ProjectWithImportedReportAsync();
        byte[] first = await File.ReadAllBytesAsync(p.Report);
        string external = Path.Combine(TestData.NewScratchFolder("secondplate"), "report.parquet");
        await SyntheticReport.WriteAsync(external, new List<ReportRow> { new("s1", "P1", "PEPTIDEA", 1), new("s2", "P1", "PEPTIDEA", 2) });

        string question = "";
        var (dialog, messages) = await PickAsync(p, external, caption => { question = LastMessageText; return MessageBoxResult.Yes; });
        bool written = await WriteAsync(dialog);
        Sta.Run(() => dialog.Close());

        Assert.Equal(new[] { "File Already Exists" }, messages);
        Assert.Contains("Yes: keep both. The selected file is stored as report_1.parquet.", question);
        Assert.True(written);
        Assert.Equal(first, await File.ReadAllBytesAsync(p.Report));
        Assert.Equal(await File.ReadAllBytesAsync(external), await File.ReadAllBytesAsync(Path.Combine(p.Folder, "imports", "report_1.parquet")));
        var records = await new ParquetDataService(p.Path).GetImportRecordsAsync();
        Assert.Equal(["report.parquet", "report_1.parquet"], records.Select(r => r.FileName).Order(StringComparer.Ordinal));
        Assert.Equal(["r1", "r2", "s1", "s2"], (await StoredAsync(p.Path)).Runs.Select(r => r.Run));
    }

    /// <summary>An import that only shares the name is not called the same file, and what its replacement deletes is said.</summary>
    [Fact]
    public async Task AFileWithTheNameOfAnImportWhoseFileIsGoneIsNotCalledTheSameFile()
    {
        var p = await ProjectWithImportedReportAsync();
        File.Delete(p.Report);
        string external = await ExternalReportWithTheSameNameAsync();

        var (dialog, messages) = await PickAsync(p, external, caption => caption == "File Already Imported" ? MessageBoxResult.No : MessageBoxResult.Yes);
        Sta.Run(() => dialog.Close());

        Assert.Equal(new[] { "File Not in Imports Folder", "File Already Imported" }, messages);
        Assert.StartsWith("The project already has an import of a file with this name, and other contents:\n\nreport.parquet\n\n", LastMessageText);
        Assert.Contains("deleted, with the labels and exclusions of its runs, when you press Import", LastMessageText);
    }

    [Fact]
    public async Task AWriteUnderANameThatDiffersOnlyByCaseIsRefusedBeforeTheFileIsTouched()
    {
        var p = await ProjectWithImportedReportAsync();
        string external = Path.Combine(TestData.NewScratchFolder("othercase"), "other.parquet");
        await SyntheticReport.WriteAsync(external, new List<ReportRow> { new("s1", "P1", "PEPTIDEA", 1) });
        bool fileTouched = false;

        await Assert.ThrowsAsync<ImportPickOutdatedException>(() => new ParquetDataService(p.Path).WriteImportAsync(
            new ParquetImportInfo { PlateId = p.PlateId, FileName = "Report.PARQUET", FileHash = "h", ImportTimestamp = DateTime.Now, ColumnMappingJson = "{}" },
            [new RawFileInfo { RawFileName = "s1", PlateId = p.PlateId, BiologicalCondition = "A" }], external, replacedImportId: null,
            beforeCommit: () => { fileTouched = true; return Task.CompletedTask; }));

        Assert.False(fileTouched);
        Assert.Equal((1, 2), ((await StoredAsync(p.Path)).Imports, (await StoredAsync(p.Path)).Runs.Count));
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
        SqlitePools.Release(p.Path);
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

    [Fact]
    public async Task ChoosingToReplaceASameNamedFileAndItsImportThenClosingKeepsTheFileAndRows()
    {
        var p = await ProjectWithImportedReportAsync();
        await AddClassificationsAndExclusionsAsync(p.Path);
        byte[] storedBytes = await File.ReadAllBytesAsync(p.Report);
        var before = await StoredAsync(p.Path);
        string external = await ExternalReportWithTheSameNameAsync();

        var (dialog, messages) = await PickAsync(p, external, ReplaceTheFileAndTheImport);
        Sta.Run(() => dialog.Close());

        Assert.Equal(new[] { "File Already Exists", "Replace Existing File", "File Already Imported" }, messages);
        Assert.Equal(storedBytes, await File.ReadAllBytesAsync(p.Report));
        Assert.Equal(new[] { "report.parquet" }, Directory.GetFiles(Path.GetDirectoryName(p.Report)!).Select(Path.GetFileName));
        var after = await StoredAsync(p.Path);
        Assert.Equal(before.Runs, after.Runs);
        Assert.Equal(before.Imports, after.Imports);
        Assert.Equal((2, 1, 0), await DependentRowsAsync(p.Path));
    }

    [Fact]
    public async Task AFailedWriteAfterChoosingToReplaceKeepsTheEarlierImportItsRowsAndItsFile()
    {
        var p = await ProjectWithImportedReportAsync();
        await AddClassificationsAndExclusionsAsync(p.Path);
        byte[] storedBytes = await File.ReadAllBytesAsync(p.Report);
        var before = await StoredAsync(p.Path);
        string external = await ExternalReportWithTheSameNameAsync();

        var (dialog, messages) = await PickAsync(p, external, ReplaceTheFileAndTheImport);

        // The database refuses protein quantities, as a full disk would: the write fails after the new import record
        // and runs are written, past the point where the earlier import used to be gone already.
        await ExecuteAsync(p.Path, "CREATE TRIGGER refuse_quantities BEFORE INSERT ON protein_quant_summary BEGIN SELECT RAISE(ABORT, 'disk full'); END;");
        bool written = await WriteAsync(dialog);
        await ExecuteAsync(p.Path, "DROP TRIGGER refuse_quantities;");
        Sta.Run(() => dialog.Close());

        Assert.False(written);
        Assert.Equal("Import Error", messages.Last());
        Assert.Contains("disk full", LastMessageText);
        Assert.Contains("What was written has been undone - the project is unchanged.", LastMessageText);
        Assert.Contains("The earlier import 'report.parquet' is still in the project.", LastMessageText);
        Assert.Equal(storedBytes, await File.ReadAllBytesAsync(p.Report));
        Assert.Equal(new[] { "report.parquet" }, Directory.GetFiles(Path.GetDirectoryName(p.Report)!).Select(Path.GetFileName));
        var after = await StoredAsync(p.Path);
        Assert.Equal(before.Runs, after.Runs);
        Assert.Equal(before.Imports, after.Imports);
        Assert.Equal((2, 1, 0), await DependentRowsAsync(p.Path));
    }

    [Fact]
    public async Task ReplacingASameNamedFileAndItsImportSwapsBothOnlyWhenTheNewImportIsWritten()
    {
        var p = await ProjectWithImportedReportAsync();
        await AddClassificationsAndExclusionsAsync(p.Path);
        string external = await ExternalReportWithTheSameNameAsync();
        byte[] externalBytes = await File.ReadAllBytesAsync(external);

        var (dialog, _) = await PickAsync(p, external, ReplaceTheFileAndTheImport);
        bool written = await WriteAsync(dialog);
        Sta.Run(() => dialog.Close());

        Assert.True(written);
        Assert.Equal(externalBytes, await File.ReadAllBytesAsync(p.Report));
        Assert.Equal(new[] { "report.parquet" }, Directory.GetFiles(Path.GetDirectoryName(p.Report)!).Select(Path.GetFileName));
        var after = await StoredAsync(p.Path);
        Assert.Equal(1, after.Imports);
        Assert.Equal(new[] { "r1", "r2" }, after.Runs.Select(r => r.Run));
        Assert.All(after.Runs, r => Assert.NotEqual(p.OldImportId, r.ImportId));
        // The earlier import's classifications and exclusions went with it; the new runs carry their 3 quantities.
        Assert.Equal((0, 0, 3), await DependentRowsAsync(p.Path));
    }
}
