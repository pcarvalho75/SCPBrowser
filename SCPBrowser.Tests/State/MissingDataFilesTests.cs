using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.Load;

namespace SCPBrowser.Tests.State;

/// <summary>
/// A project whose data files are not on disk is told apart from one without data yet: it names the files, and it never
/// shows the first steps, which would register the same runs a second time. The BioTessera tab holds nothing of a project
/// that is no longer open, nor of data the filters leave out.
/// </summary>
[Collection(TimingLogCollection.Name)] // serial with the other tests that open the main window
public sealed class MissingDataFilesTests : IDisposable
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private readonly string _folder = TestData.NewScratchFolder("missingfiles");

    public void Dispose()
    {
        SqlitePools.ReleaseFolder(_folder);
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    /// <summary>Opens the project, then reloads it; the captions said each time and the status line at the end.</summary>
    private static async Task<(string[] Open, string[] Reload, string Status)> OpenAndReloadAsync(string project)
    {
        string[] open = [], reload = [];
        string status = "";
        await Sta.RunAsync(async () =>
        {
            MainWindow window = ProjectWindow.Create();
            try
            {
                using (var messages = TestMessages.Start())
                {
                    await ProjectWindow.OpenAsync(window, project);
                    open = messages.Select(m => m.Caption).ToArray();
                }
                using (var messages = TestMessages.Start())
                {
                    await window.ReloadProjectDataAsync();
                    reload = messages.Select(m => m.Caption).ToArray();
                }
                status = ProjectWindow.Field<TextBlock>(ProjectWindow.Field<MainControl>(window, "MainControlTab"), "StatusText").Text;
            }
            finally
            {
                window.Close();
            }
        });
        return (open, reload, status);
    }

    [Fact]
    public async Task AProjectWhoseFilesAreMissingIsNotCalledOneWithoutData()
    {
        string project = await LoadProject.CreateTwoPlateProjectAsync(_folder);
        File.Delete(Path.Combine(_folder, "imports", "report.parquet"));

        var (open, reload, status) = await OpenAndReloadAsync(project);

        Assert.Equal(["Data Files Missing"], open);     // followed by "No Data Available", before
        Assert.Equal(["Data Files Missing"], reload);
        Assert.Contains("was not found in its imports folder", status);
    }

    [Fact]
    public async Task AProjectWithoutAnImportStillGetsTheFirstSteps()
    {
        string project = Path.Combine(_folder, "project.db");
        await new ProjectDatabaseService(project).CreateProjectAsync("new", "");
        SqlitePools.Release(project);

        var (open, _, status) = await OpenAndReloadAsync(project);

        Assert.Equal(["No Data Available"], open);
        Assert.Contains("no data yet", status);
    }

    [Fact]
    public async Task TheBioTesseraTabHoldsNoProteinsOfAProjectOrOfDataNoLongerShown()
    {
        string project = await LoadProject.CreateTwoPlateProjectAsync(_folder);
        int shown = -1, afterClose = -1, shownAgain = -1, afterFilters = -1;

        await Sta.RunAsync(async () =>
        {
            MainWindow window = ProjectWindow.Create();
            try
            {
                object tab = ProjectWindow.Field<object>(window, "BioTesseraTab");
                int Proteins()
                {
                    object engine = tab.GetType().GetProperty("Engine")!.GetValue(tab)!;
                    return (int)engine.GetType().GetProperty("ProteinCount")!.GetValue(engine)!;
                }
                Task MapAsync() => (Task)typeof(MainWindow).GetMethod("UpdateBioTesseraTabAsync", Private)!.Invoke(window, [])!;

                await LoadProject.OpenAsync(window, project);
                await ProjectWindow.Field<PeptideTicControl>(window, "PeptideTicTab").WhenChartIdleAsync();
                await MapAsync();
                shown = Proteins();
                StampMap(tab);
                typeof(MainWindow).GetMethod("CloseProject", Private)!.Invoke(window, []);
                afterClose = Proteins();
                AssertMapBlank(tab);

                await LoadProject.OpenAsync(window, project);
                await ProjectWindow.Field<PeptideTicControl>(window, "PeptideTicTab").WhenChartIdleAsync();
                await MapAsync();
                shownAgain = Proteins();
                StampMap(tab);
                var filters = LoadProject.Filters(window);
                filters.ProteinCutoff = 5000;           // no run has as many proteins
                await filters.ApplyFiltersAsync(ProjectWindow.Field<ParquetDataService>(window, "_parquetService"));
                await MapAsync();
                afterFilters = Proteins();
                AssertMapBlank(tab);

                StampMap(tab);
                typeof(MainWindow).GetMethod("ShowNoProjectData", Private)!.Invoke(window, []);
                AssertMapBlank(tab);
            }
            finally
            {
                window.Close();
            }
        });

        Assert.Equal((LoadProject.Genes, 0), (shown, afterClose));
        Assert.Equal((LoadProject.Genes, 0), (shownAgain, afterFilters));
    }

    /// <summary>Puts a tile and the figure legend on the BioTessera viewer, as a map that was already drawn.</summary>
    private static void StampMap(object tab)
    {
        var viewer = (FrameworkElement)tab.GetType().GetProperty("Viewer")!.GetValue(tab)!;
        var canvas = (Canvas)viewer.FindName("canvas")!;
        canvas.Children.Add(new System.Windows.Shapes.Rectangle { Width = 8, Height = 8 });
        ((FrameworkElement)viewer.FindName("figureKey")!).Visibility = Visibility.Visible;
    }

    /// <summary>The drawn tiles and the figure legend are gone, so the previous map cannot stay or be exported.</summary>
    private static void AssertMapBlank(object tab)
    {
        var viewer = (FrameworkElement)tab.GetType().GetProperty("Viewer")!.GetValue(tab)!;
        var canvas = (Canvas)viewer.FindName("canvas")!;
        Assert.Empty(canvas.Children);
        Assert.Equal(Visibility.Collapsed, ((FrameworkElement)viewer.FindName("figureKey")!).Visibility);
    }
}
