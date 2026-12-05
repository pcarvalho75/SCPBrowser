using System.Globalization;
using SCPBrowser.Services;
using SCPBrowser.Tests.Classification;
using SCPBrowser.Tests.Infrastructure;
using Xunit.Abstractions;

namespace SCPBrowser.Tests.Model;

/// <summary>
/// The "not in reference" outcome as a rank among the reference's own held-out values: p = (1 + the number of the
/// class's n held-out correlations at or below the cell's) / (n + 1), and "Unassigned" when p is at or below alpha
/// (0.01 from n = 99, otherwise 1/(n+1)). Checked on its formula, on synthetic draws with known rates, on synthetic
/// classes with one left out, and on GroundTruth2.
/// </summary>
public class NotInReferenceTests(ITestOutputHelper output)
{
    private static ReferenceScale Scale(string cls, IEnumerable<double> correlations) =>
        ReferenceScale.FromHeldOut(correlations.Select((r, i) => new HeldOutCell($"run{i}", cls, 0.05, r, cls)));

    [Fact]
    public void ThePIsTheRankAmongTheHeldOutCorrelations()
    {
        var scale = Scale("A", [0.30, 0.10, 0.20]);

        Assert.Equal(3, scale.HeldOutCorrelations("a"));
        Assert.Equal(1.0 / 4, scale.NotInReferenceP("A", 0.05));
        Assert.Equal(2.0 / 4, scale.NotInReferenceP("A", 0.10));   // a tie counts as at or below
        Assert.Equal(3.0 / 4, scale.NotInReferenceP("A", 0.25));
        Assert.Equal(1.0, scale.NotInReferenceP("A", 0.99));
        Assert.Equal(1.0 / 4, scale.NotInReferenceAlpha("A"));
        Assert.True(scale.IsNotInReference("A", 0.05));             // below every reference cell
        Assert.False(scale.IsNotInReference("A", 0.10));
        Assert.True(double.IsNaN(scale.NotInReferenceP("B", 0.5)));
        Assert.True(double.IsNaN(scale.NotInReferenceAlpha("B")));
        Assert.False(scale.IsNotInReference("B", -1));
    }

    [Theory]
    [InlineData(10, 1.0 / 11)]
    [InlineData(18, 1.0 / 19)]
    [InlineData(98, 1.0 / 99)]
    [InlineData(99, 0.01)]
    [InlineData(200, 0.01)]
    public void AlphaIsOneOverNPlusOneUnderNinetyNineCellsAndOnePercentFromThere(int n, double alpha) =>
        Assert.Equal(alpha, Scale("A", Enumerable.Range(0, n).Select(i => 0.5 + i * 1e-3)).NotInReferenceAlpha("A"), 15);

