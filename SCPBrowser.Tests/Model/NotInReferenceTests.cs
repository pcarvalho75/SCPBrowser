using System.Globalization;
using MathNet.Numerics.Distributions;
using SCPBrowser.Services;
using SCPBrowser.Tests.Classification;
using SCPBrowser.Tests.Infrastructure;
using Xunit.Abstractions;

namespace SCPBrowser.Tests.Model;

/// <summary>
/// The "not in reference" rule on the reference's own scale: a cell whose correlation with the class it is called as
/// falls below the 1st percentile of a normal fitted to that class's Fisher-transformed held-out correlations is taken as
/// of a class the reference does not hold. Checked on its formula, on synthetic classes, and (opt-in) on GroundTruth2
/// with each class left out of the reference in turn.
/// </summary>
public class NotInReferenceTests(ITestOutputHelper output)
{
    private static Dictionary<string, string> Classes(ProteomicsData data, IEnumerable<string> runs) =>
        runs.ToDictionary(r => r, r => data.BiologicalConditionPerFile[r]);

    [Fact]
    public void TheCutIsTheFirstPercentileOfANormalFittedToTheFisherTransformedHeldOutCorrelations()
    {
        var data = TestProjects.ClassData(classes: 3, cellsPerClass: 12, genes: 120, seed: 61);
        var scale = ReferenceScale.FromRuns(data, Classes(data, data.RawFileNames), MarkerEvidenceOptions.Default);
        var z = scale.Cells.Where(c => c.Class == "C1").Select(c => Math.Atanh(c.OwnCorrelation)).ToArray();
        double mean = z.Average(), sd = Math.Sqrt(z.Sum(v => (v - mean) * (v - mean)) / (z.Length - 1));
        double cut = Math.Tanh(mean + Normal.InvCDF(0, 1, 0.01) * sd);

        Assert.Equal(cut, scale.NotInReferenceCut("c1"), 12);
        Assert.True(scale.IsNotInReference("C1", cut - 1e-9));
        Assert.False(scale.IsNotInReference("C1", cut + 1e-9));
        Assert.Equal(Normal.InvCDF(0, 1, 0.01), scale.NotInReferenceScore("C1", cut), 9);
        Assert.Equal(0.0, scale.NotInReferenceScore("C1", Math.Tanh(mean)), 12);
    }

    [Fact]
    public void AClassWithFewerThanThreeHeldOutCellsHasNoCut()
    {
        var data = TestProjects.ClassData(classes: 3, cellsPerClass: 6, genes: 80, seed: 67);
        var labels = Classes(data, data.RawFileNames.Where(r => !r.StartsWith("C2_") || string.CompareOrdinal(r, "C2_cell02") < 0));

        var scale = ReferenceScale.FromRuns(data, labels, MarkerEvidenceOptions.Default);

        Assert.Equal(2, scale.CellsOf("C2"));
        Assert.True(double.IsNaN(scale.NotInReferenceCut("C2")));
        Assert.False(scale.IsNotInReference("C2", -1));
        Assert.True(double.IsNaN(scale.NotInReferenceScore("C2", 0.5)));
        Assert.False(double.IsNaN(scale.NotInReferenceCut("C0")));
    }

    /// <summary>
    /// Synthetic data, a fourth class left out of the reference: its cells are called as one of the three others, and
    /// their correlations with the class they are called as fall below that class's cut, while new cells of the three
    /// classes stay above it but for the few a 1% cut leaves below (at most 2 of 30 here).
    /// </summary>
    [Fact]
    public void CellsOfAClassTheReferenceDoesNotHoldFallBelowTheCut()
    {
        var data = TestProjects.ClassData(classes: 4, cellsPerClass: 40, genes: 150, seed: 71);
        var reference = data.RawFileNames.Where(r => !r.StartsWith("C3_") && int.Parse(r.Split("cell")[1]) < 30).ToList();
        var labels = Classes(data, reference);
        var scale = ReferenceScale.FromRuns(data, labels, MarkerEvidenceOptions.Default);
        var classifier = new ProfileClassifier(TranscriptomicDatabase.FromParsed(new ReferenceDataService().BuildProteomicReference(data, labels)));

        (double score, bool flagged) Judge(string run)
        {
            var result = classifier.Score(CellTypeClassificationManager.ExtractProteinAbundances(data, run));
            return (scale.NotInReferenceScore(result.TopClass, result.TopCorrelation), scale.IsNotInReference(result.TopClass, result.TopCorrelation));
        }
        var known = data.RawFileNames.Where(r => !r.StartsWith("C3_") && !reference.Contains(r)).Select(Judge).ToList();
        var unknown = data.RawFileNames.Where(r => r.StartsWith("C3_")).Select(Judge).ToList();

        Assert.Equal(30, known.Count);
        Assert.Equal(40, unknown.Count);
        double auroc = known.Sum(k => unknown.Sum(u => k.score > u.score ? 1.0 : k.score == u.score ? 0.5 : 0.0)) / (known.Count * unknown.Count);
        output.WriteLine($"unknown below the cut {unknown.Count(u => u.flagged)} of 40, known {known.Count(k => k.flagged)} of 30, AUROC {auroc:F3}");
        Assert.Equal(40, unknown.Count(u => u.flagged));
        Assert.True(known.Count(k => k.flagged) <= 2, $"{known.Count(k => k.flagged)} of 30 known cells below the cut");
        Assert.True(auroc >= 0.95, $"AUROC {auroc:F3}");
    }

    /// <summary>
    /// GroundTruth2, each class left out of the reference in turn: its 18 cells are scored against the other 72, whose
    /// own held-out values make the scale; known cells are those held-out cells, each read against its class's values
    /// without itself. Known against unknown, by the not-in-reference score, the AUROC is at least 0.90 for every class.
    /// </summary>
    [BenchmarkFact]
    [Trait(TestCategory.Name, TestCategory.Slow)]
    public void OnGroundTruth2KnownCellsStandApartFromAClassLeftOutOfTheReference()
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
                return (score: scale.NotInReferenceScore(result.TopClass, result.TopCorrelation), flagged: scale.IsNotInReference(result.TopClass, result.TopCorrelation));
            }).ToList();
            // A known cell against its class's held-out values without itself.
            var known = scale.Cells.Select(c =>
            {
                var others = ReferenceScale.FromHeldOut(scale.Cells.Where(o => o.Run != c.Run));
                return (score: others.NotInReferenceScore(c.Class, c.OwnCorrelation), flagged: others.IsNotInReference(c.Class, c.OwnCorrelation));
            }).ToList();

            double auroc = known.Sum(k => unknown.Sum(u => k.score > u.score ? 1.0 : k.score == u.score ? 0.5 : 0.0)) / (known.Count * unknown.Count);
            output.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"{left,-6} AUROC {auroc:F3}; unknown below the cut {unknown.Count(u => u.flagged)} of {unknown.Count}; known {known.Count(k => k.flagged)} of {known.Count}"));
            Assert.True(auroc >= 0.90, $"{left}: AUROC {auroc:F3}");
        }
    }
}
