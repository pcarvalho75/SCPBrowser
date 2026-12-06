using System.ComponentModel;
using System.Reflection;
using System.Windows;
using SCPBrowser.Controls;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.State;

/// <summary>Every path a user changes the filters by puts up the wait screen for its pass and takes it down after.</summary>
[Collection(TimingLogCollection.Name)] // serial with the other tests that create the main window
public sealed class FilterWaitScreenTests : IDisposable
{
    private const string Run = "20230929_yzc_A549_4.raw.dia";
    private readonly string _folder = TestData.NewScratchFolder("filterwait");

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    /// <summary>
    /// The protein cutoff, the upper cutoff, the plate bar, the contaminant ratio cutoff, the contaminant list and the
    /// histogram's exclusion: each puts the wait screen up at least once (the protein cutoff keeps its own title, the
    /// others show "Applying filters"), and the screen is down again when the window is idle. GroundTruth2 in the real
    /// window, so opt-in; the shared helper is guarded always by the test below.
    /// </summary>
    [BenchmarkFact]
    [Trait(TestCategory.Name, TestCategory.Slow)]
    public async Task SixPathsShowTheWaitScreenForTheirPass()
    {
        string project = ProjectWindow.CopyGroundTruth2(_folder);
        var shown = new Dictionary<string, int>();
        var downAfter = new Dictionary<string, bool>();

        await Sta.RunAsync(async () =>
        {
            MainWindow window = ProjectWindow.Create();
            try
            {
                await ProjectWindow.RunActionAsync(window, new ScriptAction { Do = "open", Project = project });
                await ProjectWindow.RunActionAsync(window, new ScriptAction { Do = "showTab", Tab = "Explorer" });
                await ProjectWindow.RunActionAsync(window, new ScriptAction { Do = "setView", Mode = "PeptideTic" });
                var overlay = ProjectWindow.Field<LoadingOverlay>(window, "LoadingOverlay");
                string path = "";
                DependencyPropertyDescriptor.FromProperty(UIElement.VisibilityProperty, typeof(UIElement)).AddValueChanged(overlay, (_, _) =>
                {
                    if (overlay.Visibility == Visibility.Visible)
                        shown[path] = shown.GetValueOrDefault(path) + 1;
                });

                async Task StepAsync(string name, Func<Task> act)
                {
                    path = name;
                    shown[name] = 0;
                    await act();
                    await ProjectWindow.RunActionAsync(window, new ScriptAction { Do = "wait", Value = 0 });
                    downAfter[name] = overlay.Visibility != Visibility.Visible;
                }

                await StepAsync("protein cutoff", () => ProjectWindow.RunActionAsync(window, new ScriptAction { Do = "setProteinCutoff", Value = 1500 }));
                await StepAsync("upper cutoff", () => ProjectWindow.RunActionAsync(window, new ScriptAction { Do = "setUpperProteinCutoff", Value = 3000 }));
                await StepAsync("plate bar", () => ProjectWindow.RunActionAsync(window, new ScriptAction { Do = "untickPlate", Plate = "diann_result" }));
                await ProjectWindow.RunActionAsync(window, new ScriptAction { Do = "tickPlate", Plate = "diann_result" });
                await StepAsync("contaminant cutoff", () => ProjectWindow.RunActionAsync(window, new ScriptAction { Do = "setContaminantCutoff", Value = 50 }));
                await StepAsync("contaminant list", () => (Task)typeof(MainWindow)
                    .GetMethod("RecomputeContaminantRatiosAsync", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(window, null)!);
                await StepAsync("exclusion", () => ProjectWindow.RunActionAsync(window, new ScriptAction { Do = "excludeRun", Run = Run, From = "histogram" }));
            }
            finally
            {
                window.Close();
            }
        });

        Assert.All(shown, kv => Assert.True(kv.Value >= 1, $"{kv.Key}: no wait screen for its pass"));
        Assert.Equal(6, shown.Count);
        Assert.All(downAfter, kv => Assert.True(kv.Value, $"{kv.Key}: the wait screen stayed up"));
    }

    /// <summary>
    /// The helper every path goes through, on a hidden window over a small synthetic matrix: two passes that overlap put
    /// the wait screen up once and take it down when the second ends; a pass that starts while another step holds the
    /// screen leaves it up.
    /// </summary>
    [Fact]
    public async Task OverlappingPassesShareOneWaitScreenAndLeaveAnotherStepsScreenAlone()
    {
        var data = SCPBrowser.Tests.Plot.SyntheticProject.Create(200, 300, seed: 61);
        var filters = new DataFilterService { SelectedPlateIds = [1] };
        filters.SetOriginalData(data);
        var flags = BindingFlags.Instance | BindingFlags.NonPublic;
        typeof(DataFilterService).GetField("_rawFileToPlateId", flags)!.SetValue(filters, data.RawFileNames.ToDictionary(r => r, _ => 1));
        typeof(DataFilterService).GetField("_plateMappingLoaded", flags)!.SetValue(filters, true);
        int shows = 0;
        bool upBetween = false, downAfter = false, otherScreenStays = false;

        await Sta.RunAsync(async () =>
        {
            MainWindow window = ProjectWindow.Create();
            try
            {
                var overlay = ProjectWindow.Field<LoadingOverlay>(window, "LoadingOverlay");
                DependencyPropertyDescriptor.FromProperty(UIElement.VisibilityProperty, typeof(UIElement)).AddValueChanged(overlay, (_, _) =>
                {
                    if (overlay.Visibility == Visibility.Visible) shows++;
                });
                var helper = typeof(MainWindow).GetMethod("ApplyFiltersWithWaitScreenAsync", flags)!;
                Task Pass(string what) => (Task)helper.Invoke(window, [filters, null, what])!;

                var first = Pass("the first change");
                var second = Pass("the second change");
                await first;
                upBetween = overlay.Visibility == Visibility.Visible || second.IsCompleted;
                await second;
                downAfter = overlay.Visibility != Visibility.Visible;

                overlay.Show();   // another step's screen
                await Pass("a change during that step");
                otherScreenStays = overlay.Visibility == Visibility.Visible;
                overlay.Hide();
            }
            finally
            {
                window.Close();
            }
        });

        Assert.Equal(2, shows);   // once for the two passes, once for the other step
        Assert.True(upBetween, "the screen came down while the second pass still ran");
        Assert.True(downAfter, "the screen stayed up after both passes");
        Assert.True(otherScreenStays, "a pass took down a screen it had not put up");
    }
}
