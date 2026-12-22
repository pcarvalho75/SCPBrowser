using System.Collections.Specialized;
using System.Reflection;
using System.Windows.Controls;
using Microsoft.Data.Sqlite;
using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.Load;

namespace SCPBrowser.Tests.State;

/// <summary>
/// The Recent Projects list is on screen before any project is read, names the project just closed, keeps one that is
/// not found, greyed, and lets every project's file go: a folder can be moved as soon as its project is closed, left for
/// another one, or was only listed.
/// </summary>
[Collection(TimingLogCollection.Name)] // serial with the other tests that open the main window
public sealed class RecentProjectsTests : IDisposable
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private readonly string _folder = TestData.NewScratchFolder("recentprojects");
    private readonly object _settings = typeof(App).Assembly.GetType("SCPBrowser.Settings", throwOnError: true)!.GetProperty("Default")!.GetValue(null)!;
    private readonly PropertyInfo _recent = typeof(App).Assembly.GetType("SCPBrowser.Settings", throwOnError: true)!.GetProperty("RecentProjects")!;
    private readonly object? _before;

    public RecentProjectsTests() => _before = _recent.GetValue(_settings);

    public void Dispose()
    {
        _recent.SetValue(_settings, _before);
        SqlitePools.ReleaseFolder(_folder);
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private void Recent(params string[] projects)
    {
        var list = new StringCollection();
        list.AddRange(projects);
        _recent.SetValue(_settings, list);
    }

    private async Task<string> ProjectAsync(string folder, string name, string description = "")
    {
        string project = Path.Combine(Directory.CreateDirectory(Path.Combine(_folder, folder)).FullName, "project.db");
        await new ProjectDatabaseService(project).CreateProjectAsync(name, description);
        SqlitePools.Release(project);
        return project;
    }

    private static Task ListAsync(MainWindow window) => (Task)typeof(MainWindow).GetMethod("LoadRecentProjectsUI", Private)!.Invoke(window, [])!;
    private static List<RecentProjectItem> Listed(MainWindow window) =>
        ProjectWindow.Field<ItemsControl>(window, "RecentProjectsList").Items.Cast<RecentProjectItem>().ToList();

    private static async Task WithWindowAsync(Func<MainWindow, Task> act) => await Sta.RunAsync(async () =>
    {
        MainWindow window = ProjectWindow.Create();
        try { await act(window); }
        finally { window.Close(); }
    });

    [Fact]
    public async Task TheListIsOnScreenBeforeAnyProjectIsReadAndKeepsOneThatIsNotFound()
    {
        string there = await ProjectAsync("folder one", "Muscle atlas", "Six plates");
        string gone = Path.Combine(_folder, "folder two", "project.db");
        List<string> first = [], then = [];
        bool missing = false, missingFirst = true;
        string? description = null;

        await WithWindowAsync(async window =>
        {
            Recent(there, gone);
            var reading = ListAsync(window);     // its continuations need this thread, so nothing was read yet
            first = Listed(window).Select(i => i.Name).ToList();
            missingFirst = Listed(window).Any(i => i.IsMissing);
            await reading;
            then = Listed(window).Select(i => i.Name).ToList();
            missing = Listed(window)[1].IsMissing;
            description = Listed(window)[1].Description;
            var welcome = ProjectWindow.Field<Border>(window, "WelcomeScreen");
            Renders.Save(welcome, "E77-recent-projects", welcome.ActualWidth, welcome.ActualHeight);
        });

        Assert.Equal(["folder one", "folder two"], first);
        Assert.False(missingFirst);
        Assert.Equal(["Muscle atlas", "folder two"], then);
        Assert.True(missing);
        Assert.Contains("Not found", description);
    }

    [Fact]
    public async Task AProjectJustClosedIsListed()
    {
        string project = await LoadProject.CreateTwoPlateProjectAsync(Directory.CreateDirectory(Path.Combine(_folder, "a")).FullName);
        List<string> listed = [];

        await WithWindowAsync(async window =>
        {
            Recent();
            await ListAsync(window);
            await LoadProject.OpenAsync(window, project);
            typeof(MainWindow).GetMethod("AddToRecentProjects", Private)!.Invoke(window, [project]);   // a scripted window adds none
            typeof(MainWindow).GetMethod("CloseProject", Private)!.Invoke(window, []);
            listed = Listed(window).Select(i => i.Path).ToList();
        });

        Assert.Equal([project], listed);   // empty until the next start, before
    }

    /// <summary>Close Project, opening another project, and listing a project each leave the project's folder free.</summary>
    [Fact]
    public async Task TheFolderOfAProjectNoLongerOpenCanBeMovedAtOnce()
    {
        string a = await LoadProject.CreateTwoPlateProjectAsync(Directory.CreateDirectory(Path.Combine(_folder, "a")).FullName);
        string b = await LoadProject.CreateTwoPlateProjectAsync(Directory.CreateDirectory(Path.Combine(_folder, "b")).FullName);
        string listed = await ProjectAsync("listed", "Only listed");
        var moved = new List<string>();
        void Move(string folder)
        {
            Directory.Move(Path.Combine(_folder, folder), Path.Combine(_folder, folder + " moved"));   // throws while a file in it is held
            moved.Add(folder);
        }

        await WithWindowAsync(async window =>
        {
            Recent(listed);
            await ListAsync(window);
            Move("listed");

            await LoadProject.OpenAsync(window, a);
            await ProjectWindow.Field<PeptideTicControl>(window, "PeptideTicTab").WhenChartIdleAsync();
            await LoadProject.OpenAsync(window, b);
            Move("a");

            await ProjectWindow.Field<PeptideTicControl>(window, "PeptideTicTab").WhenChartIdleAsync();
            typeof(MainWindow).GetMethod("CloseProject", Private)!.Invoke(window, []);
            await ListAsync(window);
            Move("b");
        });

        Assert.Equal(["listed", "a", "b"], moved);
    }

    /// <summary>
    /// Closing starts a new read of a project whose previous read has not finished. The new read still shows the project's
    /// name, and the folder can be moved once that read has let the file go.
    /// </summary>
    [Fact]
    public async Task AProjectClosedWhileItsRecentEntryIsBeingReadKeepsItsNameAndCanBeMoved()
    {
        string project = await ProjectAsync("held", "Held atlas");
        string shown = "", description = "";
        bool moved = false;

        await WithWindowAsync(async window =>
        {
            Recent(project);
            using (var held = new SqliteConnection(DatabaseServiceBase.ConnectionStringFor(project, pooling: false)))
            {
                held.Open();
                using var command = held.CreateCommand();
                command.CommandText = "BEGIN EXCLUSIVE";
                command.ExecuteNonQuery();

                var first = ListAsync(window);
                await Task.Delay(300);
                typeof(MainWindow).GetMethod("CloseProject", Private)!.Invoke(window, []);
                await Task.Delay(200);
                command.CommandText = "COMMIT";
                command.ExecuteNonQuery();
                await first;
            }

            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (DateTime.UtcNow < deadline)
            {
                var item = Listed(window)[0];
                shown = item.Name;
                description = item.Description ?? "";
                if (shown == "Held atlas")
                {
                    try
                    {
                        Directory.Move(Path.Combine(_folder, "held"), Path.Combine(_folder, "held moved"));
                        moved = true;
                        break;
                    }
                    catch (IOException)
                    {
                        await Task.Delay(50);
                    }
                }
                else
                {
                    await Task.Delay(50);
                }
            }
        });

        Assert.Equal("Held atlas", shown);
        Assert.DoesNotContain("could not be read", description);
        Assert.True(moved);
    }
}
