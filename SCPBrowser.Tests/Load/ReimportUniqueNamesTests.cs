using System.Reflection;
using System.Windows;
using Microsoft.Data.Sqlite;
using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.Views;

namespace SCPBrowser.Tests.Load;

/// <summary>
/// Re-importing a report whose runs keep their names, in a project whose run names are unique (the index the project
/// gets on open whenever it holds no duplicate names): the import succeeds and each run is stored once, and a failure
/// after the earlier import has been removed still leaves the earlier import, its rows and its file as they were.
/// The dialog is never shown; its messages are answered through <see cref="ImportParquetDialog.ShowMessage"/>, and the
/// write is the one its Import button runs.
/// </summary>
public sealed class ReimportUniqueNamesTests
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    private sealed record Project(string Folder, string Path, string Report, int OldImportId);

    private sealed record Message(string Caption, string Text);

    /// <summary>
    /// A project whose report (runs r1 and r2) is imported once and sits in the project's imports folder, with a
    /// classification for each run and an exclusion of r2, opened once so that it has the unique run-name index.
    /// </summary>
    private static async Task<Project> ProjectAsync()
    {
        string folder = TestData.NewScratchFolder("reimportunique");
        string project = Path.Combine(folder, "project.db");
        string imports = Path.Combine(folder, "imports");
        Directory.CreateDirectory(imports);
        string report = Path.Combine(imports, "report.parquet");
        await SyntheticReport.WriteAsync(report, new List<ReportRow>
        {
            new("r1", "P1", "PEPTIDEA", 100), new("r1", "P2", "PEPTIDEB", 200), new("r2", "P1", "PEPTIDEA", 300),
        });

        var db = new ProjectDatabaseService(project);
        await db.CreateProjectAsync("unique run names", "");
        int plate = await new PlateService(project).CreatePlateAsync(new PlateInfo { PlateName = "Plate 1" });
        await SyntheticReport.StoreImportAsync(project, "report.parquet", plate,
            new Dictionary<string, int> { ["r1"] = plate, ["r2"] = plate }, new ParquetDataService().CalculateFileHash(report));
        // What opening the project does to its schema; on a project without duplicate run names it adds the index.
        await db.EnsureCellenOneTablesExistAsync();
        Execute(project, @"
            INSERT INTO raw_file_cell_type_classifications
                (raw_file_id, predicted_cell_type, composite_score, spearman_correlation, specificity_score, hypergeometric_pvalue)
            SELECT raw_file_id, 'HeLa', 1, 1, 1, 1 FROM raw_files;
            INSERT INTO excluded_runs (raw_file_id, exclusion_reason) SELECT raw_file_id, 'by hand' FROM raw_files WHERE raw_file_name = 'r2';");
        await db.SaveKMeansAssignmentsAsync(new Dictionary<string, int> { ["r1"] = 0, ["r2"] = 1 }, 2, "PCA");
        int importId = (int)Scalar(project, "SELECT DISTINCT import_id FROM raw_files");
        return new Project(folder, project, report, importId);
    }

    private static long Scalar(string project, string sql)
    {
        using var connection = new SqliteConnection($"Data Source={project};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(command.ExecuteScalar());
    }

    private static void Execute(string project, string sql)
    {
        using var connection = new SqliteConnection($"Data Source={project};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    /// <summary>The runs as (name, import id), ordered by name, and the number of import records.</summary>
    private static (List<(string Run, long ImportId)> Runs, long Imports) Stored(string project)
    {
        var runs = new List<(string, long)>();
        using (var connection = new SqliteConnection($"Data Source={project};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT raw_file_name, import_id FROM raw_files ORDER BY raw_file_name";
            using var reader = command.ExecuteReader();
            while (reader.Read())
                runs.Add((reader.GetString(0), reader.GetInt64(1)));
        }
        return (runs, Scalar(project, "SELECT COUNT(*) FROM parquet_imports"));
    }

    /// <summary>The rows that hang on the runs: classifications, exclusions, protein quantities, saved k-means labels.</summary>
    private static (long Classifications, long Exclusions, long Quantities, long Labels) DependentRows(string project) => (
        Scalar(project, "SELECT COUNT(*) FROM raw_file_cell_type_classifications"),
        Scalar(project, "SELECT COUNT(*) FROM excluded_runs"),
        Scalar(project, "SELECT COUNT(*) FROM protein_quant_summary"),
        Scalar(project, "SELECT COUNT(*) FROM kmeans_clusters"));

    /// <summary>A report outside the project named as the imported one, with runs r1 and r2 and other values.</summary>
    private static async Task<string> NewerReportOfTheSameRunsAsync()
    {
        string external = Path.Combine(TestData.NewScratchFolder("reimportunique-new"), "report.parquet");
        await SyntheticReport.WriteAsync(external, new List<ReportRow>
        {
            new("r1", "P1", "PEPTIDEA", 111), new("r1", "P3", "PEPTIDEC", 222), new("r2", "P1", "PEPTIDEA", 333),
        });
        return external;
    }

    /// <summary>A report outside the project named as the imported one, with other runs (s1 and s2).</summary>
    private static async Task<string> ReportOfOtherRunsAsync()
    {
        string external = Path.Combine(TestData.NewScratchFolder("reimportunique-other"), "report.parquet");
        await SyntheticReport.WriteAsync(external, new List<ReportRow>
        {
            new("s1", "P1", "PEPTIDEA", 7), new("s2", "P2", "PEPTIDEB", 8),
        });
        return external;
    }

    /// <summary>Replace the file in the imports folder with the picked one, and replace its import.</summary>
    private static MessageBoxResult ReplaceTheFileAndTheImport(string caption) => caption switch
    {
        "File Already Exists" => MessageBoxResult.No,
        "Replace Existing File" => MessageBoxResult.Yes,
        "File Already Imported" => MessageBoxResult.Yes,
        "File Not in Imports Folder" => MessageBoxResult.Yes, // copy it there on Import
        _ => MessageBoxResult.OK,
    };

    /// <summary>
    /// Opens the import dialog on the project (not shown) and picks <paramref name="file"/> the way Browse does,
    /// answering every question so as to replace the file and its import. Returns the dialog and the messages it raises.
    /// </summary>
    private static async Task<(ImportParquetDialog Dialog, List<Message> Messages)> PickAsync(Project p, string file)
    {
        var messages = new List<Message>();
        var dialog = await Sta.RunAsync(async () =>
        {
            var d = new ImportParquetDialog(new ParquetDataService(p.Path), new PlateService(p.Path), p.Folder);
            d.ShowMessage = (text, caption, buttons, image) =>
            {
                messages.Add(new Message(caption, text));
                return ReplaceTheFileAndTheImport(caption);
            };
            Assert.True(await LoadProject.UntilAsync(() => d.SelectedPlate != null), "The import dialog's plates did not load.");
            var pick = typeof(ImportParquetDialog).GetMethod("ValidateAndLoadParquetFileAsync", Private)!;
            await (Task)pick.Invoke(d, [file])!;
            return d;
        });
        return (dialog, messages);
    }

    /// <summary>Gives every picked run a condition and runs the write of the Import button; the dialog stays open.</summary>
    private static async Task<bool> WriteAsync(ImportParquetDialog dialog, string project)
    {
        bool written = await Sta.RunAsync(async () =>
        {
            foreach (var run in dialog.RawFiles)
                run.BiologicalCondition = "A";
            var write = typeof(ImportParquetDialog).GetMethod("WriteImportAsync", Private)!;
            return await (Task<bool>)write.Invoke(dialog, [])!;
        });
        SqlitePools.Release(project);
        return written;
    }

    /// <summary>Picks <paramref name="file"/> in a new import dialog, writes it and closes the dialog.</summary>
    private static async Task<(bool Written, List<Message> Messages)> ReimportAsync(Project p, string file)
    {
        var (dialog, messages) = await PickAsync(p, file);
        try
        {
            return (await WriteAsync(dialog, p.Path), messages);
        }
        finally
        {
            Sta.Run(() => dialog.Close());
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AReimportWhoseRunsKeepTheirNamesSucceedsWhereRunNamesAreUnique(bool newerReport)
    {
        var p = await ProjectAsync();
        Assert.Equal(1, Scalar(p.Path, "SELECT COUNT(*) FROM sqlite_master WHERE name = 'idx_raw_files_name_unique'"));
        string file = newerReport ? await NewerReportOfTheSameRunsAsync() : p.Report;
        byte[] picked = await File.ReadAllBytesAsync(file);

        var (written, messages) = await ReimportAsync(p, file);

        Assert.True(written, string.Join(" | ", messages.Select(m => $"{m.Caption}: {m.Text}")));
        Assert.DoesNotContain(messages, m => m.Caption == "Import Error");
        var after = Stored(p.Path);
        Assert.Equal(1, after.Imports);
        Assert.Equal(new[] { "r1", "r2" }, after.Runs.Select(r => r.Run));
        Assert.All(after.Runs, r => Assert.NotEqual(p.OldImportId, r.ImportId));
        // The earlier import's classifications, exclusion and k-means labels went with it; the new runs carry their 3
        // quantities and no label fitted on the replaced runs.
        Assert.Equal((0L, 0L, 3L, 0L), DependentRows(p.Path));
        Assert.Equal(picked, await File.ReadAllBytesAsync(p.Report));
        Assert.Equal(new[] { "report.parquet" }, Directory.GetFiles(Path.GetDirectoryName(p.Report)!).Select(Path.GetFileName));
    }

    [Fact]
    public async Task AFailureAfterTheEarlierImportIsRemovedRestoresItItsRowsAndItsFile()
    {
        var p = await ProjectAsync();
        byte[] storedBytes = await File.ReadAllBytesAsync(p.Report);
        var before = Stored(p.Path);
        string newer = await NewerReportOfTheSameRunsAsync();

        // The database refuses the new protein quantities, as a full disk would, and only once the earlier import's
        // runs are gone: the failure comes after the earlier import has been removed.
        Execute(p.Path, $@"CREATE TRIGGER refuse_quantities BEFORE INSERT ON protein_quant_summary
                           WHEN (SELECT COUNT(*) FROM raw_files WHERE import_id = {p.OldImportId}) = 0
                           BEGIN SELECT RAISE(ABORT, 'disk full'); END;");
        var (written, messages) = await ReimportAsync(p, newer);
        Execute(p.Path, "DROP TRIGGER refuse_quantities;");

        Assert.False(written);
        var error = messages.Last();
        Assert.Equal("Import Error", error.Caption);
        Assert.Contains("disk full", error.Text);
        Assert.Contains("the project is unchanged", error.Text);
        Assert.Contains("The earlier import 'report.parquet' is still in the project.", error.Text);
        Assert.Equal(storedBytes, await File.ReadAllBytesAsync(p.Report));
        Assert.Equal(new[] { "report.parquet" }, Directory.GetFiles(Path.GetDirectoryName(p.Report)!).Select(Path.GetFileName));
        var after = Stored(p.Path);
        Assert.Equal(before.Runs, after.Runs);
        Assert.Equal(before.Imports, after.Imports);
        Assert.Equal((2L, 1L, 0L, 2L), DependentRows(p.Path));
    }

    [Fact]
    public async Task AFailureWhileTheNewFileTakesTheNameRestoresTheEarlierImportAndItsFile()
    {
        var p = await ProjectAsync();
        byte[] storedBytes = await File.ReadAllBytesAsync(p.Report);
        var before = Stored(p.Path);
        string newer = await NewerReportOfTheSameRunsAsync();

        // The stored file is open elsewhere for reading, so it cannot be moved aside: the write fails at its last
        // step, after the earlier import's rows were removed and the new rows written.
        (bool written, List<Message> messages) result;
        using (new FileStream(p.Report, FileMode.Open, FileAccess.Read, FileShare.Read))
            result = await ReimportAsync(p, newer);

        Assert.False(result.written);
        var error = result.messages.Last();
        Assert.Equal("Import Error", error.Caption);
        Assert.Contains("being used by another process", error.Text);
        Assert.Contains("the project is unchanged", error.Text);
        Assert.Equal(storedBytes, await File.ReadAllBytesAsync(p.Report));
        Assert.Equal(new[] { "report.parquet" }, Directory.GetFiles(Path.GetDirectoryName(p.Report)!).Select(Path.GetFileName));
        var after = Stored(p.Path);
        Assert.Equal(before.Runs, after.Runs);
        Assert.Equal(before.Imports, after.Imports);
        Assert.Equal((2L, 1L, 0L, 2L), DependentRows(p.Path));
    }

    [Fact]
    public async Task AWindowWhoseReplacedImportWasReplacedMeanwhileWritesNothing()
    {
        var p = await ProjectAsync();
        string newer = await NewerReportOfTheSameRunsAsync(), other = await ReportOfOtherRunsAsync();
        byte[] newerBytes = await File.ReadAllBytesAsync(newer);

        // Two windows on the project both choose to replace report.parquet's import before either imports.
        var (first, _) = await PickAsync(p, newer);
        var (second, secondMessages) = await PickAsync(p, other);
        bool firstWritten = await WriteAsync(first, p.Path);
        int messagesBeforeWrite = secondMessages.Count;
        bool secondWritten = await WriteAsync(second, p.Path);
        var (pickWithdrawn, replacementForgotten) = Sta.Run(() =>
        {
            var state = (typeof(ImportParquetDialog).GetField("_selectedParquetPath", Private)!.GetValue(second) == null,
                         typeof(ImportParquetDialog).GetField("_replacedImportId", Private)!.GetValue(second) == null);
            first.Close();
            second.Close();
            return state;
        });

        Assert.True(firstWritten);
        Assert.False(secondWritten);
        var error = Assert.Single(secondMessages.Skip(messagesBeforeWrite));
        Assert.Equal("Import Error", error.Caption);
        Assert.Contains("no longer in the project", error.Text);
        Assert.Contains("Pick the file again", error.Text);
        Assert.DoesNotContain("is still in the project", error.Text);
        Assert.True(pickWithdrawn);
        Assert.True(replacementForgotten);
        // The project holds the first window's import alone, and the imports folder its report.
        var after = Stored(p.Path);
        Assert.Equal(1, after.Imports);
        Assert.Equal(new[] { "r1", "r2" }, after.Runs.Select(r => r.Run));
        Assert.All(after.Runs, r => Assert.NotEqual(p.OldImportId, r.ImportId));
        Assert.Equal((0L, 0L, 3L, 0L), DependentRows(p.Path));
        Assert.Equal(newerBytes, await File.ReadAllBytesAsync(p.Report));
        Assert.Equal(new[] { "report.parquet" }, Directory.GetFiles(Path.GetDirectoryName(p.Report)!).Select(Path.GetFileName));
    }

    /// <summary>A report outside the project, under a name no import has, with runs of its own.</summary>
    private static async Task<string> NewReportAsync(params string[] runs)
    {
        string external = Path.Combine(TestData.NewScratchFolder("reimportunique-added"), "added.parquet");
        await SyntheticReport.WriteAsync(external, runs.Select((run, i) => new ReportRow(run, "P1", "PEPTIDEA", 10 + i)).ToList());
        return external;
    }

    [Fact]
    public async Task AWindowWhoseNewFileNameWasImportedMeanwhileWritesNothing()
    {
        var p = await ProjectAsync();
        string firstFile = await NewReportAsync("t1", "t2"), secondFile = await NewReportAsync("u1", "u2");
        byte[] firstBytes = await File.ReadAllBytesAsync(firstFile);
        string target = Path.Combine(Path.GetDirectoryName(p.Report)!, "added.parquet");

        // Two windows pick different reports both named added.parquet, which no import names yet.
        var (first, _) = await PickAsync(p, firstFile);
        var (second, secondMessages) = await PickAsync(p, secondFile);
        bool firstWritten = await WriteAsync(first, p.Path);
        int messagesBeforeWrite = secondMessages.Count;
        bool secondWritten = await WriteAsync(second, p.Path);
        Sta.Run(() => { first.Close(); second.Close(); });

        Assert.True(firstWritten);
        Assert.False(secondWritten);
        var error = Assert.Single(secondMessages.Skip(messagesBeforeWrite));
        Assert.Equal("Import Error", error.Caption);
        Assert.Contains("Another import in the project names the file 'added.parquet'", error.Text);
        Assert.Contains("Pick the file again", error.Text);
        var after = Stored(p.Path);
        Assert.Equal(2, after.Imports);
        Assert.Equal(new[] { "r1", "r2", "t1", "t2" }, after.Runs.Select(r => r.Run));
        Assert.Equal(firstBytes, await File.ReadAllBytesAsync(target));
        Assert.Equal(new[] { "added.parquet", "report.parquet" },
            Directory.GetFiles(Path.GetDirectoryName(p.Report)!).Select(Path.GetFileName).Order());
    }
}
