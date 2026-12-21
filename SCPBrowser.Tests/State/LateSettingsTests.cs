using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.State;

/// <summary>
/// The Settings page shows and saves the settings of the project it was last given: a read of the project before it that
/// ends late changes nothing on it, and nothing can be saved while the page still shows other values than the project's.
/// </summary>
[Collection(RunsAloneCollection.Name)] // Save writes user settings; they are put back after it
public sealed class LateSettingsTests : IDisposable
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private readonly string _folder = TestData.NewScratchFolder("latesettings");

    public void Dispose()
    {
        SqlitePools.ReleaseFolder(_folder);
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private async Task<ProjectDatabaseService> ProjectAsync(string name, string confidence, string cutoff)
    {
        var db = new ProjectDatabaseService(Path.Combine(Directory.CreateDirectory(Path.Combine(_folder, name)).FullName, "project.db"));
        await db.CreateProjectAsync(name, "");
        await db.SetSettingAsync("ClassificationConfidenceThreshold", confidence);
        await db.SetSettingAsync("ProteinCutoff", cutoff);
        return db;
    }

    private static Task Load(SettingsControl page) => (Task)typeof(SettingsControl).GetMethod("LoadSettingsAsync", Private)!.Invoke(page, null)!;

    private static void Save(SettingsControl page) =>
        typeof(SettingsControl).GetMethod("SaveSettings_Click", Private)!.Invoke(page, [page, new RoutedEventArgs()]);

    private static (double?, int?) Shown(SettingsControl page) => (((Xceed.Wpf.Toolkit.DoubleUpDown)page.FindName("ConfidenceThresholdUpDown")).Value,
        ((Xceed.Wpf.Toolkit.IntegerUpDown)page.FindName("ProteinCutoffUpDown")).Value);

    private static async Task<(string?, string?)> StoredAsync(ProjectDatabaseService db) =>
        (await db.GetSettingAsync("ClassificationConfidenceThreshold"), await db.GetSettingAsync("ProteinCutoff"));

    /// <summary>Holds every read of <paramref name="held"/> until the returned source is completed.</summary>
    private static TaskCompletionSource Hold(SettingsControl page, ProjectDatabaseService held)
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        typeof(SettingsControl).GetField("_readSetting", Private)!.SetValue(page, new Func<ProjectDatabaseService, string, Task<string>>(async (db, key) =>
        {
            if (ReferenceEquals(db, held))
                await release.Task;
            return await db.GetSettingAsync(key);
        }));
        return release;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AReadOfTheProjectBefore_ThatEndsLate_ChangesNothing(bool anotherOpens)
    {
        var a = await ProjectAsync("A", "0.9", "1500");
        var b = await ProjectAsync("B", "0.2", "300");
        (double?, int?) before = default, after = default;
        await Sta.RunAsync(async () =>
        {
            var page = new SettingsControl();
            var release = Hold(page, a);
            page.SetDatabaseService(a);
            Task late = Load(page);
            page.SetDatabaseService(anotherOpens ? b : null);
            await Load(page);
            before = Shown(page);
            release.SetResult();
            await late;
            after = Shown(page);
            if (anotherOpens)
                Save(page);
        });

        Assert.Equal(before, after);
        if (anotherOpens)
            Assert.Equal((0.2, 300), after);
        Assert.Equal(("0.2", "300"), await StoredAsync(b));
        Assert.Equal(("0.9", "1500"), await StoredAsync(a));
    }

    [Fact]
    public async Task NothingIsSavedWhileTheProjectsSettingsAreStillRead()
    {
        var a = await ProjectAsync("A", "0.9", "1500");
        var b = await ProjectAsync("B", "0.2", "300");
        bool during = true, after = false;
        await Sta.RunAsync(async () =>
        {
            var page = new SettingsControl();
            var release = Hold(page, b);
            page.SetDatabaseService(a);
            await Load(page);
            page.SetDatabaseService(b);
            Task loading = Load(page);   // the page still shows A's values
            during = ((Button)page.FindName("SaveButton")).IsEnabled;
            Save(page);
            Assert.Equal(("0.2", "300"), await StoredAsync(b));
            release.SetResult();
            await loading;
            after = ((Button)page.FindName("SaveButton")).IsEnabled;
            Assert.Equal((0.2, 300), Shown(page));
        });

        Assert.False(during);
        Assert.True(after);
    }
}
