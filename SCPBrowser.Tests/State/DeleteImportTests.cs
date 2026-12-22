using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Data.Sqlite;
using SCPBrowser.Controls;
using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.Load;
using SCPBrowser.Tests.Views;

namespace SCPBrowser.Tests.State;

/// <summary>
/// "Delete import..." in the Project Browser: after a question and a backup of the whole project, the import, its runs and
/// everything stored for them leave the project, and its file leaves the imports folder; a failure anywhere leaves the
/// project as it was. The messages that tell the user to delete an import say where that is.
/// </summary>
[Collection(TimingLogCollection.Name)] // serial with the other tests that open the main window
public sealed class DeleteImportTests : IDisposable
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private readonly ScratchFolder _scratch = TestData.Scratch("deleteimport");

    public void Dispose() => _scratch.Dispose();

    private string Folder => Path.Combine(_scratch.Path, "study");
    private string Imports => Path.Combine(Folder, "imports");
    private string[] Backups => Directory.GetDirectories(_scratch.Path, "study_backup_*");

    private static void Execute(string project, string sql)
    {
        using var connection = new SqliteConnection($"Data Source={project};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static List<string> Column(string project, string sql)
    {
        using var connection = new SqliteConnection($"Data Source={project};Mode=ReadOnly;Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        using var reader = command.ExecuteReader();
        var values = new List<string>();
        while (reader.Read())
            values.Add(reader.IsDBNull(0) ? "" : Convert.ToString(reader.GetValue(0), System.Globalization.CultureInfo.InvariantCulture)!);
        return values;
    }

    /// <summary>Every row of every table that names a run, by table: what a delete must take, or leave, whole.</summary>
    private static Dictionary<string, List<string>> RunRows(string project)
    {
        var rows = new Dictionary<string, List<string>>();
        foreach (string table in Column(project, "SELECT name FROM sqlite_master WHERE type = 'table' ORDER BY name"))
        {
            var columns = Column(project, $"SELECT name FROM pragma_table_info('{table}')");
            if (columns.Contains("raw_file_id"))
                rows[table] = Column(project, $"SELECT raw_file_id FROM {table} WHERE raw_file_id IS NOT NULL ORDER BY 1");
            else if (columns.Contains("run_name"))
                rows[table] = Column(project, $"SELECT run_name FROM {table} ORDER BY 1");
        }
        rows["parquet_imports"] = Column(project, "SELECT file_name FROM parquet_imports ORDER BY 1");
        return rows;
    }

    /// <summary>
    /// A project of two reports, a.parquet (r1, r2) and b.parquet (r3), each run with quantities, a label with its class
    /// scores and marker terms, a k-means label and a linked cellenONE cell; r1 is excluded. Returns a's import id.
    /// </summary>
    private async Task<(string Project, int ImportA)> ProjectAsync()
    {
        Directory.CreateDirectory(Imports);
        string project = Path.Combine(Folder, "project.db");
        var database = new ProjectDatabaseService(project);
        await database.CreateProjectAsync("study", "");
        await database.SetSettingAsync("ProteinCutoff", "0");
        await database.EnsureCellTypeClassificationsTableExistsAsync();
        await database.EnsureExcludedRunsTableExistsAsync();
        await database.EnsureCellenOneTablesExistAsync();
        int plate = await new PlateService(project).CreatePlateAsync(new PlateInfo { PlateName = "Plate 1" });
        var service = new ParquetDataService(project);
        async Task<int> ImportAsync(string file, params string[] runs)
        {
            string path = Path.Combine(Imports, file);
            await SyntheticReport.WriteAsync(path, runs.SelectMany(run => new[]
            {
                new ReportRow(run, "P1", "PEPTIDEAK", 100, Genes: "G1"), new ReportRow(run, "P2", "PEPTIDECK", 200, Genes: "G2"),
            }).ToList());
            return await service.WriteImportAsync(
                new ParquetImportInfo { PlateId = plate, FileName = file, FileHash = file, ImportTimestamp = DateTime.Now, ColumnMappingJson = "{}" },
                runs.Select(run => new RawFileInfo { RawFileName = run, PlateId = plate, BiologicalCondition = file == "a.parquet" ? "treated" : "control" }).ToList(),
                path, replacedImportId: null);
        }
        int a = await ImportAsync("a.parquet", "r1", "r2");
        await ImportAsync("b.parquet", "r3");
        string[] all = ["r1", "r2", "r3"];
        await new CellTypeClassificationService(project).SaveCellTypeClassificationsAsync(all.ToDictionary(run => run, run => new CellTypePredictionResult
        {
            TopCellType = "T", Confidence = 1, ScorerMethod = "Profile",
            Scores = new() { ["T"] = new CellTypeScore { CompositeScore = 1 }, ["U"] = new CellTypeScore { CompositeScore = 0.5 } },
        }), "Profile");
        await database.SaveKMeansAssignmentsAsync(all.ToDictionary(run => run, _ => 0), 1, "PCA");
        await database.ExcludeRunAsync("r1", "excluded by hand");
        Execute(project, $@"INSERT INTO cellenone_runs (cellenone_run_id, plate_id) VALUES (1, {plate});
            INSERT INTO isolated_cells (cellenone_run_id, plate_id, drop_no, raw_file_id, link_method, link_confidence)
                SELECT 1, plate_id, raw_file_id, raw_file_id, 'name', 0.9 FROM raw_files;");
        SqlitePools.Release(project);
        return (project, a);
    }

    /// <summary>Deletes the import through the Plate Data tab, answering the question with <paramref name="answer"/>.</summary>
    private static async Task<(string? Question, List<AppMessage> Messages, bool Raised, List<string> Listed)> DeleteAsync(string project, int import,
        bool answer, Func<Task>? afterBackup = null)
    {
        using var messages = TestMessages.Start();
        string? question = null;
        bool raised = false;
        var listed = await Sta.RunAsync(async () =>
        {
            var plates = new PlateBrowserControl();
            await plates.LoadDataAsync(project);
            plates.ImportDeleted += (_, _) => raised = true;
            typeof(PlateBrowserControl).GetField("_afterDeleteBackupForTest", Private)!.SetValue(plates, afterBackup);
            await plates.DeleteImportAsync(import, asked => { question = asked; return answer; });
            return ((ItemsControl)plates.FindName("ImportsList")).Items.Cast<PlateBrowserControl.ImportItem>().Select(i => i.Text.Split(':')[0]).ToList();
        });
        SqlitePools.Release(project);
        return (question, messages.ToList(), raised, listed);
    }

    [Fact]
    public async Task AnImportAndEverythingOfItsRunsLeaveTheProjectAfterABackup()
    {
        var (project, a) = await ProjectAsync();
        var before = RunRows(project);
        Assert.All(before, table => Assert.True(table.Value.Count > 0 || table.Key == CellTypeClassificationService.MarkerTermsTable, table.Key + " is empty"));
        string r3 = Column(project, "SELECT raw_file_id FROM raw_files WHERE raw_file_name = 'r3'")[0];

        var (question, messages, raised, listed) = await DeleteAsync(project, a, answer: true);

        // The question names the import, the project, what goes, what stays and the backup.
        Assert.StartsWith($"Delete the import 'a.parquet' from the project 'study'?\n{project}\n\nThis removes:\n" +
                          "    2 runs with 4 stored protein values\n    2 cell-type labels\n    1 run exclusion\n    its file in the project's imports folder\n\n" +
                          "No other run has the condition treated. 2 cellenONE cells stay and lose their links to the runs. The plates stay.\n\n" +
                          "The whole project is backed up first (about 1 MB), to:\n", question);
        string backup = Assert.Single(Backups);
        Assert.EndsWith(backup, question);

        // Nothing in any table names a run of the import; the other import's rows are all there.
        var after = RunRows(project);
        Assert.Equal(["b.parquet"], after["parquet_imports"]);
        Assert.Equal([r3], after["raw_files"]);
        foreach (var (table, rows) in after)
            if (table != "parquet_imports")
                Assert.True(rows.All(row => row == r3 || row == "r3"), $"{table}: {string.Join(", ", rows)}");
        Assert.Equal(before["protein_quant_summary"].Count(id => id == r3), after["protein_quant_summary"].Count);
        Assert.Empty(after["excluded_runs"]);
        Assert.Equal(["1", "1", "1"], Column(project, "SELECT 1 FROM isolated_cells"));   // the cells stay
        Assert.Equal(["Plate 1"], Column(project, "SELECT plate_name FROM plates"));
        Assert.Equal(["b.parquet"], Directory.GetFiles(Imports).Select(Path.GetFileName));

        // The backup is the project as it was.
        Assert.Equal(before, RunRows(Path.Combine(backup, "project.db")));
        Assert.Equal(["a.parquet", "b.parquet"], Directory.GetFiles(Path.Combine(backup, "imports")).Select(Path.GetFileName).Order());

        var done = Assert.Single(messages);
        Assert.Equal("Delete Complete", done.Caption);
        Assert.Contains("'a.parquet' and its 2 runs were deleted", done.Text);
        Assert.True(raised);
        Assert.Equal(["b.parquet"], listed);
    }

    [Fact]
    public async Task ANoChangesNothingAndMakesNoBackup()
    {
        var (project, a) = await ProjectAsync();
        var before = RunRows(project);

        var (_, messages, raised, _) = await DeleteAsync(project, a, answer: false);

        Assert.Equal(before, RunRows(project));
        Assert.Empty(Backups);
        Assert.Empty(messages);
        Assert.False(raised);
    }

    [Fact]
    public async Task AFailedBackupDeletesNothing()
    {
        var (project, a) = await ProjectAsync();
        var before = RunRows(project);

        List<AppMessage> messages;
        using (new FileStream(Path.Combine(Imports, "b.parquet"), FileMode.Open, FileAccess.Read, FileShare.None))   // cannot be copied
            (_, messages, _, _) = await DeleteAsync(project, a, answer: true);

        Assert.Equal("Backup Failed", Assert.Single(messages).Caption);
        Assert.Equal(before, RunRows(project));
        Assert.Equal(2, Directory.GetFiles(Imports).Length);
    }

    /// <summary>The delete fails in the database after the file was set aside, or on the file itself: both end as they were.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AFailedDeletePutsTheRowsAndTheFileBack(bool inTheDatabase)
    {
        var (project, a) = await ProjectAsync();
        var before = RunRows(project);
        FileStream? held = null;

        var (_, messages, raised, _) = await DeleteAsync(project, a, answer: true, afterBackup: () =>
        {
            if (inTheDatabase)
                Execute(project, "CREATE TRIGGER t BEFORE DELETE ON parquet_imports BEGIN SELECT RAISE(ABORT, 'not today'); END");
            else
                held = new FileStream(Path.Combine(Imports, "a.parquet"), FileMode.Open, FileAccess.Read, FileShare.None);
            return Task.CompletedTask;
        });
        held?.Dispose();

        var message = Assert.Single(messages);
        Assert.Equal("Delete Failed (Backup OK)", message.Caption);
        Assert.Equal(before, RunRows(project));
        Assert.Equal(["a.parquet", "b.parquet"], Directory.GetFiles(Imports).Select(Path.GetFileName).Order());
        Assert.False(raised);
    }

    [Fact]
    public async Task AFileAnotherImportAlsoNamesStays()
    {
        var (project, a) = await ProjectAsync();
        Execute(project, "UPDATE parquet_imports SET file_name = 'A.parquet' WHERE file_name = 'b.parquet'");   // one file on disk, two imports

        Assert.True(await new ParquetDataService(project).DeleteImportAsync(a, Imports));
        SqlitePools.Release(project);

        Assert.True(File.Exists(Path.Combine(Imports, "a.parquet")));
        Assert.Equal(["A.parquet"], RunRows(project)["parquet_imports"]);
    }

    /// <summary>
    /// Two files of a project hold the same run, so the open stops and says to delete one of the imports and where: the
    /// Project Browser opened on it deletes the import, and the project loads.
    /// </summary>
    [Fact]
    public async Task AProjectThatCannotLoadUntilAnImportIsDeletedLoadsAfterIt()
    {
        var (project, a) = await ProjectAsync();
        await SyntheticReport.WriteAsync(Path.Combine(Imports, "b.parquet"),
            [new("r2", "P1", "PEPTIDEAK", 100, Genes: "G1"), new("r3", "P1", "PEPTIDEAK", 100, Genes: "G1")]);
        using var messages = TestMessages.Start();
        int runsBefore = -1, held = 0;
        List<string> runsAfter = [];

        await Sta.RunAsync(async () =>
        {
            MainWindow window = ProjectWindow.Create();
            try
            {
                await ProjectWindow.OpenAsync(window, project);
                var main = ProjectWindow.Field<MainControl>(window, "MainControlTab");
                runsBefore = main.LoadedData?.RawFileNames.Count ?? 0;
                await ProjectWindow.RunActionAsync(window, new ScriptAction { Do = "openProjectBrowser" });
                var plates = ProjectWindow.Field<PlateBrowserControl>(ProjectWindow.Field<ProjectBrowser2>(window, "ProjectBrowserDialog"), "PlateBrowser");
                Assert.Equal(2, ((ItemsControl)plates.FindName("ImportsList")).Items.Count);
                await plates.DeleteImportAsync(a, _ => { held = window.IsBusy ? 1 : 0; return true; });
                Assert.True(await LoadProject.UntilAsync(() => main.LoadedData != null && !window.IsBusy), "The project was not read again.");
                runsAfter = main.LoadedData!.RawFileNames.ToList();
            }
            finally
            {
                window.Close();
            }
        });
        SqlitePools.Release(project);

        Assert.Equal(0, runsBefore);
        var stop = messages.First(m => m.Text.Contains("cannot be merged across files that share a run"));
        Assert.Contains("Delete one of the two imports from the project (Utils ▸ Project Browser ▸ Plate Data, \"Delete import...\" beside it).", stop.Text);
        Assert.Equal(1, held);
        Assert.Equal(["r3"], runsAfter);   // b.parquet's other run is registered no more
    }

    [Fact]
    public async Task TheReasonImportIsOffNamesTheImportToDeleteAndWhere()
    {
        var (project, _) = await ProjectAsync();
        string other = Path.Combine(_scratch.Path, "c.parquet");
        await SyntheticReport.WriteAsync(other, [new("r2", "P1", "PEPTIDEAK", 5), new("r9", "P1", "PEPTIDEAK", 5)]);

        string reason = await Sta.RunAsync(async () =>
        {
            var dialog = new ImportParquetDialog(new ParquetDataService(project), new PlateService(project), Folder)
            {
                ShowMessage = (_, _, _, _) => MessageBoxResult.Yes,
            };
            await dialog.Loading;
            await (Task)typeof(ImportParquetDialog).GetMethod("ValidateAndLoadParquetFileAsync", Private)!.Invoke(dialog, [other])!;
            foreach (var run in dialog.RawFiles)
                run.BiologicalCondition = "c";
            typeof(ImportParquetDialog).GetMethod("ValidateImportButton", Private)!.Invoke(dialog, []);
            string text = ((TextBlock)dialog.FindName("ImportBlockedText")).Text;
            dialog.Close();
            return text;
        });
        SqlitePools.Release(project);

        Assert.Equal("1 run in this file is already in this project (e.g. r2, in a.parquet). Delete that import first: " +
                     "Utils ▸ Project Browser ▸ Plate Data, \"Delete import...\" beside it.", reason);
    }

    /// <summary>
    /// The backup yields the screen, so a second delete can be asked while the first is still running. It must not ask,
    /// must not take another backup, and must leave the first delete as the only change.
    /// </summary>
    [Fact]
    public async Task ASecondDeleteWhileTheFirstRunsDoesNothing()
    {
        var (project, a) = await ProjectAsync();
        int b = int.Parse(Column(project, "SELECT import_id FROM parquet_imports WHERE file_name = 'b.parquet'")[0]);
        int during = 0, after = 0;
        using var messages = TestMessages.Start();
        bool raised = false;
        List<string> listed = [];

        await Sta.RunAsync(async () =>
        {
            var plates = new PlateBrowserControl();
            await plates.LoadDataAsync(project);
            plates.ImportDeleted += (_, _) => raised = true;
            typeof(PlateBrowserControl).GetField("_afterDeleteBackupForTest", Private)!.SetValue(plates, (Func<Task>)(() =>
                plates.DeleteImportAsync(a, _ => { during++; return true; })));
            await plates.DeleteImportAsync(a, _ => { during++; return true; });
            await plates.DeleteImportAsync(b, _ => { after++; return false; });
            listed = ((ItemsControl)plates.FindName("ImportsList")).Items.Cast<PlateBrowserControl.ImportItem>()
                .Select(item => item.Text.Split(':')[0]).ToList();
        });
        SqlitePools.Release(project);

        Assert.Equal(1, during);
        Assert.Equal(1, after);
        Assert.Equal(["Delete Import", "Delete Complete"], messages.Select(message => message.Caption).ToList());
        Assert.Contains("already running", messages[0].Text);
        Assert.Contains("'a.parquet' and its 2 runs were deleted", messages[1].Text);
        Assert.True(raised);
        Assert.Equal(["b.parquet"], listed);
        Assert.Equal(["b.parquet"], RunRows(project)["parquet_imports"]);
        Assert.Equal(["b.parquet"], Directory.GetFiles(Imports).Select(Path.GetFileName));
        Assert.Single(Backups);
    }
}
