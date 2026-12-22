using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using BioTessera.GO;
using Microsoft.Data.Sqlite;
using SCPBrowser.Controls;
using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.Load;

namespace SCPBrowser.Tests.State;

/// <summary>
/// The welcome screen can be scrolled where it does not fit, and the full-window panel asked for last is in front of the
/// others. Hidden window.
/// </summary>
[Collection(TimingLogCollection.Name)] // serial with the other tests that create the main window
public sealed class WindowPanelsTests : IDisposable
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private readonly string _folder = TestData.NewScratchFolder("windowpanels");
    private readonly string? _goDatabaseBefore = Environment.GetEnvironmentVariable("BIOTESSERA_GO_DB");

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("BIOTESSERA_GO_DB", _goDatabaseBefore);
        SqlitePools.ReleaseFolder(_folder);
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static object? Call(MainWindow window, string method, params object?[] arguments) =>
        typeof(MainWindow).GetMethod(method, Private)!.Invoke(window, arguments);

    private static T Part<T>(FrameworkElement owner, string name) where T : class => ProjectWindow.Field<T>(owner, name);

    private async Task WithProjectAsync(Func<MainWindow, string, Task> act)
    {
        string project = await LoadProject.CreateTwoPlateProjectAsync(_folder);
        await Sta.RunAsync(async () =>
        {
            MainWindow window = ProjectWindow.Create();
            try
            {
                await LoadProject.OpenAsync(window, project);
                await Part<PeptideTicControl>(window, "PeptideTicTab").WhenChartIdleAsync();
                await act(window, project);
            }
            finally
            {
                window.Close();
            }
        });
        SqlitePools.Release(project);
    }

    [Fact]
    public async Task ThePanelAskedForIsInFrontAndSettingsGoWithTheProject()
    {
        bool settingsInFront = false, exportInFront = false, settingsAfterClose = true;
        await WithProjectAsync(async (window, _) =>
        {
            var settings = Part<SettingsControl>(window, "SettingsDialog");
            var export = Part<ExportPLPControl>(window, "ExportPLPControl");
            await ProjectWindow.RunActionAsync(window, new ScriptAction { Do = "openExportPanel" });
            Call(window, "Settings_Click", window, new RoutedEventArgs());
            settingsInFront = Panel.GetZIndex(settings) > Panel.GetZIndex(export) && settings.Visibility == Visibility.Visible;
            await ProjectWindow.RunActionAsync(window, new ScriptAction { Do = "openExportPanel" });
            exportInFront = Panel.GetZIndex(export) > Panel.GetZIndex(settings);
            Call(window, "CloseProject");
            settingsAfterClose = settings.Visibility == Visibility.Visible;
        });

        Assert.True(settingsInFront, "Settings opened behind the export panel");
        Assert.True(exportInFront, "the export panel opened behind Settings");
        Assert.False(settingsAfterClose, "the settings stayed over the welcome screen");
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        for (int i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(root, i);
            yield return child;
            foreach (var deeper in Descendants(child))
                yield return deeper;
        }
    }

    private static string LogoFile()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder != null; folder = folder.Parent)
            if (File.Exists(System.IO.Path.Combine(folder.FullName, "SCPBrowser", "images", "logo.png")))
                return System.IO.Path.Combine(folder.FullName, "SCPBrowser", "images", "logo.png");
        throw new FileNotFoundException("logo.png");
    }

    /// <summary>A GO database another program holds is there: the notice gives that reason and asks for no setup.</summary>
    [Fact]
    public async Task ABusyGoDatabaseIsSaidToBeBusyNotMissing()
    {
        string database = System.IO.Path.Combine(_folder, "go.db");
        using (var go = new GoDatabase(database))
        {
            go.InsertGoTerm(8150, "biological_process", 0, false);
            go.InsertSpecies(9606, "Homo sapiens");
        }
        Environment.SetEnvironmentVariable("BIOTESSERA_GO_DB", database);
        var (noticeBefore, title, message, tip) = await Sta.RunAsync(() =>
        {
            MainWindow window = ProjectWindow.Create();
            bool before = Part<Border>(window, "GoStatusPanel").Visibility == Visibility.Visible;
            using var other = new SqliteConnection($"Data Source={database};Pooling=False");
            other.Open();
            using var hold = other.CreateCommand();
            hold.CommandText = "BEGIN EXCLUSIVE";
            hold.ExecuteNonQuery();
            Call(window, "CheckGoStatus");
            var seen = (before, Part<TextBlock>(window, "GoStatusTitle").Text, Part<TextBlock>(window, "GoStatusMessage").Text,
                Part<TabItem>(window, "BioTesseraTabItem").ToolTip as string);
            window.Close();
            return Task.FromResult(seen);
        });

        Assert.False(noticeBefore);
        Assert.Equal("The Gene Ontology database could not be opened", title);
        Assert.StartsWith("Another program is using the GO database.", message);
        Assert.Equal($"{title}. {message}", tip);
    }

    /// <summary>The welcome screen at the window's smallest size, with the notice on the GO database: all of it can be reached.</summary>
    [Fact]
    public async Task TheWelcomeScreenCanBeScrolledWhenItDoesNotFit()
    {
        Environment.SetEnvironmentVariable("BIOTESSERA_GO_DB", System.IO.Path.Combine(_folder, "no-such.db"));
        var (visible, scrolls, bottom) = await Sta.RunAsync(async () =>
        {
            MainWindow window = ProjectWindow.Create();
            var root = Renders.TakeContent(window);
            await Renders.SaveAsync(root, "welcome-large", 1300, 1000);
            // The logo is a file beside the program, which a test's process does not look for: it is given here.
            var logo = Descendants(Part<Border>(window, "WelcomeScreen")).OfType<Image>().First(i => i.Source?.ToString().EndsWith("logo.png") != false);
            logo.Source = new System.Windows.Media.Imaging.BitmapImage(new Uri(LogoFile()));
            await Renders.SaveAsync(root, "welcome-large", 1300, 1000);
            await Renders.SaveAsync(root, "welcome-smallest", window.MinWidth - 16, window.MinHeight - 39);
            var button = Part<OrionButton>(window, "WelcomeOrionButton");
            DependencyObject? at = button;
            while (at is not null and not ScrollViewer)
                at = System.Windows.Media.VisualTreeHelper.GetParent(at);
            var scroll = at as ScrollViewer;
            bool notice = Part<Border>(window, "GoStatusPanel").Visibility == Visibility.Visible;
            double end = button.TransformToAncestor(root).Transform(new Point(0, button.ActualHeight)).Y;
            window.Close();
            return (notice, scroll?.ScrollableHeight ?? -1, end - (root.RenderSize.Height));
        });

        Assert.True(visible);
        Assert.True(scrolls >= 0 && (scrolls > 0 || bottom <= 0), $"the last button ends {bottom:0} px below the window and nothing scrolls");
    }
}
