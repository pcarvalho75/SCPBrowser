using TransmutationLearning;
using Xunit.Abstractions;

namespace SCPBrowser.Tests.Transmutation;

/// <summary>
/// The distillation gives a cell the type of the cells most like it: it corrects wrong labels, leaves right ones, and the
/// expected mix of types counts as much as the slider says.
/// </summary>
public class DistillationTests(ITestOutputHelper output)
{
    private static readonly int[] Sizes = { 40, 25, 15, 10 };

    /// <summary>Four types of unequal size with 30 markers each among 600 proteins, detected in 70% of the cells.</summary>
    private static TransmutationDataset Cells(int seed, double detection = 0.7) =>
        PlantedCells.Create(Sizes, 600, (p, t) => p < 120 && p % 4 == t ? 1 : 0, (_, _) => detection, seed);

    private static Dictionary<string, string> Truth(TransmutationDataset dataset) => dataset.AllRuns.ToDictionary(r => r, r => "T" + r[1]);

    private static ExpectedDistribution Mix(params double[] shares) => new()
    {
        RankedCellTypes = shares.Select((_, i) => "T" + i).ToList(),
        Proportions = shares.Select((share, i) => (share, i)).ToDictionary(x => "T" + x.i, x => x.share)
    };

    private static double Right(TransmutationDataset dataset, DistilledDataset labels)
    {
        var truth = Truth(dataset);
        return labels.DistilledLabels.Count(l => l.Value == truth[l.Key]) / (double)labels.TotalCells;
    }

    [Fact]
    public void RightLabelsStayAndWrongOnesAreCorrected()
    {
        var service = new KnnDistillationService();
        double kept = 0, before = 0, after = 0;
        for (int seed = 1; seed <= 3; seed++)
        {
            var dataset = Cells(seed);
            kept += Right(dataset, service.RunKnnDistillation(dataset.Classifications, dataset.ProteinMatrix, Mix(0.5, 0.25, 0.15, 0.1), protectionRank: 0)) / 3;

            var random = new Random(seed);
            var truth = Truth(dataset);
            foreach (var cell in dataset.Classifications)
                if (random.NextDouble() < 0.2)
                    cell.Labels = "T" + random.Next(4);
            before += dataset.Classifications.Count(c => c.Labels == truth[c.Run]) / (double)dataset.Classifications.Count / 3;
            after += Right(dataset, service.RunKnnDistillation(dataset.Classifications, dataset.ProteinMatrix, Mix(0.5, 0.25, 0.15, 0.1), protectionRank: 0)) / 3;
        }

        output.WriteLine($"right labels kept {kept:P1}; with wrong ones {before:P1} right before, {after:P1} after");
        Assert.True(kept > 0.97, $"{kept:P1} of the right labels were kept");
        Assert.True(after > before + 0.05, $"{before:P1} right before, {after:P1} after");
    }

    [Fact]
    public void TheLabelsOfTheRoundBeforeVoteAndTheOriginalOnesAreRemembered()
    {
        var dataset = Cells(6);
        var before = dataset.AllRuns.ToDictionary(r => r, _ => "T1");

        var labels = new KnnDistillationService().RunKnnDistillation(dataset.Classifications, dataset.ProteinMatrix, Mix(0.25, 0.25, 0.25, 0.25),
            sensitivity: 0, protectionRank: 0, currentLabels: before);

        Assert.All(labels.DistilledLabels.Values, label => Assert.Equal("T1", label));
        Assert.Equal(Truth(dataset), labels.ReclassificationHistory.ToDictionary(r => r.Run, r => r.OriginalLabel));
    }

    [Fact]
    public void ACellWithMoreMaterialIsNoLessLikeItsOwnType()
    {
        var dataset = Cells(4);
        var labels = new KnnDistillationService().RunKnnDistillation(dataset.Classifications, dataset.ProteinMatrix, Mix(0.25, 0.25, 0.25, 0.25), protectionRank: 0).DistilledLabels;

        // Every second cell gets four times the intensity of everything.
        foreach (var row in dataset.ProteinMatrix.Values)
            foreach (string run in dataset.AllRuns.Where((_, i) => i % 2 == 0 && row.ContainsKey(dataset.AllRuns[i])))
                row[run] *= 4;
        // The mean of each protein moves with them, by the same amount only where the same cells detect it, so a few cells may change.
        var brighter = new KnnDistillationService().RunKnnDistillation(dataset.Classifications, dataset.ProteinMatrix, Mix(0.25, 0.25, 0.25, 0.25), protectionRank: 0).DistilledLabels;

        Assert.InRange(labels.Count(l => brighter[l.Key] != l.Value), 0, 4);
    }

    [Fact]
    public void ThePriorInfluenceActs()
    {
        // Weak data, a mix that expects T0 nearly everywhere: the more it counts, the more cells become T0.
        var dataset = PlantedCells.Create(Sizes, 200, (p, t) => p < 40 && p % 4 == t ? 0.6 : 0, (_, _) => 0.5, seed: 5);
        var counts = new[] { 0.0, 0.5, 1.0 }.Select(influence => new KnnDistillationService()
            .RunKnnDistillation(dataset.Classifications, dataset.ProteinMatrix, Mix(0.97, 0.01, 0.01, 0.01), sensitivity: influence, minConfidence: 0.5, protectionRank: 0)
            .DistilledLabels.Values.Count(l => l == "T0")).ToList();

        output.WriteLine("cells called T0 at influence 0, 0.5 and 1: " + string.Join(", ", counts));
        Assert.True(counts[0] < counts[1] && counts[1] < counts[2], string.Join(", ", counts));
    }
}
