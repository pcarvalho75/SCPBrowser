using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Data.Sqlite;
using SCPBrowser.Controls;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Classification;

/// <summary>
/// Each key marker has a weight (Off, Normal, Strong) and may be expected low. Both are set in the reference browser,
/// stored with the project and read back by the next session; a project from before has every marker at Normal and
/// expected high.
/// </summary>
public class MarkerOptionTests
{
    private static Task<string> ProjectAsync() =>
        TestProjects.CreateWithReferenceAsync(TestProjects.Reference(Enumerable.Range(0, 30).Select(TestProjects.Gene).ToList(), ["A", "B", "C"]));

    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) yield return match;
            foreach (var deeper in Descendants<T>(child)) yield return deeper;
        }
    }

    /// <summary>A browser on the project at a fixed size (never shown), with type <paramref name="cellType"/> selected.</summary>
    private static async Task<OmicBrowserControl> OpenAsync(string path, string cellType)
    {
        var browser = new OmicBrowserControl();
        browser.Measure(new Size(1000, 900));
        browser.Arrange(new Rect(0, 0, 1000, 900));
        browser.SetKeyMarkers(await new ProjectDatabaseService(path).LoadAllKeyMarkersAsync());
        await browser.LoadDataAsync(path);
        var list = (ListBox)browser.FindName("CellTypeListBox");
        list.SelectedItem = ((IEnumerable<CellTypeMetadata>)list.ItemsSource).Single(m => m.CellType == cellType);
        ((StackPanel)browser.FindName("CellTypeDetailsPanel")).UpdateLayout();
        return browser;
    }

    private static (ComboBox weight, CheckBox low) ControlsOf(OmicBrowserControl browser, string gene)
    {
        var panel = (StackPanel)browser.FindName("CellTypeDetailsPanel");
        panel.UpdateLayout();
        return (Descendants<ComboBox>(panel).Single(c => Equals(c.Tag, gene)),
                Descendants<CheckBox>(panel).Single(c => Equals(c.Tag, gene)));
    }

    [Fact]
    public async Task AProjectFromBeforeHasEveryMarkerAtNormalAndExpectedHigh()
    {
        string path = await ProjectAsync();
        await new ProjectDatabaseService(path).SaveKeyMarkersAsync("A", [TestProjects.Gene(1), TestProjects.Gene(2)]);

        var settings = await ClassificationSettingsStore.LoadAsync(path);

        Assert.Equal([new MarkerDeclaration("GENE0001", "A"), new MarkerDeclaration("GENE0002", "A")], settings.Declarations());
        Assert.All(settings.Declarations(), d => Assert.Equal((MarkerStrength.Normal, MarkerDirection.High), (d.Strength, d.Direction)));

        await Sta.RunAsync(async () =>
        {
            var browser = await OpenAsync(path, "A");
            foreach (string gene in new[] { "GENE0001", "GENE0002" })
            {
                var (weight, low) = ControlsOf(browser, gene);
                Assert.Equal(MarkerStrength.Normal, weight.SelectedItem);
                Assert.False(low.IsChecked);
            }
        });
    }

    [Fact]
    public async Task AWeightAndADirectionSetInTheBrowserSurviveARestart()
    {
        string path = await ProjectAsync();
        await new ProjectDatabaseService(path).SaveKeyMarkersAsync("B", [TestProjects.Gene(3), TestProjects.Gene(4)]);

        await Sta.RunAsync(async () =>
        {
            var browser = await OpenAsync(path, "B");
            var (weight, low) = ControlsOf(browser, "GENE0003");
            weight.SelectedItem = MarkerStrength.Strong;
            (_, low) = ControlsOf(browser, "GENE0003");   // the panel is rebuilt after each change
            low.IsChecked = true;
            (weight, _) = ControlsOf(browser, "GENE0004");
            weight.SelectedItem = MarkerStrength.Off;
            await browser.SettingsSaved;

            // The check of an expected-low marker is judged from the bottom.
            Assert.Equal(MarkerDirection.Low, browser.MarkerChecks().Single(c => c.Gene == "GENE0003").Direction);
        });

        // A new session: the store and a new browser read the same values back.
        var settings = await ClassificationSettingsStore.LoadAsync(path);
        Assert.Equal(new MarkerDeclaration("GENE0003", "B", MarkerDirection.Low, MarkerStrength.Strong), settings.Declaration("B", "GENE0003"));
        Assert.Equal(new MarkerDeclaration("GENE0004", "B", MarkerDirection.High, MarkerStrength.Off), settings.Declaration("B", "GENE0004"));

        await Sta.RunAsync(async () =>
        {
            var browser = await OpenAsync(path, "B");
            var (weight3, low3) = ControlsOf(browser, "GENE0003");
            var (weight4, low4) = ControlsOf(browser, "GENE0004");
            Assert.Equal(MarkerStrength.Strong, weight3.SelectedItem);
            Assert.True(low3.IsChecked);
            Assert.Equal(MarkerStrength.Off, weight4.SelectedItem);
            Assert.False(low4.IsChecked);
            Assert.Equal(MarkerStrength.Strong, browser.CurrentSettings().Declaration("B", "GENE0003").Strength);
        });
    }
    [Fact]
    public async Task AReloadWhileTheSaveIsHeldBackKeepsTheNewWeightAndDirection()
    {
        // An older project: no table of marker options yet. Its other settings tables exist, so reading them writes nothing.
        string path = await ProjectAsync();
        await new ProjectDatabaseService(path).SaveKeyMarkersAsync("B", [TestProjects.Gene(3)]);
        await ClassificationSettingsStore.LoadAsync(path);
        var held = new MarkerDeclaration("GENE0003", "B", MarkerDirection.Low, MarkerStrength.Strong);

        await Sta.RunAsync(async () =>
        {
            var browser = await OpenAsync(path, "B");

            // Another connection holds the write lock: the browser's save waits for it, reads do not.
            using var blocker = new SqliteConnection($"Data Source={path};Pooling=False");
            await blocker.OpenAsync();
            using (var begin = blocker.CreateCommand()) { begin.CommandText = "BEGIN IMMEDIATE"; await begin.ExecuteNonQueryAsync(); }

            var (weight, _) = ControlsOf(browser, "GENE0003");
            weight.SelectedItem = MarkerStrength.Strong;
            var (_, low) = ControlsOf(browser, "GENE0003");
            low.IsChecked = true;

            // Reopen the Project Browser while the save is still held back, then let the save go.
            browser.SetKeyMarkers(await new ProjectDatabaseService(path).LoadAllKeyMarkersAsync());
            var reload = browser.LoadDataAsync(path);
            await Task.Delay(300);
            using (var end = blocker.CreateCommand()) { end.CommandText = "ROLLBACK"; await end.ExecuteNonQueryAsync(); }
            await reload;

            var list = (ListBox)browser.FindName("CellTypeListBox");
            list.SelectedItem = ((IEnumerable<CellTypeMetadata>)list.ItemsSource).Single(m => m.CellType == "B");
            var (weightAfter, lowAfter) = ControlsOf(browser, "GENE0003");
            Assert.Equal(MarkerStrength.Strong, weightAfter.SelectedItem);
            Assert.True(lowAfter.IsChecked);
            // What the next classification of this project is given.
            Assert.Equal(held, (await ClassificationSettingsStore.CurrentAsync(path, browser)).Declaration("B", "GENE0003"));
            await browser.SettingsSaved;
        });

        Assert.Equal(held, (await ClassificationSettingsStore.LoadAsync(path)).Declaration("B", "GENE0003"));
    }
}
