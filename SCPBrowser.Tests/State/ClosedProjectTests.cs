using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using ScottPlot.Plottables;
using ScottPlot.WPF;
using SCPBrowser.Controls;
using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.Load;

namespace SCPBrowser.Tests.State;

/// <summary>
/// A new plate and a saved plate colour reach every view, a closed project leaves nothing running or on screen, and work it
/// overtook changes nothing of the next one. Hidden window.
/// </summary>
[Collection(TimingLogCollection.Name)] // serial with the other tests that create the main window
public sealed class ClosedProjectTests : IDisposable
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private readonly string _folder = TestData.NewScratchFolder("closedproject");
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

    private static void Set(MainWindow window, string field, object value) => typeof(MainWindow).GetField(field, Private)!.SetValue(window, value);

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
    public async Task ApplyingContaminantsKeepsWhatIsTickedInTheExplorer()
    {
        List<string> before = [], after = [];
        await WithProjectAsync(async (window, _) =>
        {
            var explorer = Part<PeptideTicControl>(window, "PeptideTicTab");
            await ProjectWindow.RunActionAsync(window, new ScriptAction { Do = "setColour", Mode = "Plate" });
            var ticked = Part<HashSet<string>>(explorer, "_checkedPlates");
            ticked.Remove(LoadProject.SecondPlate);
            Part<HashSet<string>>(explorer, "_untickedPlates").Add(LoadProject.SecondPlate);
            before = ticked.Order(StringComparer.Ordinal).ToList();
            await (Task)Call(window, "RecomputeContaminantRatiosAsync")!;
            await explorer.WhenChartIdleAsync();
            after = Part<HashSet<string>>(explorer, "_checkedPlates").Order(StringComparer.Ordinal).ToList();
        });

        Assert.Equal(["Plate 1"], before);
        Assert.Equal(before, after);
    }

    [Fact]
    public async Task ANewPlateIsKnownByNameInTheCohortAtOnce()
    {
        AnalysisCohort? cohort = null;
        int mapped = 0;
        await WithProjectAsync(async (window, _) =>
        {
            await (Task)Call(window, "RegisterPlateAsync", new PlateInfo { PlateName = "ControlPlate" }, null, 0)!;
            cohort = (AnalysisCohort)Call(window, "DescribeAnalysisCohort")!;
            mapped = LoadProject.Filters(window).RawFileToPlateId.Count;
        });

        Assert.Equal(["ControlPlate", "Plate 1", LoadProject.SecondPlate], cohort!.PlatesTicked.Order(StringComparer.Ordinal));
        Assert.Equal(3, cohort.PlateCount);
        Assert.Equal(LoadProject.Runs, mapped);
    }

    [Fact]
    public async Task ASavedPlateColourIsOnTheProteinGroupsChartWhenTheProjectOpens()
    {
        string project = await LoadProject.CreateTwoPlateProjectAsync(_folder);
        await new ProjectDatabaseService(project).SetSettingAsync("PlateColors", "Plate%201=123456");
        SqlitePools.Release(project);
        List<string> bars = [];
        string inBar = "";
        await Sta.RunAsync(async () =>
        {
            MainWindow window = ProjectWindow.Create();
            try
            {
                await LoadProject.OpenAsync(window, project);
                await Part<PeptideTicControl>(window, "PeptideTicTab").WhenChartIdleAsync();
                inBar = Part<PlateFilterControl>(window, "PlateFilterControl").GetPlateColorMap()["Plate 1"].ToString();
                var histogram = Part<ProteinHistogramControl>(Part<MainControl>(window, "MainControlTab"), "ProteinHistogram");
                bars = Part<WpfPlot>(histogram, "ProteinChart").Plot.GetPlottables().OfType<BarPlot>()
                    .SelectMany(p => p.Bars).Select(b => b.FillColor.ToHex()).Distinct().ToList();
            }
            finally
            {
                window.Close();
            }
        });

        Assert.Equal("#FF123456", inBar);
        Assert.Contains(bars, colour => colour.Contains("123456", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task AClosedProjectLeavesNothingWaitingAndNoMenuOfItsOwn()
    {
        bool fastaAfterClose = true, timerAfterClose = true, waitAfterClose = true;
        await WithProjectAsync((window, _) =>
        {
            // A cutoff change still waits and work of the project holds the wait screen up as it is closed.
            var timer = Part<DispatcherTimer>(window, "_proteinCutoffDebounceTimer");
            timer.Start();
            var wait = Part<LoadingOverlay>(window, "LoadingOverlay");
            wait.Show();
            Call(window, "CloseProject");
            timerAfterClose = timer.IsEnabled;
            waitAfterClose = wait.Visibility == Visibility.Visible;
            fastaAfterClose = Part<MenuItem>(window, "ImportFastaMenuItem").IsEnabled;
            return Task.CompletedTask;
        });

        Assert.False(timerAfterClose, "a cutoff change of the closed project was still waiting");
        Assert.False(waitAfterClose, "the wait screen stayed over the welcome screen");
        Assert.False(fastaAfterClose, "a FASTA file could be imported into no project");
    }

    [Fact]
    public async Task AFilterPassThatEndsWhileAnotherProjectOpensLeavesTheWaitScreenUp()
    {
        bool whileOpening = false, otherwise = true;
        await WithProjectAsync(async (window, _) =>
        {
            var wait = Part<LoadingOverlay>(window, "LoadingOverlay");
            Task Pass(Func<Task> work) => (Task)Call(window, "WithFilterWaitScreenAsync", "t", "p", work)!;
            await Pass(() => { Set(window, "_projectLoadInProgress", true); return Task.CompletedTask; });
            whileOpening = wait.Visibility == Visibility.Visible;
            Set(window, "_projectLoadInProgress", false);
            wait.Hide();
            await Pass(() => Task.CompletedTask);
            otherwise = wait.Visibility == Visibility.Visible;
        });

        Assert.True(whileOpening, "the wait screen of the project being opened was taken down");
        Assert.False(otherwise);
    }

    [Fact]
    public async Task AnExclusionThatWaitedWhileTheProjectWasClosedIsNotWritten()
    {
        bool written = false;
        await WithProjectAsync(async (window, _) =>
        {
            var gate = Part<SemaphoreSlim>(window, "_exclusionChange");
            await gate.WaitAsync();
            Task change = (Task)Call(window, "ChangeExclusionsAsync", new Func<DataFilterService, ProjectDatabaseService, Task>((_, _) =>
            {
                written = true;
                return Task.CompletedTask;
            }))!;
            Call(window, "CloseProject");
            gate.Release();
            await change;
        });

        Assert.False(written);
    }

    [Fact]
    public async Task ABioTesseraTabThatIsOffIsNotOpenedByAScript()
    {
        Environment.SetEnvironmentVariable("BIOTESSERA_GO_DB", System.IO.Path.Combine(_folder, "no-such.db"));
        string refused = "";
        bool pictured = true;
        await Sta.RunAsync(async () =>
        {
            MainWindow window = ProjectWindow.Create();
            try
            {
                var pictures = (IEnumerable<(string Name, Func<Task<FrameworkElement?>> Show)>)Call(window, "ScriptPictures")!;
                pictured = await pictures.Single(p => p.Name == "BioTessera").Show() != null;
                Set(window, "_hasOpenProject", true);
                try { await ProjectWindow.RunActionAsync(window, new ScriptAction { Do = "showTab", Tab = "BioTessera" }); }
                catch (ScriptException ex) { refused = ex.Message; }
                Set(window, "_hasOpenProject", false);
            }
            finally
            {
                window.Close();
            }
        });

        Assert.False(pictured, "a script took a picture of a tab that is off");
        Assert.Contains("BioTessera", refused);
    }
}
