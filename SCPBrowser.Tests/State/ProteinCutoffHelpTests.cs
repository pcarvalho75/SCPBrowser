using System.Reflection;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using SCPBrowser.Controls;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.Load;

namespace SCPBrowser.Tests.State;

/// <summary>
/// What the Settings page says about its protein cutoff is what saving it does: the cutoff is stored with the project,
/// the open session is refiltered at once, and the Protein Groups tab shows the same value.
/// </summary>
[Collection(TimingLogCollection.Name)] // serial with the other tests that open the main window; Save writes a user setting
public sealed class ProteinCutoffHelpTests : IDisposable
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private readonly string _folder = TestData.NewScratchFolder("cutoffhelp");

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public void ThePageAndTheGuideSayThatSavingRefiltersTheOpenSession()
    {
        string page = Sta.Run(() => ScreenText.Of(new SettingsControl()).Distinct().Single(text => text.StartsWith("This is the main QC gate", StringComparison.Ordinal)));
        string guide = Regex.Replace(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Help", "SCPBrowserHelp.html")), @"\s+", " ");
        string row = Regex.Match(guide, "<tr><td>Min. Proteins per Cell</td>.*?</tr>").Value;

        foreach (string text in new[] { page, row })
        {
            Assert.Contains("refilters the open session at once", text);
            Assert.Contains("Protein Groups tab", text);   // where "Min protein groups" is
            Assert.DoesNotContain("next time the project is opened", text);
            Assert.DoesNotContain("next opening", text);
            Assert.DoesNotContain("on the Explorer", text);
        }

        string filters = Regex.Match(guide, "<h3>Protein-count filters</h3> <p>.*?</p>").Value;
        Assert.Contains("On the Protein Groups tab", filters);
        Assert.Contains("Min protein groups", filters);
        Assert.DoesNotContain("Explorer", filters);
    }

    [Fact]
    public async Task SavingTheCutoffStoresItAndRefiltersTheOpenSession()
    {
        string project = await LoadProject.CreateTwoPlateProjectAsync(_folder, withReference: false);
        int applied = -1, shown = -1;
        bool filteredAgain = false;

        await Sta.RunAsync(async () =>
        {
            MainWindow window = ProjectWindow.Create();
            try
            {
                await LoadProject.OpenAsync(window, project);
                var filters = LoadProject.Filters(window);
                var before = filters.FilteredData;
                typeof(MainWindow).GetMethod("Settings_Click", Private)!.Invoke(window, [window, new RoutedEventArgs()]);
                var page = ProjectWindow.Field<SettingsControl>(window, "SettingsDialog");
                await (Task)typeof(SettingsControl).GetMethod("LoadSettingsAsync", Private)!.Invoke(page, [])!;
                var cutoff = (Xceed.Wpf.Toolkit.IntegerUpDown)page.FindName("ProteinCutoffUpDown");
                Assert.Equal(0, cutoff.Value);

                cutoff.Value = 100;   // every run has 120 protein groups
                typeof(SettingsControl).GetMethod("SaveSettings_Click", Private)!.Invoke(page, [page, new RoutedEventArgs()]);

                filteredAgain = await LoadProject.UntilAsync(() => filters.ProteinCutoff == 100 && !ReferenceEquals(filters.FilteredData, before));
                applied = filters.ProteinCutoff;
                shown = ProjectWindow.Field<MainControl>(window, "MainControlTab").ProteinCutoff;
                await ProjectWindow.RunActionAsync(window, new ScriptAction { Do = "showTab", Tab = "Protein Groups" });   // until idle
            }
            finally { window.Close(); }
        });
        string? stored = await new ProjectDatabaseService(project).GetSettingAsync("ProteinCutoff");
        SqlitePools.Release(project);

        Assert.True(filteredAgain, "The open session was not filtered again.");
        Assert.Equal((100, 100, "100"), (applied, shown, stored));
    }

    [Fact]
    public void SavingWithNoProjectDoesNotClaimTheProteinCutoffWasStored()
    {
        var (status, cutoff) = Sta.Run(() =>
        {
            var page = new SettingsControl();
            var box = (Xceed.Wpf.Toolkit.IntegerUpDown)page.FindName("ProteinCutoffUpDown");
            box.Value = 100;
            typeof(SettingsControl).GetMethod("SaveSettings_Click", Private)!.Invoke(page, [page, new RoutedEventArgs()]);
            return (((TextBlock)page.FindName("SaveStatusText")).Text, box.Value);
        });

        Assert.DoesNotContain("successfully", status, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("no project is open", status, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(DataFilterService.DefaultProteinCutoff, cutoff);
    }
}
