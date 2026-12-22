using System.Windows.Threading;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Classification;

/// <summary>
/// Classification runs on a background task, in parallel over runs: the UI thread stays free (the wait screen keeps
/// moving), progress messages still arrive on the UI thread, and the results equal those of one run at a time.
/// These tests run alone: another test busy on the shared STA thread would hold up the check of whether it is free.
/// </summary>
[Collection(RunsAloneCollection.Name)]
public class BackgroundClassificationTests
{
    [DataFact]
    public async Task ParallelResultsEqualOneRunAtATimeOnGroundTruth2()
    {
        var data = GroundTruth2.Data;
        var labels = data.BiologicalConditionPerFile.Where(kv => GroundTruth2.Classes.Contains(kv.Value)).ToDictionary(kv => kv.Key, kv => kv.Value);
        var reference = TranscriptomicDatabase.FromParsed(new ReferenceDataService().BuildProteomicReference(data, labels));
        string path = await TestProjects.CreateWithReferenceAsync(reference);

        foreach (string method in new[] { "Standard", "Quantitative" })
        {
            var manager = new CellTypeClassificationManager();
            manager.SetClassificationMethod(method);
            await manager.LoadDatabaseAsync(path);

            var all = manager.PredictCellTypesForAllRuns(data);
            var classifier = ClassifierMethods.Create(method, manager.Database);

            Assert.Equal(data.RawFileNames, all.Keys);
            foreach (var run in data.RawFileNames)
            {
                var one = classifier.PredictCellType(CellTypeClassificationManager.ExtractProteinAbundances(data, run), null, null, null);
                Assert.Equal(one.TopCellType, all[run].TopCellType);
                Assert.Equal(one.Confidence, all[run].Confidence);
                Assert.Equal(one.Scores.Keys, all[run].Scores.Keys);
                Assert.Equal(one.Scores.Values.Select(s => s.CompositeScore), all[run].Scores.Values.Select(s => s.CompositeScore));
            }
        }
    }

    [Fact]
    public async Task TheUiThreadGetsATurnWhileTheRunsAreClassified()
    {
        var data = TestProjects.ClassData(classes: 4, cellsPerClass: 60, genes: 1500, seed: 9);
        var features = Enumerable.Range(0, 1500).Select(TestProjects.Gene).ToList();
        string path = await TestProjects.CreateWithReferenceAsync(TestProjects.Reference(features, ["C0", "C1", "C2", "C3"]));

        await Sta.RunAsync(async () =>
        {
            var manager = new CellTypeClassificationManager();
            manager.SetClassificationMethod("Standard");
            await manager.LoadDatabaseAsync(path);

            var reporter = new ProbeReporter(Dispatcher.CurrentDispatcher);
            var predictions = await manager.GetOrComputePredictionsAsync(data, path, importId: 1, reporter, forceRecompute: true);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);   // let the posted check run if it has not yet

            Assert.Equal(240, predictions.Count);
            Assert.True(reporter.ProbeRan, "the check posted at the first progress message never ran");
            Assert.False(reporter.ProbeSawTheLastRun, "the UI thread got no turn until every run was classified");
            Assert.True(reporter.AllOnUiThread, "a progress message arrived off the UI thread");
        });
    }

    /// <summary>
    /// At the first "Classifying run" message it posts a check to the UI thread; the check records whether the last
    /// run had already been reported, which is the case only if classification held the UI thread to the end.
    /// </summary>
    private sealed class ProbeReporter(Dispatcher ui) : IProgressReporter
    {
        private bool _posted;
        private volatile bool _lastSeen;
        public bool ProbeRan { get; private set; }
        public bool ProbeSawTheLastRun { get; private set; }
        public bool AllOnUiThread { get; private set; } = true;

        public void ReportMessage(string message) => AllOnUiThread &= ui.CheckAccess();

        public void ReportProgress(string progress)
        {
            AllOnUiThread &= ui.CheckAccess();
            if (!progress.StartsWith("Classifying run", StringComparison.Ordinal)) return;
            if (progress.StartsWith("Classifying run 240 of 240", StringComparison.Ordinal)) _lastSeen = true;
            if (_posted) return;
            _posted = true;
            ui.BeginInvoke(() => { ProbeRan = true; ProbeSawTheLastRun = _lastSeen; }, DispatcherPriority.Normal);
        }
    }
}