    /// <summary>
    /// New cells drawn from the same distribution as the reference cells of their class are flagged at the rule's rate:
    /// floor(alpha (n + 1)) / (n + 1), which is alpha itself for n under 99 and 2/201 for n = 200. Each of 4,000 trials
    /// draws a fresh reference of n correlations and one new cell; the count of flagged cells must lie within 3.29
    /// binomial standard deviations of its expectation (a 99.9% range; the draws are seeded, so the outcome is fixed).
    /// </summary>
    [Theory]
    [InlineData(10)]
    [InlineData(18)]
    [InlineData(200)]
    public void CellsOfTheClassItselfAreFlaggedAtAlphaWithinItsBinomialRange(int n)
    {
        const int trials = 4000;
        var rng = new Random(1000 + n);
        double Draw() => 0.80 + 0.15 * Math.Pow(rng.NextDouble(), 2);   // a skewed distribution of correlations
        int flagged = 0;
        double alpha = 0;
        for (int t = 0; t < trials; t++)
        {
            var scale = Scale("A", Enumerable.Range(0, n).Select(_ => Draw()).ToList());
            alpha = scale.NotInReferenceAlpha("A");
            if (scale.IsNotInReference("A", Draw())) flagged++;
        }

        double rate = Math.Floor(alpha * (n + 1) + 1e-9) / (n + 1);
        double expected = trials * rate, sd = Math.Sqrt(trials * rate * (1 - rate));
        output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"n = {n}: {flagged} of {trials} flagged, expected {expected:F1} (alpha {alpha:F4})"));
        Assert.InRange(flagged, expected - 3.29 * sd, expected + 3.29 * sd);
    }

    /// <summary>
    /// Synthetic data, a fourth class left out of the reference: every one of its cells is called as one of the three
    /// others and ranks below every reference cell of that class, while new cells of the three classes are flagged at
    /// about 1/(n+1) (n = 30 reference cells per class).
    /// </summary>
    [Fact]
    public void CellsOfAClassTheReferenceDoesNotHoldAreUnassigned()
    {
        var data = TestProjects.ClassData(classes: 4, cellsPerClass: 40, genes: 150, seed: 71);
        var reference = data.RawFileNames.Where(r => !r.StartsWith("C3_") && int.Parse(r.Split("cell")[1]) < 30).ToList();
        var labels = reference.ToDictionary(r => r, r => data.BiologicalConditionPerFile[r]);
        var scale = ReferenceScale.FromRuns(data, labels, MarkerEvidenceOptions.Default);
        var classifier = new ProfileClassifier(TranscriptomicDatabase.FromParsed(new ReferenceDataService().BuildProteomicReference(data, labels)));

        bool Flagged(string run)
        {
            var result = classifier.Score(CellTypeClassificationManager.ExtractProteinAbundances(data, run));
            return scale.IsNotInReference(result.TopClass, result.TopCorrelation);
        }
        int unknown = data.RawFileNames.Where(r => r.StartsWith("C3_")).Count(Flagged);
        int known = data.RawFileNames.Where(r => !r.StartsWith("C3_") && !reference.Contains(r)).Count(Flagged);

        output.WriteLine($"unknown flagged {unknown} of 40, new known cells flagged {known} of 30 (alpha 1/31)");
        Assert.Equal(1.0 / 31, scale.NotInReferenceAlpha("C0"), 15);
        Assert.Equal(40, unknown);
        Assert.InRange(known, 0, 4);   // expected about 1 (30 / 31); 4 is beyond 3.29 binomial standard deviations
    }

    /// <summary>
    /// GroundTruth2, the whole reference: each cell's own value is left out of its class's held-out set, so each class
    /// has n = 17 others and alpha = 1/18; the share of known cells flagged is within the binomial range of 1/18.
    /// </summary>
    [DataFact]
    public void OnGroundTruth2KnownCellsAreFlaggedAtOneOverNPlusOne()
    {
        var data = GroundTruth2.Data;
        var labels = data.BiologicalConditionPerFile.Where(kv => GroundTruth2.Classes.Contains(kv.Value))
                                                     .ToDictionary(kv => kv.Key, kv => kv.Value);
        var scale = ReferenceScale.FromRuns(data, labels, MarkerEvidenceOptions.Default);

        int flagged = 0;
        foreach (var cell in scale.Cells)
        {
            var others = ReferenceScale.FromHeldOut(scale.Cells.Where(o => o.Run != cell.Run));
            Assert.Equal(17, others.HeldOutCorrelations(cell.Class));
            Assert.Equal(1.0 / 18, others.NotInReferenceAlpha(cell.Class), 15);
            if (others.IsNotInReference(cell.Class, cell.OwnCorrelation)) flagged++;
        }

        double expected = 90.0 / 18, sd = Math.Sqrt(90 * (1.0 / 18) * (17.0 / 18));
        output.WriteLine($"GroundTruth2: {flagged} of 90 known cells flagged, expected {expected:F1}");
        Assert.InRange(flagged, expected - 3.29 * sd, expected + 3.29 * sd);
    }

    /// <summary>
    /// GroundTruth2, each class left out of the reference in turn (its 18 cells against the other 72): per class, the
    /// share of its cells flagged and the AUROC of known against unknown cells by p, as measured; known cells are the
    /// held-out cells, each read against its class's values without itself. No fixed bar: the numbers are reported.
    /// </summary>
    [BenchmarkFact]
    [Trait(TestCategory.Name, TestCategory.Slow)]
    public void OnGroundTruth2ReportsHowAClassLeftOutOfTheReferenceIsSeen()
    {
        var data = GroundTruth2.Data;
        var labels = data.BiologicalConditionPerFile.Where(kv => GroundTruth2.Classes.Contains(kv.Value))
                                                     .ToDictionary(kv => kv.Key, kv => kv.Value);
        foreach (string left in GroundTruth2.Classes)
        {
            var kept = labels.Where(kv => kv.Value != left).ToDictionary(kv => kv.Key, kv => kv.Value);
            var scale = ReferenceScale.FromRuns(data, kept, MarkerEvidenceOptions.Default);
            var classifier = new ProfileClassifier(TranscriptomicDatabase.FromParsed(new ReferenceDataService().BuildProteomicReference(data, kept)));

            var unknown = labels.Where(kv => kv.Value == left).Select(kv =>
            {
                var result = classifier.Score(CellTypeClassificationManager.ExtractProteinAbundances(data, kv.Key));
                return (p: scale.NotInReferenceP(result.TopClass, result.TopCorrelation), flagged: scale.IsNotInReference(result.TopClass, result.TopCorrelation));
            }).ToList();
            var known = scale.Cells.Select(c =>
            {
                var others = ReferenceScale.FromHeldOut(scale.Cells.Where(o => o.Run != c.Run));
                return (p: others.NotInReferenceP(c.Class, c.OwnCorrelation), flagged: others.IsNotInReference(c.Class, c.OwnCorrelation));
            }).ToList();

            double auroc = known.Sum(k => unknown.Sum(u => k.p > u.p ? 1.0 : k.p == u.p ? 0.5 : 0.0)) / (known.Count * unknown.Count);
            output.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"{left,-6} unknown flagged {unknown.Count(u => u.flagged)} of {unknown.Count}; known flagged {known.Count(k => k.flagged)} of {known.Count}; AUROC by p {auroc:F3}"));
            Assert.All(unknown.Concat(known), x => Assert.InRange(x.p, 0.0, 1.0));
        }
    }
}
