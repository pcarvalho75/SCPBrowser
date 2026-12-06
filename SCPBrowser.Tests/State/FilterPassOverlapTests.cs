using System.ComponentModel;
using System.Reflection;
using System.Windows;
using SCPBrowser.Controls;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.State;

/// <summary>
/// A filter pass that overlaps a change: the contaminant list replaced while it runs, the project closed while it runs
/// with another waiting, and two cutoff passes sharing the wait screen.
/// </summary>
[Collection(TimingLogCollection.Name)] // serial with the other tests that create the main window
public sealed class FilterPassOverlapTests : IDisposable
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private readonly string _folder = TestData.NewScratchFolder("filteroverlap");

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    /// <summary>A filter service over synthetic cells on one plate, with an action run when a pass's stages start.</summary>
    private static DataFilterService Service(ProteomicsData data, Action? beforeStages = null)
    {
        var filter = new DataFilterService { SelectedPlateIds = [1] };
        filter.SetOriginalData(data);
        typeof(DataFilterService).GetField("_rawFileToPlateId", Private)!.SetValue(filter, data.RawFileNames.ToDictionary(r => r, _ => 1));
        typeof(DataFilterService).GetField("_plateMappingLoaded", Private)!.SetValue(filter, true);
        typeof(DataFilterService).GetField("_beforeStagesForTest", Private)!.SetValue(filter, beforeStages);
        return filter;
    }

    /// <summary>
    /// The window replaces the contaminant ratios and ids of the loaded data while a pass runs: the pass filters and
    /// publishes by the ones it started with. A run at ratio 0.1 is kept under a 0.3 cutoff and published at 0.1 (not the
    /// new 0.4), and the proteins it removed are the contaminants its data names.
    /// </summary>
    [Fact]
    public async Task AContaminantChangeDuringAPassLeavesThePassOnTheVersionItStartedWith()
    {
        var data = SCPBrowser.Tests.Plot.SyntheticProject.Create(20, 30, seed: 81);
        string run = data.RawFileNames[3];
        data.TargetProteinRatioPerFile[run] = 0.1;
        data.ContaminantIds.Add("P000");
        var filter = Service(data, () =>
        {
            var ratios = new Dictionary<string, double>(data.TargetProteinRatioPerFile) { [run] = 0.4 };
            data.TargetProteinRatioPerFile = ratios;
            data.ContaminantIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "P001" };
        });
        filter.ContaminantRatioCutoff = 0.3;
        filter.ProteinCutoff = 1;   // every synthetic cell passes the protein cutoff

        await filter.ApplyFiltersAsync(null);

        var filtered = filter.FilteredData;
        Assert.Contains(run, filtered.RawFileNames);
        Assert.Equal(0.1, filtered.TargetProteinRatioPerFile[run]);
        Assert.Equal(["P000"], filtered.ContaminantIds);
        Assert.DoesNotContain("P000", filtered.ProteinQuantMatrix.Keys);
        Assert.Contains("P001", filtered.ProteinQuantMatrix.Keys);
    }

    /// <summary>
    /// The project is closed while a pass runs and a second pass waits for it: neither fails, neither publishes, and the
    /// service stays as the close left it.
    /// </summary>
    [Fact]
    public async Task ACloseDuringAPassWithAnotherWaitingPublishesNothing()
    {
        var data = SCPBrowser.Tests.Plot.SyntheticProject.Create(60, 80, seed: 82);
        using var started = new ManualResetEventSlim();
        using var proceed = new ManualResetEventSlim();
        var filter = Service(data, () => { started.Set(); proceed.Wait(TimeSpan.FromSeconds(10)); });
        int published = 0;
        filter.FilteredDataChanged += (_, _) => published++;

        var first = filter.ApplyFiltersAsync(null);
        Assert.True(started.Wait(TimeSpan.FromSeconds(10)), "the first pass never started its stages");
        var second = filter.ApplyFiltersAsync(null);   // waits for the first
        filter.Clear();                                 // what closing the project does
        proceed.Set();
        await first;
        await second;

        Assert.Equal(0, published);
        Assert.Null(filter.OriginalData);
        Assert.Null(filter.FilteredData);
        Assert.Null(filter.ProteinCutoffFilteredData);
    }

    /// <summary>
    /// The lower and the upper protein cutoff both start a pass, the upper while the lower runs: the wait screen stays up
    /// until the upper pass ends, not only the lower, and is down after both.
    /// </summary>
    [Fact]
    public async Task TwoCutoffPassesKeepTheWaitScreenUpUntilBothEnd()
    {
        var data = SCPBrowser.Tests.Plot.SyntheticProject.Create(40, 60, seed: 83);
        for (int i = 0; i < data.RawFileNames.Count; i++)
            data.ProteinCountPerFile[data.RawFileNames[i]] = 1000 + 50 * i;
        using var holdSecond = new ManualResetEventSlim();
        int passes = 0;
        bool upAfterLower = false, downAfterBoth = false;

        await Sta.RunAsync(async () =>
        {
            MainWindow window = ProjectWindow.Create();
            try
            {
                var session = new ProjectSession(Path.Combine(_folder, "project.db"));
                session.Filters.SetOriginalData(data);
                typeof(DataFilterService).GetField("_rawFileToPlateId", Private)!.SetValue(session.Filters, data.RawFileNames.ToDictionary(r => r, _ => 1));
                typeof(DataFilterService).GetField("_plateMappingLoaded", Private)!.SetValue(session.Filters, true);
                session.Filters.SelectedPlateIds = [1];
                typeof(DataFilterService).GetField("_beforeStagesForTest", Private)!.SetValue(session.Filters,
                    new Action(() => { if (Interlocked.Increment(ref passes) == 2) holdSecond.Wait(TimeSpan.FromSeconds(10)); }));
                typeof(MainWindow).GetField("_session", Private)!.SetValue(window, session);
                typeof(MainWindow).GetField("_hasOpenProject", Private)!.SetValue(window, true);
                var overlay = ProjectWindow.Field<LoadingOverlay>(window, "LoadingOverlay");

                var lower = (Task)typeof(MainWindow).GetMethod("ApplyProteinCutoffAsync", Private)!.Invoke(window, [1500])!;
                // The upper cutoff's pass starts once the lower one's is running, so it is the second and is held.
                var waited = System.Diagnostics.Stopwatch.StartNew();
                while (Volatile.Read(ref passes) == 0 && waited.Elapsed < TimeSpan.FromSeconds(10))
                    await Task.Delay(10);
                var upper = (Task)typeof(MainWindow).GetMethod("ApplyMaxProteinCutoffAsync", Private)!.Invoke(window, [2500])!;
                await lower;
                upAfterLower = overlay.Visibility == Visibility.Visible;
                holdSecond.Set();
                await upper;
                downAfterBoth = overlay.Visibility != Visibility.Visible;
            }
            finally
            {
                holdSecond.Set();
                window.Close();
            }
        });

        Assert.Equal(2, passes);
        Assert.True(upAfterLower, "the wait screen came down while the upper cutoff's pass still ran");
        Assert.True(downAfterBoth, "the wait screen stayed up after both passes");
    }
}
