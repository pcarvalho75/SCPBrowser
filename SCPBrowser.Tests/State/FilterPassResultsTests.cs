using System.Security.Cryptography;
using System.Text;
using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Classification;
using SCPBrowser.Tests.Infrastructure;
using Xunit.Abstractions;

namespace SCPBrowser.Tests.State;

/// <summary>
/// What a filter pass gives, pinned to the values the pass gave before it moved to a background task: every stage's
/// runs and values, the runs each cutoff left out, and the highly variable proteins.
/// </summary>
[Collection(RunsAloneCollection.Name)] // one test measures whether the window's thread stays free
public sealed class FilterPassResultsTests(ITestOutputHelper output) : IDisposable
{
    private readonly string _folder = TestData.NewScratchFolder("filterpass");

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static string Hash(IEnumerable<string> items) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n", items))))[..12];

    /// <summary>What a stage's copy holds beyond its runs and values: its totals, gene map, contaminant ids and flag.</summary>
    private static string Totals(ProteomicsData d) =>
        $"[{d.TotalRawFiles} {d.TotalProteinGroups} {d.TotalPeptides} genes={d.ProteinToGeneMap.Count} cont={d.ContaminantIds.Count} gene={d.IsGeneMatrix}]";

    /// <summary>One line per stage: runs, data fingerprint, totals, and the runs left out.</summary>
    private static string Describe(DataFilterService f) => string.Join(" | ",
        $"plates {ViewState.Fingerprint(f.PlateFilteredData)} {Totals(f.PlateFilteredData)}",
        $"proteins {ViewState.Fingerprint(f.ProteinCutoffFilteredData)} {Totals(f.ProteinCutoffFilteredData)}",
        $"filtered {ViewState.Fingerprint(f.FilteredData)} {Totals(f.FilteredData)} same={ReferenceEquals(f.FilteredData, f.ProteinCutoffFilteredData)}",
        $"contaminantOut {Hash(f.ContaminantRatioExcludedRuns.OrderBy(r => r, StringComparer.Ordinal))}:{f.ContaminantRatioExcludedRuns.Count}",
        $"storedOut {Hash(f.StoredExclusionExcludedRuns.OrderBy(r => r, StringComparer.Ordinal))}:{f.StoredExclusionExcludedRuns.Count}",
        $"hvp {Hash((f.HvpResults ?? new()).Where(h => h.IsHighlyVariable).Select(h => h.ProteinId).OrderBy(p => p, StringComparer.Ordinal))}:{f.HvpResults?.Count(h => h.IsHighlyVariable) ?? -1}");

    /// <summary>
    /// GroundTruth2 (a copy, given contaminant ratios and two contaminant proteins so every stage has work) through four
    /// settings: the defaults; a protein cutoff of 1500 and an upper one of 3000; a contaminant cutoff of 0.3; and a run
    /// the project excludes. Each pass gives exactly the stages it gave before.
    /// </summary>
    [DataFact]
    public async Task EveryStageGivesWhatItGaveBefore()
    {
        string project = ProjectWindow.CopyGroundTruth2(_folder);
        var parquet = new ParquetDataService(project);
        var filter = new DataFilterService { SelectedPlateIds = [1] };
        var data = filter.SubsetRuns(GroundTruth2.Data, GroundTruth2.Data.RawFileNames);
        for (int i = 0; i < data.RawFileNames.Count; i++)
            data.TargetProteinRatioPerFile[data.RawFileNames[i]] = (i % 10) / 10.0;
        foreach (string protein in data.ProteinQuantMatrix.Keys.OrderBy(p => p, StringComparer.Ordinal).Take(2))
            data.ContaminantIds.Add(protein);
        filter.SetOriginalData(data);

        var seen = new List<string>();
        await filter.ApplyFiltersAsync(parquet);
        seen.Add(Describe(filter));

        filter.ProteinCutoff = 1500;
        filter.UpperProteinCutoff = 3000;
        await filter.ApplyFiltersAsync(parquet);
        seen.Add(Describe(filter));

        filter.ContaminantRatioCutoff = 0.3;
        await filter.ApplyFiltersAsync(parquet);
        seen.Add(Describe(filter));

        await new ProjectDatabaseService(project).EnsureExcludedRunsTableExistsAsync();
        Assert.True(await new ProjectDatabaseService(project).ExcludeRunAsync(filter.FilteredData.RawFileNames[0], "test"));
        await filter.LoadStoredExclusionsAsync(new ProjectDatabaseService(project));
        await filter.ApplyFiltersAsync(parquet);
        seen.Add(Describe(filter));

        foreach (string line in seen)
            output.WriteLine(line);
        Assert.Equal(Expected, seen);
    }

