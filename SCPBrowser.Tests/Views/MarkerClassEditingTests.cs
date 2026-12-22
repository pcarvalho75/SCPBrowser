using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Data.Sqlite;
using SCPBrowser.Controls;
using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Classification;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Views;

/// <summary>
/// Editing marker classes keeps what the user has: a new name renames the class selected instead of making a twin that ties
/// with it, no class is written over by another, and a change the project cannot store is told and taken off the screen.
/// A clipboard that another program holds gives a message, not the unexpected-error dialog.
/// </summary>
public class MarkerClassEditingTests
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    private static async Task<(MarkerClassesControl Tab, string Path)> OpenAsync()
    {
        string path = await ClassificationReplacementTests.MarkerProjectAsync();
        var tab = new MarkerClassesControl();
        tab.Measure(new Size(1000, 800));
        tab.Arrange(new Rect(0, 0, 1000, 800));
        await tab.LoadAsync(path);
        return (tab, path);
    }

    private static async Task CallAsync(MarkerClassesControl tab, string handler, object? sender = null)
    {
        typeof(MarkerClassesControl).GetMethod(handler, Private)!.Invoke(tab, [sender ?? tab, new RoutedEventArgs()]);
        await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.ApplicationIdle);
    }

    private static void Select(MarkerClassesControl tab, string name)
    {
        var list = (ListBox)tab.FindName("ClassList");
        list.SelectedItem = list.Items.OfType<MarkerClass>().Single(c => c.Name == name);
    }

    private static TextBox Box(MarkerClassesControl tab, string name) => (TextBox)tab.FindName(name);

    /// <summary>The classes the project holds: "name on/off: markers in use / switched off".</summary>
    private static async Task<List<string>> StoredAsync(string path) => (await new MarkerClassificationService(path).GetClassesAsync())
        .Select(c => $"{c.Name} {(c.Enabled ? "on" : "off")}: {string.Join(",", c.EnabledGenes.Order())} / {string.Join(",", c.DisabledGenes.Order())}").ToList();

    [Fact]
    public async Task ANewNameRenamesTheClassWithItsMarkers()
    {
        List<string> stored = [];
        Dictionary<string, int> before = [], after = [];
        string selected = "";
        await Sta.RunAsync(async () =>
        {
            var (tab, path) = await OpenAsync();
            var service = new MarkerClassificationService(path);
            await service.SetMarkerEnabledAsync("Alpha", "GENE0003", false);
            await tab.LoadAsync(path);
            before = await service.ClassifyAndStoreAsync();
            Select(tab, "Alpha");
            Box(tab, "NameBox").Text = "Alpha cells";
            await CallAsync(tab, "SaveClass_Click");
            // A second correction right after the first renames again.
            Box(tab, "NameBox").Text = "Alpha 2";
            await CallAsync(tab, "SaveClass_Click");
            stored = await StoredAsync(path);
            after = await service.ClassifyAndStoreAsync();
            selected = ((MarkerClass)((ListBox)tab.FindName("ClassList")).SelectedItem).Name;
            SqlitePools.Release(path);
        });

        Assert.Equal(new[] { "Alpha 2 on: GENE0000,GENE0001,GENE0002 / GENE0003", "Beta on: GENE0004,GENE0005,GENE0006,GENE0007 / " }, stored);
        Assert.Equal(before["Alpha"], after["Alpha 2"]);
        Assert.Equal(before["Beta"], after["Beta"]);
        Assert.DoesNotContain(MarkerClassificationService.Ambiguous, after.Keys);
        Assert.Equal("Alpha 2", selected);
    }

    [Theory]
    [InlineData(true)]    // Alpha renamed to the name of Beta
    [InlineData(false)]   // + Add, with the name of Beta
    public async Task NoClassIsWrittenOverByAnother(bool renamed)
    {
        await Sta.RunAsync(async () =>
        {
            var (tab, path) = await OpenAsync();
            var before = await StoredAsync(path);
            if (renamed) Select(tab, "Alpha");
            else await CallAsync(tab, "AddClass_Click");
            Box(tab, "NameBox").Text = "beta";
            Box(tab, "MarkersBox").Text = "CD3E";
            using var messages = TestMessages.Start();
            await CallAsync(tab, "SaveClass_Click");
            Assert.Contains(messages, m => m.Text.Contains("already a class named \"beta\""));
            Assert.Equal(before, await StoredAsync(path));
            SqlitePools.Release(path);
        });
    }

    [Fact]
    public async Task ANewClassIsStillAdded()
    {
        await Sta.RunAsync(async () =>
        {
            var (tab, path) = await OpenAsync();
            Select(tab, "Alpha");
            await CallAsync(tab, "AddClass_Click");
            Box(tab, "NameBox").Text = "Gamma";
            Box(tab, "MarkersBox").Text = "CD3E, CD4";
            await CallAsync(tab, "SaveClass_Click");
            Assert.Equal(new[] { "Alpha", "Beta", "Gamma" }, (await StoredAsync(path)).Select(c => c.Split(' ')[0]));
            SqlitePools.Release(path);
        });
    }

    [Theory]
    [InlineData("MarkerEnabled_Click")]
    [InlineData("ClassEnabled_Click")]
    [InlineData("SaveClass_Click")]
    [InlineData("DeleteClass_Click")]
    [InlineData("MinMarkersBox")]
    [InlineData("ExprTopPctBox")]
    [InlineData("ExprGatePctBox")]
    public async Task AChangeTheProjectCannotStoreIsToldAndTakenBack(string change)
    {
        await Sta.RunAsync(async () =>
        {
            var (tab, path) = await OpenAsync();
            Select(tab, "Alpha");
            var before = await StoredAsync(path);
            using (var connection = new SqliteConnection($"Data Source={path};Pooling=False"))
            {
                connection.Open();
                using var command = connection.CreateCommand();
                foreach (string table in new[] { "marker_classes", "marker_class_genes", "project_settings" })
                    foreach (string what in new[] { "INSERT", "UPDATE", "DELETE" })
                    {
                        command.CommandText = $"CREATE TRIGGER block_{table}_{what} BEFORE {what} ON {table} BEGIN SELECT RAISE(ABORT, 'the project is locked'); END;";
                        command.ExecuteNonQuery();
                    }
            }

            using var messages = TestMessages.Start();
            var list = (ListBox)tab.FindName("ClassList");
            switch (change)
            {
                case "MarkerEnabled_Click":
                    await CallAsync(tab, change, new CheckBox { DataContext = ((ItemsControl)tab.FindName("MarkerToggles")).Items[0], IsChecked = false });
                    break;
                case "ClassEnabled_Click":
                    var alpha = (MarkerClass)list.SelectedItem;
                    alpha.Enabled = false;   // the box's own binding
                    await CallAsync(tab, change, new CheckBox { DataContext = alpha, IsChecked = false });
                    break;
                case "SaveClass_Click":
                    Box(tab, "MarkersBox").Text = "CD3E";
                    await CallAsync(tab, change);
                    break;
                case "DeleteClass_Click":
                    await CallAsync(tab, change);
                    break;
                default:
                    var box = (Xceed.Wpf.Toolkit.IntegerUpDown)tab.FindName(change);
                    int? stored = box.Value;
                    box.Value = 33;
                    await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                    Assert.Equal(stored, box.Value);
                    break;
            }

            var told = messages.Where(m => m.IsProblem).ToList();
            Assert.Single(told);
            Assert.Contains("the project is locked", told[0].Text);
            Assert.Equal(before, await StoredAsync(path));
            Assert.Equal(before.Count, list.Items.Count);
            Assert.All(list.Items.OfType<MarkerClass>(), c => Assert.True(c.Enabled && c.DisabledGenes.Count == 0, c.Caption));
            SqlitePools.Release(path);
        });
    }

    [Fact]
    public void AClipboardHeldByAnotherProgramIsToldAndNothingElse()
    {
        var clipboard = typeof(App).Assembly.GetType("SCPBrowser.Services.AppClipboard")!;
        var write = (AsyncLocal<Action<string>?>)clipboard.GetField("WriteForTest", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        var copied = new List<string>();
        using var messages = TestMessages.Start();
        Sta.Run(() =>
        {
            var grid = new SelectedPointsGridControl();
            grid.UpdateGrid([new SelectedPointData { RunName = "run1" }]);
            void Copy() => typeof(SelectedPointsGridControl).GetMethod("CopyToClipboard_Click", Private)!.Invoke(grid, [grid, new RoutedEventArgs()]);
            try
            {
                write.Value = copied.Add;
                Copy();
                write.Value = _ => throw new COMException("OpenClipboard failed", unchecked((int)0x800401D0));
                Copy();
            }
            finally { write.Value = null; }
        });

        Assert.Contains("run1", Assert.Single(copied));
        Assert.Contains("Another program may be holding it", Assert.Single(messages).Text);
    }
}
