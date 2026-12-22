using System.Globalization;
using SCPBrowser.Services;
using SCPBrowser.Tests.Classification;
using SCPBrowser.Tests.Infrastructure;
using Xunit.Abstractions;

namespace SCPBrowser.Tests.Model;

/// <summary>
/// The profile classifier on GroundTruth2 (90 cells, 5 classes), checked cell by cell against the evaluation harness's
/// profile-correlation row (QScore's Spearman channel alone): for every scored cell the classifier is given the same
/// reference (built by the same builder from the same training runs) and the same extraction of the cell, and must
/// return the harness's value for every class, bit for bit, and the harness's call. The training runs of each harness
/// pass are read back from the cells it scored, so no draw of the harness is repeated here, except in the benchmark of
/// small references, which checks its own draws against the harness first.
/// </summary>
public class ProfileClassifierGroundTruth2Tests(ITestOutputHelper output)
{
    /// <summary>The harness's stratified five-fold pass (seed 42): every cell scored once, against the other four folds.</summary>
    [DataFact]
    public void AFiveFoldPassMatchesTheHarnessCellByCell()
    {
        var data = GroundTruth2.Data;
        var labels = Labels(data);
        var options = GroundTruth2.LeaveOneOutOptions(quantitative: true);
        options.RunLoocv = false;
        var report = ClassifierEvaluationService.Run(data, options);

        var folds = report.PerCell.GroupBy(p => p.Fold).OrderBy(g => g.Key).Select(g => g.ToList()).ToList();
        Assert.Equal(5, folds.Count);
        Assert.Equal(90, folds.Sum(f => f.Count));
        int correct = 0;
        foreach (var fold in folds)
        {
            var scored = fold.Select(p => p.RunName).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var train = labels.Where(kv => !scored.Contains(kv.Key)).ToDictionary(kv => kv.Key, kv => kv.Value);
            var classifier = new ProfileClassifier(BuildReference(data, train));
            foreach (var cell in fold)
            {
                var result = Score(classifier, data, cell);
                AssertSameAsHarness(result, cell);
                if (result.TopClass == cell.TrueLabel) correct++;
            }
        }
        output.WriteLine($"Profile classifier, five-fold pass: {correct} of 90");
    }

    /// <summary>Leave-one-out over the 90 cells: every call equals the harness's and all 90 are right.</summary>
    [BenchmarkFact]
    [Trait(TestCategory.Name, TestCategory.Slow)]
    public void LeaveOneOutMatchesTheHarnessCellByCellAndCallsNinetyOfNinety()
    {
        var data = GroundTruth2.Data;
        var labels = Labels(data);
        var report = ClassifierEvaluationService.Run(data, GroundTruth2.LeaveOneOutOptions(quantitative: true));
        var cells = report.LoocvPerCell;
        Assert.Equal(90, cells.Count);

        var results = new ProfileResult[cells.Count];
        Parallel.For(0, cells.Count, i =>
        {
            var train = labels.Where(kv => !string.Equals(kv.Key, cells[i].RunName, StringComparison.OrdinalIgnoreCase))
                              .ToDictionary(kv => kv.Key, kv => kv.Value);
            results[i] = Score(new ProfileClassifier(BuildReference(data, train)), data, cells[i]);
        });

        for (int i = 0; i < cells.Count; i++)
            AssertSameAsHarness(results[i], cells[i]);
        int correct = Enumerable.Range(0, cells.Count).Count(i => results[i].TopClass == cells[i].TrueLabel);
        output.WriteLine($"Profile classifier, leave-one-out: {correct} of {cells.Count}");
        Assert.Equal(90, correct);
    }

