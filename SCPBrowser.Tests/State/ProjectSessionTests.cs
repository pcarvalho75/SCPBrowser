using System.Reflection;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.State;

/// <summary>One session per open project: opening another one replaces all of it, closing drops it.</summary>
[Collection(TimingLogCollection.Name)] // serial with the other tests that create the main window
public sealed class ProjectSessionTests : IDisposable
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private readonly string _folder = TestData.NewScratchFolder("session");

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private async Task<string> EmptyProjectAsync(string name)
    {
        string folder = Path.Combine(_folder, name);
        Directory.CreateDirectory(folder);
        string path = Path.Combine(folder, "project.db");
        await new ProjectDatabaseService(path).CreateProjectAsync(name, "empty project for a session test");
        return path;
    }

    private static ProjectSession? SessionOf(MainWindow window) =>
        (ProjectSession?)typeof(MainWindow).GetField("_session", Private)!.GetValue(window);

    // The path every project service reads and writes.
    private static string? PathOf(object? service) =>
        (string?)typeof(DatabaseServiceBase).GetField("_projectDbPath", Private)!.GetValue(service);

    private static object? Member(MainWindow window, string name) =>
        typeof(MainWindow).GetProperty(name, Private)!.GetValue(window);

    [Fact]
    public async Task OpeningAnotherProjectReplacesTheWholeSessionAndClosingDropsIt()
    {
        string a = await EmptyProjectAsync("A"), b = await EmptyProjectAsync("B");
        ProjectSession? first = null, second = null, afterClose = new ProjectSession("placeholder");
        string?[] servicePaths = [];
        object?[] membersAfterClose = [];
        string? crashLogProject = null;

        await Sta.RunAsync(async () =>
        {
            MainWindow window = ProjectWindow.Create();
            try
            {
                await ProjectWindow.OpenAsync(window, a);
                first = SessionOf(window);
                await ProjectWindow.OpenAsync(window, b);
                second = SessionOf(window);
                crashLogProject = App.CurrentProjectPath;
                servicePaths =
                [
                    (string?)Member(window, "_currentProjectPath"),
                    (string?)Member(window, "_projectReferenceDatabasePath"),
                    PathOf(Member(window, "_projectDatabaseService")),
                    PathOf(Member(window, "_parquetService")),
                    PathOf(Member(window, "_plateService")),
                    PathOf(Member(window, "_cellTypeService")),
                ];

                typeof(MainWindow).GetMethod("CloseProject", Private)!.Invoke(window, null);
                afterClose = SessionOf(window);
                string[] forwarded = ["_currentProjectPath", "_projectDatabaseService", "_parquetService", "_plateService",
                    "_cellTypeService", "_dataFilterService", "_projectReferenceDatabasePath"];
                membersAfterClose = forwarded.Select(n => Member(window, n)).ToArray();
            }
            finally
            {
                window.Close();
            }
        });

        Assert.NotNull(first);
        Assert.NotNull(second);
        Assert.NotSame(first, second);
        Assert.NotSame(first!.Filters, second!.Filters);
        Assert.Equal(a, first.ProjectPath);
        Assert.Equal(b, second.ProjectPath);
        Assert.All(servicePaths, p => Assert.Equal(b, p));
        Assert.Equal(b, crashLogProject);

        Assert.Null(afterClose);
        Assert.All(membersAfterClose, Assert.Null);
    }

    [Fact]
    public async Task RegisteredResetsRunOncePerProjectSwitchInOrderEvenWhenOneFails()
    {
        string a = await EmptyProjectAsync("A"), b = await EmptyProjectAsync("B");
        var calls = new List<string>();
        IReadOnlyList<string> errors = [], views = [];
        int afterFirstOpen = -1, afterSwitch = -1;

        await Sta.RunAsync(async () =>
        {
            MainWindow window = ProjectWindow.Create();
            try
            {
                window.RegisterProjectReset("first", () => calls.Add("first"));
                window.RegisterProjectReset("broken", () => throw new InvalidOperationException("cannot reset"));
                window.RegisterProjectReset("last", () => calls.Add("last"));
                views = window.ProjectResetViews;

                await ProjectWindow.OpenAsync(window, a);
                afterFirstOpen = calls.Count;        // nothing to leave yet
                await ProjectWindow.OpenAsync(window, b);
                afterSwitch = calls.Count;
                errors = window.ProjectResetErrors;
                typeof(MainWindow).GetMethod("CloseProject", Private)!.Invoke(window, null);
            }
            finally
            {
                window.Close();
            }
        });

        Assert.Equal(["first", "broken", "last"], views.Skip(views.Count - 3));   // after the views the window registers itself
        Assert.Equal(0, afterFirstOpen);
        Assert.Equal(2, afterSwitch);
        Assert.Equal(["first", "last", "first", "last"], calls);   // opening B, then closing it
        Assert.Equal(["broken: cannot reset"], errors);
    }
}
