using System.Windows;
using System.Windows.Controls;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Orion;

/// <summary>
/// Where the Import menu offered a parquet file it offers search results from either engine, Orion first, and the
/// item still opens the import; the welcome screen says what a project takes. Both are drawn to pictures (Renders).
/// </summary>
public sealed class ImportMenuTests
{
    [Fact]
    public void TheImportMenuOffersSearchResultsOrionFirstAndOpensTheImport()
    {
        using var messages = TestMessages.Start();
        var (headers, getStarted, opened) = Sta.Run(() =>
        {
            var window = new MainWindow();
            try
            {
                var item = (MenuItem)window.FindName("ImportParquetMenuItem");
                var import = (MenuItem)item.Parent;
                string[] headers = import.Items.OfType<MenuItem>().Select(i => (string)i.Header).ToArray();
                var getStartedText = window.FindName("GetStartedText") as TextBlock;
                string getStarted = string.Concat(getStartedText?.Inlines.OfType<System.Windows.Documents.Run>().Select(run => run.Text) ?? []);

                // Without a project the import handler stops at its first check, which says so.
                int seen = messages.Count;
                item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, item));
                var opened = messages.Skip(seen).ToList();

                Renders.Save(Renders.TakeContent(window), "import-menu-welcome", 1400, 900);
                Renders.Save(SubmenuOf(import), "import-menu");
                return (headers, getStarted, opened);
            }
            finally
            {
                window.Close();
            }
        });

        Assert.Contains("Search _Results (Orion or DIA-NN)...", headers);
        Assert.DoesNotContain("_Parquet File...", headers);
        Assert.Contains("A project takes search results from Orion or DIA-NN.", getStarted);
        var message = Assert.Single(opened);
        Assert.Equal(("No Project Open", "Please open or create a project first."), (message.Caption, message.Text));
    }

    /// <summary>
    /// The items of a menu moved into a context menu that is laid out on its own, never opened: the submenu as the
    /// user sees it with a project open, every item enabled.
    /// </summary>
    private static FrameworkElement SubmenuOf(MenuItem parent)
    {
        var items = parent.Items.Cast<object>().ToList();
        parent.Items.Clear();
        var menu = new ContextMenu();
        foreach (object item in items)
        {
            if (item is MenuItem menuItem)
                menuItem.IsEnabled = true;
            menu.Items.Add(item);
        }
        return menu;
    }
}
