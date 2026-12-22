using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using SCPBrowser.Controls;
using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.Load;

namespace SCPBrowser.Tests.State;

/// <summary>
/// A setting that is stored and cannot be read is never taken as "not set": negative-control settings that are damaged stop
/// the load until the user says to go on without them, the Conditions tab says so and stores new ones only on Apply, and a
/// damaged list of excluded cell types stops the classification with its reason.
/// </summary>
[Collection(TimingLogCollection.Name)] // serial with the other tests that open the main window
public sealed class UnreadableSettingTests : IDisposable
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private const string Damaged = "{\"Conditions\":[\"blank\"],\"MinFraction\":\"half\"}";
    private readonly ScratchFolder _scratch = TestData.Scratch("unreadablesetting");

    public void Dispose() => _scratch.Dispose();

    private async Task<(string Path, ProjectDatabaseService Database)> ProjectAsync()
    {
        string project = await LoadProject.CreateTwoPlateProjectAsync(_scratch.Path);
        var database = new ProjectDatabaseService(project);
        await database.SetSettingAsync("negctrl.Settings", Damaged);
        SqlitePools.Release(project);
        return (project, database);
    }

    [Fact]
    public async Task ReadingThemThrowsAndNoneStoredGivesTheDefaults()
    {
        var (project, database) = await ProjectAsync();

        var refused = await Assert.ThrowsAsync<UnreadableSettingException>(() => NegativeControlSettings.LoadAsync(database));
        Assert.StartsWith("The negative-control settings stored in this project (which conditions are blanks, and the background removal) cannot be read:", refused.Message);
        await database.SetSettingAsync("negctrl.Settings", "");
        Assert.Empty((await NegativeControlSettings.LoadAsync(database)).Conditions);

        await database.SetSettingAsync(ClassificationSettingsStore.ExcludedCellTypesSetting, "[\"A\"");
        Assert.StartsWith("The list of cell types left out of the classification",
            (await Assert.ThrowsAsync<UnreadableSettingException>(() => ClassificationSettingsStore.LoadAsync(project))).Message);
        SqlitePools.Release(project);
    }

    /// <summary>Nobody answers in a test, so the question is answered No: no data is loaded, and what is stored stays.</summary>
    [Fact]
    public async Task TheOpenAsksAndLoadsNoDataWithoutAYes()
    {
        var (project, database) = await ProjectAsync();
        using var messages = TestMessages.Start();
        int runs = -1;

        await Sta.RunAsync(async () =>
        {
            MainWindow window = ProjectWindow.Create();
            try
            {
                await ProjectWindow.OpenAsync(window, project);
                runs = ProjectWindow.Field<MainControl>(window, "MainControlTab").LoadedData?.RawFileNames.Count ?? 0;
            }
            finally
            {
                window.Close();
            }
        });
        string stored = await database.GetSettingAsync("negctrl.Settings");
        SqlitePools.Release(project);

        Assert.Equal(0, runs);
        Assert.Contains(messages, m => m.Caption == "Negative Controls Not Readable" && m.Text.Contains("the blanks count as cells"));
        Assert.Equal(Damaged, stored);
    }

    [Fact]
    public async Task TheConditionsTabSaysSoAndKeepsWhatIsStoredUntilApply()
    {
        var (project, database) = await ProjectAsync();

        string preview = await Sta.RunAsync(async () =>
        {
            var tab = new ConditionsBrowserControl();
            await tab.LoadDataAsync(project);
            typeof(ConditionsBrowserControl).GetMethod("RefreshNegativeControls", Private)!.Invoke(tab, [true]);
            Assert.False(tab.HasPendingNegativeControlChanges);
            return string.Join("\n", ScreenText.Of((Panel)tab.FindName("PreviewPanel")));
        });
        string stored = await database.GetSettingAsync("negctrl.Settings");
        SqlitePools.Release(project);

        Assert.Contains("cannot be read", preview);
        Assert.Contains("set the negative controls again and press Apply", preview);
        Assert.Equal(Damaged, stored);
    }
}
