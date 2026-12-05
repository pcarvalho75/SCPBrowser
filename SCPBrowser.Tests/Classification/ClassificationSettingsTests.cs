using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using SCPBrowser.Controls;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Classification;

/// <summary>
/// A project keeps its classification settings: the key markers, the prior weights, the excluded cell types and the
/// apply-markers flag are stored in the project file. The reference browser loads them when it opens, shows each cell
/// type's check box from its own item, and stores a change.
/// </summary>
public class ClassificationSettingsTests
{
    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) yield return match;
            foreach (var deeper in Descendants<T>(child)) yield return deeper;
        }
    }

    /// <summary>A browser laid out at a fixed size on the shared STA thread; no window is ever shown.</summary>
    private static OmicBrowserControl Browser(double height = 800)
    {
        var browser = new OmicBrowserControl();
        browser.Measure(new Size(1000, height));
        browser.Arrange(new Rect(0, 0, 1000, height));
        return browser;
    }

    private static Task<string> ProjectAsync(int classes) =>
        TestProjects.CreateWithReferenceAsync(TestProjects.Reference(Enumerable.Range(0, 30).Select(TestProjects.Gene).ToList(),
                                                                     Enumerable.Range(0, classes).Select(c => $"T{c:D2}").ToList()));

    /// <summary>The check box on the row that shows <paramref name="cellType"/>, after scrolling it into view.</summary>
    private static CheckBox CheckBoxOf(OmicBrowserControl browser, string cellType)
    {
        var list = (ListBox)browser.FindName("CellTypeListBox");
        var item = ((IEnumerable<CellTypeMetadata>)list.ItemsSource).Single(m => m.CellType == cellType);
        list.ScrollIntoView(item);
        list.UpdateLayout();
        var row = (ListBoxItem)list.ItemContainerGenerator.ContainerFromItem(item);
        return Descendants<CheckBox>(row).Single(c => c.Name == "EnabledCheckBox");
    }

    [Fact]
    public async Task AProjectWithNothingStoredAppliesItsMarkersAndExcludesNothing()
    {
        string path = await ProjectAsync(classes: 2);

        var settings = await ClassificationSettingsStore.LoadAsync(path);

        Assert.True(settings.ApplyKeyMarkers);
        Assert.Empty(settings.ExcludedCellTypes);
        Assert.Empty(settings.KeyMarkers);
        Assert.Empty(settings.PriorWeights);
    }

    [Fact]
    public async Task EverySettingIsReadBackFromTheProject()
    {
        string path = await ProjectAsync(classes: 3);
        var database = new ProjectDatabaseService(path);
        await database.SaveKeyMarkersAsync("T01", [TestProjects.Gene(2), TestProjects.Gene(5)]);
        await database.SavePriorWeightAsync("T02", 3.0);
        await ClassificationSettingsStore.SaveExcludedCellTypesAsync(path, ["T00", "T02"]);
        await ClassificationSettingsStore.SaveApplyKeyMarkersAsync(path, false);

        var settings = await ClassificationSettingsStore.LoadAsync(path);

        Assert.Equal(["GENE0002", "GENE0005"], settings.KeyMarkers["T01"].Order());
        Assert.Equal(3.0, settings.PriorWeights["T02"]);
        Assert.Equal(["T00", "T02"], settings.ExcludedCellTypes.Order());
        Assert.False(settings.ApplyKeyMarkers);
        Assert.Null(settings.MarkersToApply);   // turned off: a classification gets no key markers
    }

    [Fact]
    public async Task TheBrowserShowsTheStoredExclusionsOnEveryRowAndStoresAChange()
    {
        // Thirty cell types in a short list: the rows below the fold are created by recycling those scrolled away.
        string path = await ProjectAsync(classes: 30);
        await ClassificationSettingsStore.SaveExcludedCellTypesAsync(path, ["T27"]);
        await ClassificationSettingsStore.SaveApplyKeyMarkersAsync(path, false);

        await Sta.RunAsync(async () =>
        {
            var browser = Browser(height: 400);
            browser.SetKeyMarkers(new Dictionary<string, HashSet<string>>());
            await browser.LoadDataAsync(path);

            Assert.True(browser.Holds(path));
            Assert.False(browser.ApplyKeyMarkers);
            Assert.True(CheckBoxOf(browser, "T00").IsChecked);
            Assert.False(CheckBoxOf(browser, "T27").IsChecked);
            Assert.True(CheckBoxOf(browser, "T26").IsChecked);
            Assert.True(CheckBoxOf(browser, "T28").IsChecked);
            Assert.True(CheckBoxOf(browser, "T01").IsChecked);

            // Untick a type: it is excluded from the next classification and stored with the project.
            CheckBoxOf(browser, "T03").IsChecked = false;
            Assert.Equal(["T03", "T27"], browser.CurrentSettings().ExcludedCellTypes.Order());
            await browser.SettingsSaved;
        });

        var stored = await ClassificationSettingsStore.LoadAsync(path);
        Assert.Equal(["T03", "T27"], stored.ExcludedCellTypes.Order());
        Assert.False(stored.ApplyKeyMarkers);
    }

    [Fact]
    public async Task AClassificationUsesTheBrowsersSettingsOnlyForTheProjectItShows()
    {
        string shown = await ProjectAsync(classes: 2);
        string other = await ProjectAsync(classes: 2);
        await new ProjectDatabaseService(other).SaveKeyMarkersAsync("T01", [TestProjects.Gene(1)]);

        await Sta.RunAsync(async () =>
        {
            var browser = Browser();
            browser.SetKeyMarkers(new Dictionary<string, HashSet<string>> { ["T00"] = [TestProjects.Gene(7)] });
            await browser.LoadDataAsync(shown);

            // The project the browser shows: its settings, including an edit not stored yet.
            var current = await ClassificationSettingsStore.CurrentAsync(shown, browser);
            Assert.Equal(["GENE0007"], current.KeyMarkers["T00"]);

            // Another project: what that project stores, not what the browser shows.
            var stored = await ClassificationSettingsStore.CurrentAsync(other, browser);
            Assert.Equal(["GENE0001"], stored.KeyMarkers["T01"]);
            Assert.False(stored.KeyMarkers.ContainsKey("T00"));
        });
    }
}