    /// <summary>
    /// Runs <paramref name="work"/> on a window thread of its own (an STA thread with its own dispatcher), so what it
    /// measures of that thread is not what the other tests of the process do on the thread they share (see <see cref="Sta"/>).
    /// </summary>
    private static Task OnOwnWindowThreadAsync(Func<Task> work)
    {
        var done = new TaskCompletionSource();
        var thread = new Thread(() =>
        {
            var dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext(dispatcher));
            dispatcher.InvokeAsync(async () =>
            {
                try { await work(); done.SetResult(); }
                catch (Exception ex) { done.SetException(ex); }
                finally { dispatcher.BeginInvokeShutdown(System.Windows.Threading.DispatcherPriority.Background); }
            });
            System.Windows.Threading.Dispatcher.Run();
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        return done.Task;
    }

    // Ticks of the window thread's timer the stages of the pass below wait for, on their own thread, before they run.
    private const int TicksWhileHeld = 5;

    // Ends a hang only: a wait that is met takes milliseconds.
    private static readonly TimeSpan HangCeiling = TimeSpan.FromMinutes(5);

    /// <summary>
    /// A pass over a large synthetic matrix (1,200 cells by 2,000 proteins) started on a window thread of its own: that
    /// thread keeps running its timer while the pass runs, and the pass's results appear all at once when it ends (while
    /// it runs, the previous, empty state is what a view reads). Meanwhile the window thread the other tests share is held
    /// from before the stages until the pass has ended, as another test opening a project on it would: the pass must not
    /// need it. The order is set by gates, not by times: the stages start only once the shared thread is held, and then
    /// wait on their own thread until the window thread's timer has ticked, which it can only do while the pass leaves
    /// that thread free.
    /// </summary>
    [Fact]
    public async Task APassLeavesTheWindowThreadFreeAndReplacesItsResultsAtOnce()
    {
        var data = SCPBrowser.Tests.Plot.SyntheticProject.Create(1200, 2000, seed: 41);
        var filter = new DataFilterService { SelectedPlateIds = [1] };
        filter.SetOriginalData(data);
        var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        typeof(DataFilterService).GetField("_rawFileToPlateId", flags)!.SetValue(filter, data.RawFileNames.ToDictionary(r => r, _ => 1));
        typeof(DataFilterService).GetField("_plateMappingLoaded", flags)!.SetValue(filter, true);

        TimeSpan passTime = default, longestGap = default;
        bool sawHalfResult = false, sharedHeldThroughThePass = false;
        int ticks = 0, ticksAtStages = -1;
        bool stagesTicked = false;
        using var holding = new ManualResetEventSlim();
        using var passEnded = new ManualResetEventSlim();
        using var ticked = new ManualResetEventSlim();
        Task? blocker = null;
        // The pass's stages start only once the shared window thread is held; then they wait, on their own thread, for
        // the window thread's timer to tick while they are held.
        typeof(DataFilterService).GetField("_beforeStagesForTest", flags)!.SetValue(filter, new Action(() =>
        {
            holding.Wait(HangCeiling);
            Volatile.Write(ref ticksAtStages, Volatile.Read(ref ticks));
            stagesTicked = ticked.Wait(HangCeiling);
        }));
        await OnOwnWindowThreadAsync(async () =>
        {
            blocker = Task.Run(() => Sta.Run(() =>
            {
                holding.Set();
                sharedHeldThroughThePass = passEnded.Wait(HangCeiling);
            }));

            var clock = System.Diagnostics.Stopwatch.StartNew();
            TimeSpan last = clock.Elapsed;
            var timer = new System.Windows.Threading.DispatcherTimer(System.Windows.Threading.DispatcherPriority.Normal)
            {
                Interval = TimeSpan.FromMilliseconds(15),
            };
            timer.Tick += (_, _) =>
            {
                var now = clock.Elapsed;
                if (now - last > longestGap) longestGap = now - last;
                last = now;
                ticks++;
                int atStages = Volatile.Read(ref ticksAtStages);
                if (atStages >= 0 && ticks - atStages >= TicksWhileHeld)
                    ticked.Set();
                // While the pass runs, a view sees the state before it: no stage half replaced.
                if (filter.FilteredData != null || filter.ProteinCutoffFilteredData != null || filter.PlateFilteredData != null)
                    sawHalfResult |= filter.FilteredData == null || filter.HvpResults == null;
            };
            timer.Start();
            var started = clock.Elapsed;
            last = started;
            await filter.ApplyFiltersAsync(null);
            passTime = clock.Elapsed - started;
            passEnded.Set();
            timer.Stop();
            if (clock.Elapsed - last > longestGap) longestGap = clock.Elapsed - last;   // the stretch after the last tick
        });
        await blocker!;

        output.WriteLine($"pass {passTime.TotalMilliseconds:F0} ms, longest gap {longestGap.TotalMilliseconds:F0} ms, {ticks} ticks");
        Assert.True(sharedHeldThroughThePass, "the shared window thread was not held until the pass ended, so the test proves nothing about it");
        Assert.True(stagesTicked, $"the window's thread did not tick {TicksWhileHeld} times while the pass's stages were held");
        Assert.False(sawHalfResult, "a view could read one stage of the pass before the others");
        Assert.Equal(1200, filter.FilteredData.RawFileNames.Count);
        Assert.NotNull(filter.HvpResults);
    }

    /// <summary>
    /// Time and allocation of filter passes over a large synthetic matrix (2,000 cells by 4,000 proteins, two plates of
    /// which one is ticked, a protein cutoff that keeps half the cells), for the record before and after a change to
    /// how a pass copies its data. Opt-in: it allocates gigabytes.
    /// </summary>
    [BenchmarkFact]
    [Trait(TestCategory.Name, TestCategory.Slow)]
    public async Task LargePassTimeAndAllocation()
    {
        var data = SCPBrowser.Tests.Plot.SyntheticProject.Create(2000, 4000, seed: 71);
        for (int i = 0; i < data.RawFileNames.Count; i++)
            data.ProteinCountPerFile[data.RawFileNames[i]] = 500 + i;
        var filter = new DataFilterService { SelectedPlateIds = [1], ProteinCutoff = 1500 };
        filter.SetOriginalData(data);
        var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        typeof(DataFilterService).GetField("_rawFileToPlateId", flags)!.SetValue(filter,
            data.RawFileNames.Select((r, i) => (r, i)).ToDictionary(x => x.r, x => x.i % 4 == 3 ? 2 : 1));
        typeof(DataFilterService).GetField("_plateMappingLoaded", flags)!.SetValue(filter, true);

        await filter.ApplyFiltersAsync(null);   // warm
        var times = new List<double>();
        long allocated = 0;
        for (int pass = 0; pass < 3; pass++)
        {
            GC.Collect();
            long before = GC.GetTotalAllocatedBytes(precise: true);
            var clock = System.Diagnostics.Stopwatch.StartNew();
            await filter.ApplyFiltersAsync(null);
            times.Add(clock.Elapsed.TotalMilliseconds);
            allocated = GC.GetTotalAllocatedBytes(precise: true) - before;
        }
        output.WriteLine($"filter pass: {string.Join(", ", times.Select(t => t.ToString("F0")))} ms; allocated {allocated / 1048576.0:F0} MB per pass; " +
                         $"runs {filter.PlateFilteredData.RawFileNames.Count} -> {filter.ProteinCutoffFilteredData.RawFileNames.Count} -> {filter.FilteredData.RawFileNames.Count}");
        Assert.Equal(filter.ProteinCutoffFilteredData.RawFileNames.Count, filter.FilteredData.RawFileNames.Count);
    }

    private static readonly string[] Expected =
    [
        "plates runs=113 proteins=3008 values=209834 #01bf0c267f360494 [113 3008 0 genes=3008 cont=2 gene=True] | proteins runs=113 proteins=3006 values=209725 #c989c7ec0659e5c3 [113 3006 0 genes=3008 cont=2 gene=True] | filtered runs=113 proteins=3006 values=209725 #c989c7ec0659e5c3 [113 3006 0 genes=3008 cont=2 gene=True] same=True | contaminantOut E3B0C44298FC:0 | storedOut E3B0C44298FC:0 | hvp D44E16AAFD6D:2000",
        "plates runs=113 proteins=3008 values=209834 #01bf0c267f360494 [113 3008 0 genes=3008 cont=2 gene=True] | proteins runs=87 proteins=3006 values=175564 #2e3d974e829183e4 [87 3006 0 genes=3008 cont=2 gene=True] | filtered runs=87 proteins=3006 values=175564 #2e3d974e829183e4 [87 3006 0 genes=3008 cont=2 gene=True] same=True | contaminantOut E3B0C44298FC:0 | storedOut E3B0C44298FC:0 | hvp 59908D37325A:2000",
        "plates runs=113 proteins=3008 values=209834 #01bf0c267f360494 [113 3008 0 genes=3008 cont=2 gene=True] | proteins runs=87 proteins=3006 values=175564 #2e3d974e829183e4 [87 3006 0 genes=3008 cont=2 gene=True] | filtered runs=34 proteins=3003 values=70800 #75b968602e20c932 [34 3003 0 genes=3008 cont=2 gene=True] same=False | contaminantOut 5B75EB60EDB8:53 | storedOut E3B0C44298FC:0 | hvp CB90A87D452B:1947",
        "plates runs=113 proteins=3008 values=209834 #01bf0c267f360494 [113 3008 0 genes=3008 cont=2 gene=True] | proteins runs=87 proteins=3006 values=175564 #2e3d974e829183e4 [87 3006 0 genes=3008 cont=2 gene=True] | filtered runs=33 proteins=3003 values=68918 #61d6866fec91e242 [33 3003 0 genes=3008 cont=2 gene=True] same=False | contaminantOut 5B75EB60EDB8:53 | storedOut C8F8E1A2B9DC:1 | hvp 9D868B0153C4:1924",
    ];
}