    /// <summary>
    /// The regime of the benchmark table: a reference of 2 cells per class in each of 200 draws (seed 42), every other
    /// cell scored. The harness is run on the first 30 draws: each of its passes must have drawn the reference
    /// <see cref="HarnessDraw"/> gives, and the classifier must match it cell by cell. The 200 draws are then scored by
    /// the classifier alone, which saves running the harness's four channels 200 times.
    /// </summary>
    [BenchmarkFact]
    [Trait(TestCategory.Name, TestCategory.Slow)]
    public void AReferenceOfTwoCellsPerClassMatchesTheHarnessCellByCellAndCallsAtLeast99Percent()
    {
        const int perClass = 2, draws = 200, checkedDraws = 30, seed = 42;
        var data = GroundTruth2.Data;
        var labels = Labels(data);
        var options = GroundTruth2.LeaveOneOutOptions(quantitative: true);
        options.RunLoocv = false;
        options.ReferenceCellsPerClass = perClass;
        options.Repeats = checkedDraws;
        options.Seed = seed;
        var report = ClassifierEvaluationService.Run(data, options);

        var harnessPasses = report.PerCell.GroupBy(p => p.Repeat).OrderBy(g => g.Key).Select(g => g.ToList()).ToList();
        Assert.Equal(Enumerable.Range(0, checkedDraws), report.PerCell.Select(p => p.Repeat).Distinct().Order());

        var results = new List<(ProfileResult result, string run, string truth)>[draws];
        Parallel.For(0, draws, rep =>
        {
            var train = HarnessDraw(labels, perClass, seed, rep);
            var classifier = new ProfileClassifier(BuildReference(data, train));
            results[rep] = labels.Where(kv => !train.ContainsKey(kv.Key))
                                 .Select(kv => (classifier.Score(CellTypeClassificationManager.ExtractProteinAbundances(data, kv.Key)), kv.Key, kv.Value))
                                 .ToList();
        });

        for (int rep = 0; rep < checkedDraws; rep++)
        {
            var ours = results[rep].ToDictionary(r => r.run, r => r.result, StringComparer.OrdinalIgnoreCase);
            Assert.Equal(ours.Keys.Order(StringComparer.Ordinal), harnessPasses[rep].Select(p => p.RunName).Order(StringComparer.Ordinal));
            foreach (var cell in harnessPasses[rep])
                AssertSameAsHarness(ours[cell.RunName], cell);
        }

        int total = results.Sum(r => r.Count);
        int correct = results.Sum(r => r.Count(x => x.result.TopClass == x.truth));
        Assert.All(results, r => Assert.Equal(90 - perClass * GroundTruth2.Classes.Length, r.Count));
        double accuracy = 100.0 * correct / total;
        output.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"Profile classifier, reference of {perClass} cells per class, {draws} draws: {correct} of {total} = {accuracy:F2}%"));
        Assert.True(accuracy >= 99.0, $"accuracy {accuracy:F2}% is below 99%");
    }

    /// <summary>
    /// The training runs of one draw of a reference of <paramref name="perClass"/> cells per class, drawn as the
    /// harness draws them: one generator per draw, seeded from the seed, the size and the draw, and each class (in order
    /// of first appearance) shuffled by it in turn, its first cells taken.
    /// </summary>
    private static Dictionary<string, string> HarnessDraw(List<KeyValuePair<string, string>> labels, int perClass, int seed, int rep)
    {
        var rng = new Random(seed * 31 + perClass * 7 + rep);
        var train = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var cls in labels.GroupBy(kv => kv.Value, StringComparer.OrdinalIgnoreCase))
            foreach (string run in cls.Select(kv => kv.Key).OrderBy(_ => rng.Next()).ToList().Take(perClass))
                train[run] = cls.Key;
        return train;
    }

    /// <summary>Scores the cell of a harness prediction with the shared extraction.</summary>
    private static ProfileResult Score(ProfileClassifier classifier, ProteomicsData data, ClassifierEvaluationService.CellPrediction cell) =>
        classifier.Score(CellTypeClassificationManager.ExtractProteinAbundances(data, cell.RunName));

    /// <summary>
    /// The classifier's result against the harness's prediction for the same cell: every class's correlation equal to
    /// its Spearman channel, and the call equal to that channel's winner.
    /// </summary>
    private static void AssertSameAsHarness(ProfileResult result, ClassifierEvaluationService.CellPrediction cell)
    {
        Assert.Equal(cell.RawMetrics.Count, result.Classes.Count);
        foreach (var (cls, channels) in cell.RawMetrics)
            Assert.Equal(channels[0], result.CorrelationOf(cls));
        Assert.Equal(ClassifierBenchmark.ChannelWinner(cell, 0), result.TopClass);
        Assert.Equal(cell.DetectedGenes, result.DetectedGenes);
    }

    /// <summary>The benchmark cells and their classes, by run name, as the harness reads them.</summary>
    private static List<KeyValuePair<string, string>> Labels(ProteomicsData data) =>
        data.BiologicalConditionPerFile
            .Where(kv => GroundTruth2.Classes.Contains(kv.Value?.Trim(), StringComparer.OrdinalIgnoreCase))
            .OrderBy(kv => kv.Key, StringComparer.Ordinal)
            .Select(kv => new KeyValuePair<string, string>(kv.Key, kv.Value.Trim()))
            .ToList();

    private static TranscriptomicDatabase BuildReference(ProteomicsData data, Dictionary<string, string> train) =>
        TranscriptomicDatabase.FromParsed(new ReferenceDataService().BuildProteomicReference(data, train));
}
