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

    // How long a hook or a wait below holds before it gives up: these steps take milliseconds, and the limit only ends a
    // hang, so a saturated machine cannot reach it.
    private static readonly TimeSpan HangLimit = TimeSpan.FromMinutes(5);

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
        var filter = Service(data, () => { started.Set(); proceed.Wait(HangLimit); });
        int published = 0;
        filter.FilteredDataChanged += (_, _) => published++;

        var first = filter.ApplyFiltersAsync(null);
        Assert.True(started.Wait(HangLimit), "the first pass never started its stages");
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
    /// The project is closed at the moment the first plate-map query of a pass has answered (no map was loaded yet): the
    /// pass neither fails nor publishes, and the service stays as the close left it.
    /// </summary>
    [DataFact]
    public async Task ACloseDuringTheFirstPlateQueryPublishesNothing()
    {
        string project = ProjectWindow.CopyGroundTruth2(_folder);
        var filter = new DataFilterService { SelectedPlateIds = [1] };
        filter.SetOriginalData(SCPBrowser.Tests.Classification.GroundTruth2.Data);
        typeof(DataFilterService).GetField("_afterPlateQueryForTest", Private)!.SetValue(filter, new Action(filter.Clear));
        int published = 0;
        filter.FilteredDataChanged += (_, _) => published++;

        await filter.ApplyFiltersAsync(new ParquetDataService(project));

        Assert.Equal(0, published);
        Assert.Null(filter.OriginalData);
        Assert.Null(filter.FilteredData);
        Assert.Null(filter.RawFileToPlateId);
    }

    /// <summary>
    /// The lower and the upper protein cutoff both start a pass. The lower pass is held in its stages until the upper
    /// cutoff has joined the wait screen, then released; while the upper pass is still held, the screen must be up (the
    /// lower path must not take it down for both), and it is down after both.
    /// </summary>
    [Fact]
    public async Task TwoCutoffPassesKeepTheWaitScreenUpUntilBothEnd()
    {
        var data = SCPBrowser.Tests.Plot.SyntheticProject.Create(40, 60, seed: 83);
        for (int i = 0; i < data.RawFileNames.Count; i++)
            data.ProteinCountPerFile[data.RawFileNames[i]] = 1000 + 50 * i;
        using var releaseLower = new ManualResetEventSlim();
        using var releaseUpper = new ManualResetEventSlim();
        int passes = 0;
        bool upperJoined = false, upAfterLower = false, downAfterBoth = false;
        AppMessageBox.ClearRecorded();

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
                typeof(DataFilterService).GetField("_beforeStagesForTest", Private)!.SetValue(session.Filters, new Action(() =>
                {
                    int pass = Interlocked.Increment(ref passes);
                    (pass == 1 ? releaseLower : releaseUpper).Wait(HangLimit);
                }));
                typeof(MainWindow).GetField("_session", Private)!.SetValue(window, session);
                typeof(MainWindow).GetField("_hasOpenProject", Private)!.SetValue(window, true);
                var overlay = ProjectWindow.Field<LoadingOverlay>(window, "LoadingOverlay");
                var running = typeof(MainWindow).GetField("_filterPassesRunning", Private)!;
                async Task<bool> UntilAsync(Func<bool> condition)
                {
                    var clock = System.Diagnostics.Stopwatch.StartNew();
                    while (!condition() && clock.Elapsed < HangLimit)
                        await Task.Delay(10);
                    return condition();
                }

                var lower = (Task)typeof(MainWindow).GetMethod("ApplyProteinCutoffAsync", Private)!.Invoke(window, [1500])!;
                await UntilAsync(() => Volatile.Read(ref passes) == 1);   // the lower pass is held in its stages
                var upper = (Task)typeof(MainWindow).GetMethod("ApplyMaxProteinCutoffAsync", Private)!.Invoke(window, [2500])!;
                upperJoined = await UntilAsync(() => (int)running.GetValue(window)! == 2);
                releaseLower.Set();
                await lower;
                upAfterLower = overlay.Visibility == Visibility.Visible && !upper.IsCompleted;
                releaseUpper.Set();
                await upper;
                downAfterBoth = overlay.Visibility != Visibility.Visible;
            }
            finally
            {
                releaseLower.Set();
                releaseUpper.Set();
                window.Close();
            }
        });

        Assert.True(upperJoined, "the upper cutoff never joined the wait screen while the lower pass ran");
        Assert.Equal(2, passes);
        Assert.True(upAfterLower, "the wait screen came down while the upper cutoff's pass still ran");
        Assert.True(downAfterBoth, "the wait screen stayed up after both passes");
        Assert.Empty(AppMessageBox.RecordedMessages.Where(m => m.IsProblem));
    }
}
