using System.Reflection;
using Microsoft.Data.Sqlite;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Classification;

/// <summary>
/// A classification pass is bound, before it starts, to the classifier, the reference and the method it was asked
/// with: a pass overtaken by another project, method or reference stores nothing and hands nothing on as current; and
/// a pass over many runs holds only one block of per-run abundances at a time.
/// </summary>
public class ClassificationPassTests
{
    private static async Task<(ProteomicsData data, string path)> ProjectAsync(string method, int seed)
    {
        var data = TestProjects.ClassData(classes: 3, cellsPerClass: 20, genes: 300, seed: seed);
        string path = await TestProjects.CreateWithReferenceAsync(
            TestProjects.Reference(Enumerable.Range(0, 300).Select(TestProjects.Gene).ToList(), ["C0", "C1", "C2"]));
        await TestProjects.AddRunsAsync(path, data.RawFileNames, method);
        return (data, path);
    }

    /// <summary>
    /// Holds the pass that reports to it at its first "Classifying run" message until released. Only that one report
    /// waits: the pass cannot finish while one of its runs is held, and the other runs return at once, so the test holds
    /// one pool thread, not one per core.
    /// </summary>
    private sealed class HoldingReporter : IProgressReporter
    {
        public readonly ManualResetEventSlim Started = new(false);
        public readonly ManualResetEventSlim Release = new(false);
        private int _held;
        public void ReportMessage(string message) { }
        public void ReportProgress(string progress)
        {
            if (!progress.StartsWith("Classifying run", StringComparison.Ordinal)) return;
            if (Interlocked.Exchange(ref _held, 1) != 0) return;
            Started.Set();
            Release.Wait(TimeSpan.FromMinutes(5));
        }
    }

    [Fact]
    public async Task APassOvertakenByAnotherProjectAndMethodStoresNothing()
    {
        var (dataA, pathA) = await ProjectAsync("Standard", seed: 11);
        var (dataB, pathB) = await ProjectAsync("Quantitative", seed: 12);

        bool passACancelled = false;
        await Task.Run(async () =>      // no synchronization context: progress reaches the reporter on the worker
        {
            var manager = new CellTypeClassificationManager();
            await manager.LoadDatabaseAsync(pathA);
            var hold = new HoldingReporter();
            var passA = manager.GetOrComputePredictionsAsync(dataA, pathA, importId: 1, hold, forceRecompute: true);
            // Until pass A reports its first run. A pass that ended first (faulted, or done without a report) says so at
            // once; five minutes is a ceiling for a heavily loaded run, not a wait the test normally makes.
            var waited = System.Diagnostics.Stopwatch.StartNew();
            while (!hold.Started.Wait(TimeSpan.FromMilliseconds(100)))
            {
                if (passA.IsCompleted || waited.Elapsed > TimeSpan.FromMinutes(5))
                    Assert.Fail("the pass for A never started" + (passA.IsFaulted
                        ? ": " + passA.Exception!.GetBaseException()
                        : $" (status {passA.Status} after {waited.Elapsed.TotalSeconds:F0} s)"));
            }

            // While A is being scored, project B opens with the other method and is classified.
            await manager.LoadDatabaseAsync(pathB);
            var b = await manager.GetOrComputePredictionsAsync(dataB, pathB, importId: 1, forceRecompute: true);
            Assert.Equal(60, b.Count);
            hold.Release.Set();

            try { await passA; }
            catch (OperationCanceledException) { passACancelled = true; }
            Assert.Equal("Quantitative", manager.ClassificationMethod);
            Assert.Same(b, await manager.GetOrComputePredictionsAsync(dataB, pathB, importId: 1));   // B's results stay current
        });

        SqlitePools.Release(pathA, pathB);
        Assert.NotEqual("Quantitative", await new CellTypeClassificationService(pathA).GetStoredScorerMethodAsync());
        Assert.Equal("Quantitative", await new CellTypeClassificationService(pathB).GetStoredScorerMethodAsync());
        Assert.True(passACancelled, "the overtaken pass ended as if it were current");
    }

    /// <summary>Scores every class equally and keeps only weak references to the abundances it is given.</summary>
    private sealed class ProbeClassifier(int blockSize) : IClassifier
    {
        private readonly List<WeakReference> _firstBlock = new();
        private int _calls;
        public bool? FirstBlockAliveDuringLaterBlock { get; private set; }
        public int AliveCount { get; private set; }

        public string MethodName => "Standard";
        public IReadOnlyDictionary<string, HashSet<string>> MarkerSets => null!;

        public CellTypePredictionResult PredictCellType(Dictionary<string, double> abundances,
            Dictionary<string, HashSet<string>> keyMarkers, HashSet<string> excludedCellTypes, Dictionary<string, double> priorWeights)
        {
            int call = Interlocked.Increment(ref _calls);
            if (call <= blockSize)
            {
                lock (_firstBlock) _firstBlock.Add(new WeakReference(abundances));
            }
            else if (FirstBlockAliveDuringLaterBlock == null)
            {
                lock (_firstBlock)
                {
                    if (FirstBlockAliveDuringLaterBlock == null)
                    {
                        GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
                        AliveCount = _firstBlock.Count(w => w.IsAlive);
                        FirstBlockAliveDuringLaterBlock = AliveCount > 0;
                    }
                }
            }
            var score = new CellTypeScore { CompositeScore = 1.0 };
            return new CellTypePredictionResult { TopCellType = "C0", TopScore = score, Confidence = 1.0, Scores = { ["C0"] = score } };
        }
    }

    [Fact]
    public async Task OnlyOneBlockOfRunAbundancesIsHeldAtATime()
    {
        var data = TestProjects.ClassData(classes: 3, cellsPerClass: 200, genes: 120, seed: 13);   // 600 runs: three blocks
        string path = await TestProjects.CreateWithReferenceAsync(
            TestProjects.Reference(Enumerable.Range(0, 120).Select(TestProjects.Gene).ToList(), ["C0", "C1", "C2"]));
        var manager = new CellTypeClassificationManager();
        await manager.LoadDatabaseAsync(path);
        var probe = new ProbeClassifier(blockSize: 256);
        typeof(CellTypeClassificationManager).GetField("_classifier", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(manager, probe);

        var predictions = manager.PredictCellTypesForAllRuns(data);

        Assert.Equal(600, predictions.Count);
        Assert.False(probe.FirstBlockAliveDuringLaterBlock, $"{probe.AliveCount} of 256 of the first block's abundances were still held while a later block was scored");
    }
}
