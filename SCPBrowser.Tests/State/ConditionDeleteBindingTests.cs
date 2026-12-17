using System.Reflection;
using Microsoft.Data.Sqlite;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.State;

/// <summary>
/// A condition delete stays bound to the project it started on. The backup and the delete go to that project whatever
/// the Project Browser shows by the time the backup ends, and while the delete runs the main window refuses every route
/// that could open or close a project.
/// </summary>
[Collection(TimingLogCollection.Name)] // serial with the other tests that create the main window
public sealed class ConditionDeleteBindingTests : IDisposable
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private readonly string _folder = TestData.NewScratchFolder("conditiondelete");

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    /// <summary>
    /// A project of its own folder (a delete backs up the folder beside it) with one plate, one import and three runs:
    /// two of the condition Control and one of Other.
    /// </summary>
    private async Task<string> SmallProjectAsync(string name)
    {
        string folder = Path.Combine(_folder, name);
        Directory.CreateDirectory(folder);
        string path = Path.Combine(folder, "project.db");
        var database = new ProjectDatabaseService(path);
        await database.CreateProjectAsync(name, "");
        await database.EnsureCellTypeClassificationsTableExistsAsync();
        await database.EnsureExcludedRunsTableExistsAsync();
        using (var connection = new SqliteConnection($"Data Source={path};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = @"
                INSERT INTO plates (project_id, plate_name) VALUES ((SELECT project_id FROM project_info LIMIT 1), 'Plate 1');
                INSERT INTO parquet_imports (plate_id, file_name, file_hash, import_timestamp, row_count, protein_count, cell_count, column_mapping)
                    VALUES (1, 'report.parquet', 'x', '2026-12-17', 0, 0, 3, '{}');
                INSERT INTO raw_files (import_id, plate_id, raw_file_name, biological_condition)
                    VALUES (1, 1, 'run1', 'Control'), (1, 1, 'run2', 'Control'), (1, 1, 'run3', 'Other');";
            command.ExecuteNonQuery();
        }
        SqlitePools.Release(path);
        return path;
    }

    /// <summary>Runs per condition, read from the file.</summary>
    private static Dictionary<string, long> Conditions(string path)
    {
        using var connection = new SqliteConnection($"Data Source={path};Mode=ReadOnly;Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT biological_condition, COUNT(*) FROM raw_files GROUP BY biological_condition";
        using var reader = command.ExecuteReader();
        var counts = new Dictionary<string, long>(StringComparer.Ordinal);
        while (reader.Read())
            counts[reader.GetString(0)] = reader.GetInt64(1);
        return counts;
    }

    private sealed class Release(Action release) : IDisposable
    {
        public void Dispose() => release();
    }

    /// <summary>
    /// A delete of Control starts on project A. When A's backup ends the browser has been opened on project B, which
    /// has a Control too. A loses Control, B keeps it, only A is backed up, the confirmation names A, and the window is
    /// held from before the confirmation to the end of the delete.
    /// </summary>
    [Fact]
    public async Task ADeleteGoesToTheProjectItStartedOnWhenTheBrowserMovesToAnotherDuringTheBackup()
    {
        string a = await SmallProjectAsync("A");
        string b = await SmallProjectAsync("B");
        int held = 0, heldWhenTheBackupEnded = -1, heldWhenConfirmAsked = -1, confirmedRuns = -1;
        string? confirmedProject = null;

        await Sta.RunAsync(async () =>
        {
            var browser = new ConditionsBrowserControl();
            await browser.LoadDataAsync(a);
            browser.HoldProjectForChange = () =>
            {
                held++;
                return new Release(() => held--);
            };
            typeof(ConditionsBrowserControl).GetField("_afterDeleteBackupForTest", Private)!.SetValue(browser, new Func<Task>(async () =>
            {
                heldWhenTheBackupEnded = held;
                await browser.LoadDataAsync(b);   // the Project Browser opened on project B meanwhile
            }));

            await browser.DeleteConditionAsync("Control", (_, project, stats, _, _) =>
            {
                heldWhenConfirmAsked = held;
                confirmedProject = project;
                confirmedRuns = stats.RawFileCount;
                return true;
            });
        });
        SqlitePools.Release(a);
        SqlitePools.Release(b);

        Assert.Equal(2, confirmedRuns);
        Assert.Equal(a, confirmedProject);
        Assert.Equal(1, heldWhenConfirmAsked);
        Assert.Equal(new Dictionary<string, long> { ["Other"] = 1 }, Conditions(a));
        Assert.Equal(new Dictionary<string, long> { ["Control"] = 2, ["Other"] = 1 }, Conditions(b));
        Assert.Single(Directory.GetDirectories(_folder, "A_backup_*"));
        Assert.Empty(Directory.GetDirectories(_folder, "B_backup_*"));
        Assert.Equal(1, heldWhenTheBackupEnded);
        Assert.Equal(0, held);
    }

    /// <summary>
    /// While a change to the project's data is held, the window is busy with every menu off and an open is refused
    /// before it touches anything: the user is told to wait (the open names a project file that does not exist, so
    /// an open that went ahead would fail with an error instead). A release, even a second one, gives the window back.
    /// </summary>
    [Fact]
    public async Task WhileAProjectChangeIsHeldAnOpenIsRefusedAndTheMenusAreOff()
    {
        string elsewhere = Path.Combine(_folder, "elsewhere", "project.db");
        bool busyWhileHeld = false, busyAfter = true;
        string[] enabledWhileHeld = [];
        var titles = new List<string>();
        Exception? openError = null;

        await Sta.RunAsync(async () =>
        {
            MainWindow window = ProjectWindow.Create();
            void OnMessage(AppMessage message) => titles.Add(message.Caption);
            AppMessageBox.Recorded += OnMessage;   // raised on this thread, so only this test's messages
            try
            {
                var hold = window.HoldProjectForChange();
                busyWhileHeld = window.IsBusy;
                enabledWhileHeld = ProjectWindow.TopMenus(window).Where(m => m.IsEnabled).Select(m => m.Header?.ToString() ?? "?").ToArray();
                try
                {
                    await ProjectWindow.RunActionAsync(window, new ScriptAction { Do = "open", Project = elsewhere });
                }
                catch (ScriptException ex)
                {
                    openError = ex;
                }
                hold.Dispose();
                hold.Dispose();
                busyAfter = window.IsBusy;
            }
            finally
            {
                AppMessageBox.Recorded -= OnMessage;
                window.Close();
            }
        });

        Assert.True(busyWhileHeld);
        Assert.Empty(enabledWhileHeld);
        Assert.NotNull(openError);
        Assert.Equal(["Project Busy"], titles);
        Assert.False(Directory.Exists(Path.GetDirectoryName(elsewhere)));
        Assert.False(busyAfter);
    }
}
