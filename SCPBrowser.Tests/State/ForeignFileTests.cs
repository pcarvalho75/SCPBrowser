using System.Reflection;
using Microsoft.Data.Sqlite;
using SCPBrowser.Controls;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.Load;

namespace SCPBrowser.Tests.State;

/// <summary>
/// Open Project on a file that is no project (another program's database, a file that is no database, a file that is not
/// there) says so, writes nothing into it and leaves the open project open.
/// </summary>
[Collection(TimingLogCollection.Name)] // serial with the other tests that open the main window
public sealed class ForeignFileTests : IDisposable
{
    private readonly ScratchFolder _scratch = TestData.Scratch("foreignfile");

    public void Dispose() => _scratch.Dispose();

    [Theory]
    [InlineData("database")]
    [InlineData("text")]
    [InlineData("missing")]
    public async Task AFileThatIsNoProjectIsRefusedUntouchedAndTheOpenProjectStays(string kind)
    {
        string foreign = Path.Combine(_scratch.Path, "other-program.db");
        if (kind == "database")
            using (var connection = new SqliteConnection($"Data Source={foreign};Pooling=False"))
            {
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = "CREATE TABLE photos (name TEXT); INSERT INTO photos VALUES ('beach');";
                command.ExecuteNonQuery();
            }
        else if (kind == "text")
            File.WriteAllText(foreign, new string('x', 5000));
        byte[]? before = File.Exists(foreign) ? File.ReadAllBytes(foreign) : null;
        string mine = await LoadProject.CreateTwoPlateProjectAsync(Directory.CreateDirectory(Path.Combine(_scratch.Path, "mine")).FullName);

        using var messages = TestMessages.Start();
        string? open = null;
        int runs = 0;
        await Sta.RunAsync(async () =>
        {
            MainWindow window = ProjectWindow.Create();
            try
            {
                await LoadProject.OpenAsync(window, mine);
                await ProjectWindow.OpenAsync(window, foreign);
                open = (string?)typeof(MainWindow).GetProperty("_currentProjectPath", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(window)
                    ?? (string?)typeof(MainWindow).GetField("_currentProjectPath", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(window);
                runs = ProjectWindow.Field<MainControl>(window, "MainControlTab").LoadedData?.RawFileNames.Count ?? 0;
            }
            finally
            {
                window.Close();
            }
        });
        SqlitePools.Release(mine);
        SqlitePools.Release(foreign);

        var message = Assert.Single(messages, m => m.IsProblem);
        Assert.Equal("Not a Project", message.Caption);
        Assert.Contains(foreign, message.Text);
        Assert.Contains(kind == "missing" ? "was not found" : "not an SCPBrowser project", message.Text);
        Assert.Equal(before, File.Exists(foreign) ? File.ReadAllBytes(foreign) : null);
        Assert.Equal(mine, open);
        Assert.Equal(LoadProject.Runs, runs);
    }
}
