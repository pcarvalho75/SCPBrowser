using System.Reflection;
using System.Windows.Controls;
using Microsoft.Data.Sqlite;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.State;

/// <summary>
/// New Project over an existing project honours Cancel during the overwrite backup: the old project is left as it was
/// and no error is shown; while the backup runs, editing a field cannot turn Create back on. The dialog is built, never
/// shown; its overwrite prompt is answered through a test hook and every message goes to the message service.
/// </summary>
[Collection(RunsAloneCollection.Name)] // the overwrite clears every SQLite pool of the process
public sealed class NewProjectCancelTests : IDisposable
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private readonly string _folder = TestData.NewScratchFolder("newproject");

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    /// <summary>A project named Old in its own folder, with one registered run.</summary>
    private async Task<string> OldProjectAsync()
    {
        string folder = Path.Combine(_folder, "project");
        Directory.CreateDirectory(folder);
        string path = Path.Combine(folder, "project.db");
        await new ProjectDatabaseService(path).CreateProjectAsync("Old", "the project already here");
        using (var connection = new SqliteConnection($"Data Source={path};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = @"
                INSERT INTO plates (project_id, plate_name) VALUES ((SELECT project_id FROM project_info LIMIT 1), 'Plate 1');
                INSERT INTO parquet_imports (plate_id, file_name, file_hash, import_timestamp, row_count, protein_count, cell_count, column_mapping)
                    VALUES (1, 'report.parquet', 'x', '2026-12-17', 0, 0, 1, '{}');
                INSERT INTO raw_files (import_id, plate_id, raw_file_name, biological_condition) VALUES (1, 1, 'run1', 'Control');";
            command.ExecuteNonQuery();
        }
        SqlitePools.Release(path);
        return path;
    }

    /// <summary>The project's name and its number of registered runs, read from the file.</summary>
    private static (string Name, long Runs) Read(string path)
    {
        using var connection = new SqliteConnection($"Data Source={path};Mode=ReadOnly;Pooling=False");
        connection.Open();
        using var name = connection.CreateCommand();
        name.CommandText = "SELECT project_name FROM project_info ORDER BY project_id LIMIT 1";
        using var runs = connection.CreateCommand();
        runs.CommandText = "SELECT COUNT(*) FROM raw_files";
        return ((string)name.ExecuteScalar()!, (long)runs.ExecuteScalar()!);
    }

    private sealed record Outcome(bool Created, List<string> Captions, bool CreateOnDuringBackup, bool CreateOnAfterEdit,
        bool NameFieldOnDuringBackup);

    /// <summary>
    /// Runs Create on a dialog for New in the old project's folder, the overwrite confirmed; when the backup has ended,
    /// <paramref name="duringBackup"/> runs on the dialog (an edit, a cancel) before anything is deleted.
    /// </summary>
    private async Task<Outcome> CreateOverOldAsync(string folder, Action<NewProjectDialog> duringBackup)
    {
        Outcome? outcome = null;
        await Sta.RunAsync(async () =>
        {
            var dialog = new NewProjectDialog();
            var nameBox = (TextBox)dialog.FindName("ProjectNameTextBox");
            var create = (Button)dialog.FindName("CreateButton");
            nameBox.Text = "New";
            ((TextBox)dialog.FindName("ProjectLocationTextBox")).Text = folder;
            ((TextBox)dialog.FindName("DescriptionTextBox")).Text = "a new project";
            bool createOnDuringBackup = true, createOnAfterEdit = true, nameOnDuringBackup = true;
            typeof(NewProjectDialog).GetField("_confirmOverwriteForTest", Private)!.SetValue(dialog, new Func<bool>(() => true));
            typeof(NewProjectDialog).GetField("_afterOverwriteBackupForTest", Private)!.SetValue(dialog, new Func<Task>(() =>
            {
                createOnDuringBackup = create.IsEnabled;
                nameOnDuringBackup = nameBox.IsEnabled;
                nameBox.Text = "Edited while the backup runs";
                createOnAfterEdit = create.IsEnabled;
                duringBackup(dialog);
                return Task.CompletedTask;
            }));

            var captions = new List<string>();
            void OnMessage(AppMessage message) => captions.Add(message.Caption);
            AppMessageBox.Recorded += OnMessage;   // raised on this thread, so only this test's messages
            try
            {
                bool created = await dialog.CreateProjectAsync();
                outcome = new Outcome(created, captions, createOnDuringBackup, createOnAfterEdit, nameOnDuringBackup);
            }
            finally
            {
                AppMessageBox.Recorded -= OnMessage;
                dialog.Close();
            }
        });
        return outcome!;
    }

    [Fact]
    public async Task CancelDuringTheOverwriteBackupLeavesTheOldProjectAndShowsNoError()
    {
        string old = await OldProjectAsync();
        var outcome = await CreateOverOldAsync(Path.GetDirectoryName(old)!, dialog => dialog.RequestCancel());

        Assert.False(outcome.Created);
        Assert.Equal(("Old", 1L), Read(old));
        Assert.Single(Directory.GetDirectories(_folder, "project_backup_*"));
        Assert.Empty(outcome.Captions);   // no error, no "backup complete, it will now be deleted"
        Assert.False(outcome.CreateOnDuringBackup);
        Assert.False(outcome.CreateOnAfterEdit, "an edit during the backup turned Create back on");
        Assert.False(outcome.NameFieldOnDuringBackup);
    }

    /// <summary>The same Create without a cancel replaces the old project, so the cancel above is what kept it.</summary>
    [Fact]
    public async Task WithoutACancelTheOverwriteReplacesTheOldProject()
    {
        string old = await OldProjectAsync();
        var outcome = await CreateOverOldAsync(Path.GetDirectoryName(old)!, _ => { });

        Assert.True(outcome.Created);
        Assert.Equal(("New", 0L), Read(old));   // the fields were read when Create began
        Assert.Single(Directory.GetDirectories(_folder, "project_backup_*"));
        Assert.Equal(["Backup Complete"], outcome.Captions);
        Assert.False(outcome.CreateOnAfterEdit);
    }
}
