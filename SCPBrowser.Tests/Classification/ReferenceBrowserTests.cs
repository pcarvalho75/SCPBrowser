using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using SCPBrowser.Controls;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Classification;

/// <summary>
/// The reference browser survives being reloaded while a cell type is shown: the details panel is cleared, and a
/// click on a gene never fails because the key-marker store was replaced underneath it.
/// </summary>
public class ReferenceBrowserTests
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

    private static List<Border> GeneRows(OmicBrowserControl browser)
    {
        var panel = (StackPanel)browser.FindName("CellTypeDetailsPanel");
        panel.UpdateLayout();
        return Descendants<Border>(panel).Where(b => b.Tag is string).ToList();
    }

    private static void Click(UIElement element) =>
        element.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left) { RoutedEvent = UIElement.MouseLeftButtonUpEvent });

    private static void Select(OmicBrowserControl browser, string cellType)
    {
        var list = (ListBox)browser.FindName("CellTypeListBox");
        list.SelectedItem = ((IEnumerable<CellTypeMetadata>)list.ItemsSource).Single(m => m.CellType == cellType);
    }

    private static Window Host(OmicBrowserControl browser) => new()
    {
        Content = browser, Width = 1000, Height = 800, ShowInTaskbar = false, ShowActivated = false,
        WindowStartupLocation = WindowStartupLocation.Manual, Left = -3000, Top = -3000,
    };

    [Fact]
    public async Task ReopeningAfterLookingAtATypeWithoutMarkersThenClickingAGeneRaisesNoError()
    {
        string path = await TestProjects.CreateWithReferenceAsync(
            TestProjects.Reference(Enumerable.Range(0, 30).Select(TestProjects.Gene).ToList()));

        await Sta.RunAsync(async () =>
        {
            var browser = new OmicBrowserControl();
            var window = Host(browser);
            window.Show();
            try
            {
                // Open the browser and look at type A, which has no key markers.
                browser.SetKeyMarkers(new Dictionary<string, HashSet<string>>());
                await browser.LoadDataAsync(path);
                Select(browser, "A");
                Assert.NotEmpty(GeneRows(browser));

                // Close and reopen, as the Project Browser does: key markers from the project, then a reload.
                browser.SetKeyMarkers(new Dictionary<string, HashSet<string>>());
                await browser.LoadDataAsync(path);

                // Whatever is still on screen can be clicked without an error, and the panel no longer shows a type.
                foreach (var row in GeneRows(browser)) Click(row);
                Assert.Empty(GeneRows(browser));

                // Choosing the type again and clicking a gene makes it a key marker.
                Select(browser, "A");
                var gene = GeneRows(browser).First();
                Click(gene);
                Assert.Contains((string)gene.Tag, browser.GetKeyMarkers()["A"]);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public async Task ReplacingTheMarkerStoreWhileATypeIsShownDoesNotBreakAGeneClick()
    {
        string path = await TestProjects.CreateWithReferenceAsync(
            TestProjects.Reference(Enumerable.Range(0, 30).Select(TestProjects.Gene).ToList()));

        await Sta.RunAsync(async () =>
        {
            var browser = new OmicBrowserControl();
            var window = Host(browser);
            window.Show();
            try
            {
                await browser.LoadDataAsync(path);
                Select(browser, "B");
                browser.SetKeyMarkers(new Dictionary<string, HashSet<string>>());   // store replaced, panel still open

                var gene = GeneRows(browser).First();
                Click(gene);

                Assert.Contains((string)gene.Tag, browser.GetKeyMarkers()["B"]);
            }
            finally
            {
                window.Close();
            }
        });
    }
}
