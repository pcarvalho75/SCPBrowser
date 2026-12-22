using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Classification;

/// <summary>
/// Values that are all equal, in the cell or in every class of the reference, tell no class from another: no method calls
/// the first class by its name or order. A reference of one class gives a call without a confidence, and that stays
/// missing when the project is saved and opened again.
/// </summary>
public sealed class NoEvidenceTests
{
    private static readonly List<string> Genes = Enumerable.Range(0, 60).Select(i => $"GENE{i}").ToList();

    [Theory]
    [InlineData(ClassifierMethods.Standard)]
    [InlineData(ClassifierMethods.QScore)]
    [InlineData(ClassifierMethods.Profile)]
    public void EqualValuesGiveNoCall(string method)
    {
        var rising = Genes.Select((gene, i) => (gene, i)).ToDictionary(x => x.gene, x => 100.0 + x.i);
        var equal = Genes.ToDictionary(gene => gene, _ => 100.0);
        var reference = TestProjects.Reference(Genes);
        var flat = TestProjects.Reference(Genes);
        foreach (var (name, profile) in flat.CellTypeProfiles)
            foreach (string gene in Genes)
                profile.MedianExpression[gene] = profile.MeanExpression[gene] = name == "A" ? 12 : 10;

        Assert.NotNull(ClassifierMethods.Create(method, reference).PredictCellType(rising, null, null, null).TopCellType);
        foreach (var result in new[]
        {
            ClassifierMethods.Create(method, reference).PredictCellType(equal, null, null, null),
            ClassifierMethods.Create(method, flat).PredictCellType(rising, null, null, null)
        })
        {
            Assert.True(result.TopCellType is null or CellTypePredictionResult.Unassigned, result.TopCellType);
            Assert.Null(result.TopScore);
        }
    }

    [Fact]
    public async Task ACallAmongOneClassHasNoConfidenceAlsoWhenReopened()
    {
        var data = TestProjects.ClassData(classes: 2, cellsPerClass: 2, genes: 80, seed: 9);
        var reference = TestProjects.Reference(Enumerable.Range(0, 80).Select(TestProjects.Gene).ToList(), ["C0"]);
        string path = await TestProjects.CreateWithReferenceAsync(reference);
        await TestProjects.AddRunsAsync(path, data.RawFileNames, ClassifierMethods.QScore);
        var manager = new CellTypeClassificationManager();
        await manager.LoadDatabaseAsync(path);
        var made = await manager.GetOrComputePredictionsAsync(data, path, importId: 1, forceRecompute: true);
        var reopened = await new CellTypeClassificationService(path).LoadCellTypeClassificationsAsync();
        SqlitePools.Release(path);

        Assert.Equal(4, reopened.Count);
        foreach (var calls in new[] { made, reopened })
            Assert.All(calls.Values, call =>
            {
                Assert.Equal("C0", call.TopCellType);
                Assert.True(double.IsNaN(call.Confidence), $"confidence {call.Confidence}");
                Assert.Equal("no confidence: only one class could be scored", ClassifierMethods.DescribeConfidence(call));
                Assert.False(ClassifierMethods.ConfidenceThresholdAppliesTo(call));
            });
    }
}
