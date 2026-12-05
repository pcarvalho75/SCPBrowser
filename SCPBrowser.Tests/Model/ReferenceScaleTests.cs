using SCPBrowser.Services;
using SCPBrowser.Tests.Classification;

namespace SCPBrowser.Tests.Model;

/// <summary>
/// The reference's own scale for the profile classifier: the leave-one-out it is built from equals scoring each
/// reference cell against the reference builder's output without that cell, a percentile reads as the share of held-out
/// values below, and the margins of new cells of the same classes fall uniformly on it.
/// </summary>
public class ReferenceScaleTests
{
    private static Dictionary<string, string> Classes(ProteomicsData data, IEnumerable<string> runs) =>
        runs.ToDictionary(r => r, r => data.BiologicalConditionPerFile[r]);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EachHeldOutCellIsScoredAgainstTheBuilderReferenceWithoutIt(bool secondLook)
    {
        var data = TestProjects.ClassData(classes: 3, cellsPerClass: 7, genes: 150, seed: 41);
        var labels = Classes(data, data.RawFileNames);
        var options = secondLook ? MarkerEvidenceOptions.Default : null;

        var scale = ReferenceScale.FromRuns(data, labels, options);

        Assert.Equal(data.RawFileNames, scale.Cells.Select(c => c.Run));
        foreach (var cell in scale.Cells)
        {
            var train = labels.Where(kv => kv.Key != cell.Run).ToDictionary(kv => kv.Key, kv => kv.Value);
            var classifier = new ProfileClassifier(TranscriptomicDatabase.FromParsed(new ReferenceDataService().BuildProteomicReference(data, train)));
            var abundances = CellTypeClassificationManager.ExtractProteinAbundances(data, cell.Run);
            var result = classifier.Score(abundances);
            var look = options == null ? null : MarkerEvidence.Evaluate(classifier, result, abundances, null, options);

            Assert.Equal(labels[cell.Run], cell.Class);
            Assert.Equal(result.CorrelationOf(cell.Class), cell.OwnCorrelation);
            Assert.Equal(ReferenceScale.MarginToward(cell.Class, result, look), cell.Margin);
            Assert.Equal(look?.Call ?? result.TopClass, cell.Call);
        }
        Assert.Equal(7, scale.CellsOf("C1"));
    }

    [Fact]
    public void APercentileIsTheShareOfHeldOutValuesBelowWithTiesCountingHalf()
    {
        var data = TestProjects.ClassData(classes: 2, cellsPerClass: 6, genes: 80, seed: 43);
        var scale = ReferenceScale.FromRuns(data, Classes(data, data.RawFileNames), null);
        var margins = scale.Cells.Where(c => c.Class == "C0").Select(c => c.Margin).Order().ToArray();
        var correlations = scale.Cells.Where(c => c.Class == "C0").Select(c => c.OwnCorrelation).Order().ToArray();

        Assert.Equal(0.0, scale.MarginPercentile("C0", margins[0] - 1));
        Assert.Equal(1.0, scale.MarginPercentile("c0", margins[^1] + 1));
        Assert.Equal(2.5 / 6, scale.MarginPercentile("C0", margins[2]));
        Assert.Equal(3.0 / 6, scale.CorrelationPercentile("C0", (correlations[2] + correlations[3]) / 2));
        Assert.True(double.IsNaN(scale.MarginPercentile("Unknown", 0.1)));
        Assert.True(double.IsNaN(scale.CorrelationPercentile("C0", double.NaN)));
    }

    [Fact]
    public void AClassWithASingleReferenceCellHasNoScale()
    {
        var data = TestProjects.ClassData(classes: 3, cellsPerClass: 5, genes: 80, seed: 47);
        var labels = Classes(data, data.RawFileNames.Where(r => !r.StartsWith("C2_") || r == "C2_cell00"));

        var scale = ReferenceScale.FromRuns(data, labels, MarkerEvidenceOptions.Default);

        Assert.Equal(0, scale.CellsOf("C2"));
        Assert.True(double.IsNaN(scale.MarginPercentile("C2", 0.05)));
        var single = Assert.Single(scale.Cells, c => c.Class == "C2");
        Assert.True(double.IsNaN(single.Margin));
        Assert.Equal(5, scale.CellsOf("C0"));
    }

    [Fact]
    public void TheScaleDoesNotDependOnTheOrderOfTheRuns()
    {
        var data = TestProjects.ClassData(classes: 3, cellsPerClass: 5, genes: 80, seed: 53);
        var forward = ReferenceScale.FromRuns(data, Classes(data, data.RawFileNames), MarkerEvidenceOptions.Default);
        var backward = ReferenceScale.FromRuns(data, Classes(data, Enumerable.Reverse(data.RawFileNames)), MarkerEvidenceOptions.Default);

        Assert.Equal(forward.Cells.OrderBy(c => c.Run, StringComparer.Ordinal), backward.Cells.OrderBy(c => c.Run, StringComparer.Ordinal));
    }

    /// <summary>
    /// New cells of the reference's classes, scored against the whole reference, land uniformly on its scale: their
    /// margins toward their own class, read as percentiles of the held-out margins of that class, are uniform within
    /// sampling error. The scale is itself a sample (the held-out margins), so the Kolmogorov-Smirnov distance is held
    /// to the two-sample bound at the 5% level, 1.36 times the square root of 1/n + 1/m.
    /// </summary>
    [Fact]
    public void TheMarginsOfNewCellsOfTheSameClassesAreUniformOnTheScale()
    {
        var data = TestProjects.ClassData(classes: 3, cellsPerClass: 100, genes: 150, seed: 59);
        var reference = data.RawFileNames.Where(r => int.Parse(r.Split("cell")[1]) < 50).ToList();
        var fresh = data.RawFileNames.Except(reference).ToList();
        var labels = Classes(data, reference);
        var options = MarkerEvidenceOptions.Default;

        var scale = ReferenceScale.FromRuns(data, labels, options);
        var classifier = new ProfileClassifier(TranscriptomicDatabase.FromParsed(new ReferenceDataService().BuildProteomicReference(data, labels)));
        var percentiles = fresh.Select(run =>
        {
            var abundances = CellTypeClassificationManager.ExtractProteinAbundances(data, run);
            var result = classifier.Score(abundances);
            string truth = data.BiologicalConditionPerFile[run];
            return scale.MarginPercentile(truth, ReferenceScale.MarginToward(truth, result, MarkerEvidence.Evaluate(classifier, result, abundances, null, options)));
        }).Order().ToArray();

        int n = percentiles.Length, m = scale.Cells.Count;
        double ks = Enumerable.Range(0, n).Max(i => Math.Max((i + 1.0) / n - percentiles[i], percentiles[i] - (double)i / n));
        double bound = 1.36 * Math.Sqrt(1.0 / n + 1.0 / m);
        Assert.Equal(150, n);
        Assert.Equal(150, m);
        Assert.True(ks < bound, $"Kolmogorov-Smirnov distance {ks:F3} against {bound:F3}; mean percentile {percentiles.Average():F3}");
    }
}
