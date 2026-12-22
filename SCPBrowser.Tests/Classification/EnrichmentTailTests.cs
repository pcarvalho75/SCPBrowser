using SCPBrowser.Services;

namespace SCPBrowser.Tests.Classification;

/// <summary>
/// The Standard method's marker enrichment is the upper tail of the hypergeometric distribution itself, not one minus the
/// lower tail, which rounding turned into 0 or a constant below about 1e-10; and a class without a correlation is not scored.
/// </summary>
public sealed class EnrichmentTailTests
{
    /// <summary>The expected values come from exact integer arithmetic in Python (binomials as whole numbers, then one logarithm).</summary>
    [Theory]
    [InlineData(8000, 400, 1500, 240, 78.5586223929)]
    [InlineData(8000, 150, 1500, 90, 28.7998438047)]
    [InlineData(6000, 150, 2000, 105, 19.777934082)]
    [InlineData(6000, 800, 2000, 589, 139.328538027)]
    [InlineData(15000, 400, 2000, 220, 89.1464329454)]
    [InlineData(15000, 400, 2000, 53, 0.265468699566)]
    [InlineData(15000, 400, 2000, 40, 0.0073150113092)]
    [InlineData(20000, 1000, 6000, 900, 366.246197286)]
    [InlineData(3000, 100, 900, 100, 54.0450913279)]
    [InlineData(50, 10, 45, 6, 5.16569683903e-05)]
    [InlineData(60, 5, 5, 5, 6.73731289222)]
    public void TheTailEqualsTheExactOne(int population, int markers, int detected, int overlap, double minusLog10P)
    {
        double actual = CellTypePredictor.EnrichmentMinusLog10P(population, markers, detected, overlap);
        Assert.InRange(actual, minusLog10P - 1e-10 * Math.Max(1, minusLog10P), minusLog10P + 1e-10 * Math.Max(1, minusLog10P));
    }

    [Theory]
    [InlineData(0, 0, 0, 0)]
    [InlineData(100, 10, 200, 5)]
    [InlineData(100, 200, 10, 5)]
    [InlineData(100, 10, 20, 0)]
    [InlineData(100, 10, 20, 11)]
    [InlineData(100, 90, 90, 80)]      // 80 is the least overlap possible
    public void ADegenerateTestShowsNoEnrichment(int population, int markers, int detected, int overlap) =>
        Assert.Equal(0.0, CellTypePredictor.EnrichmentMinusLog10P(population, markers, detected, overlap));

    /// <summary>
    /// A reference of 6,000 genes: class A has 800 genes of its own, B 150, C and D 300 each, the rest is in all four. The cell
    /// detects 2,000 genes, <paramref name="ofB"/> of them B's own and 589 A's own.
    /// </summary>
    private static CellTypePredictionResult Classify(int ofB)
    {
        const int Genes = 6000;
        var own = new (string Class, int From, int To)[] { ("A", 0, 800), ("B", 800, 950), ("C", 950, 1250), ("D", 1250, 1550) };
        double Level(int g) => 1 + g * 7919 % Genes;
        var database = new TranscriptomicDatabase();
        foreach (var (cls, from, to) in own)
        {
            var genes = Enumerable.Range(from, to - from).Concat(Enumerable.Range(1550, Genes - 1550)).ToList();
            database.CellTypeProfiles[cls] = new CellTypeProfile
            {
                CellType = cls,
                MedianExpression = genes.ToDictionary(TestProjects.Gene, Level),
                PercentExpressing = genes.ToDictionary(TestProjects.Gene, _ => 0.9),
            };
        }
        var cell = Enumerable.Range(0, 589).Concat(Enumerable.Range(800, ofB)).Concat(Enumerable.Range(950, 60)).Concat(Enumerable.Range(1250, 60));
        cell = cell.Concat(Enumerable.Range(1550, 2000 - 589 - ofB - 120));
        return new CellTypePredictor(database).PredictCellType(cell.ToDictionary(TestProjects.Gene, g => 1000 * Level(g)));
    }

    [Fact]
    public void AStrongRivalKeepsItsOwnPValueInsteadOfTyingWithTheWinner()
    {
        var result = Classify(ofB: 105);

        Assert.Equal("A", result.TopCellType);
        double a = result.Scores["A"].HypergeometricPValue, b = result.Scores["B"].HypergeometricPValue;
        Assert.InRange(Math.Log10(b), -19.777935, -19.777933);
        Assert.InRange(Math.Log10(a), -139.328539, -139.328537);
        // Nine more markers of B move the call's confidence little: B stays 119 powers of ten behind.
        Assert.InRange(result.Confidence, Classify(ofB: 96).Confidence - 0.04, 1.0);
    }

    [Fact]
    public void APValueBelowTheSmallestDoubleKeepsItsPlaceAndItsText()
    {
        var score = new CellTypeScore { HypergeometricPValue = Math.Pow(10, -345.5), MinusLog10PValue = 345.5 };
        Assert.Equal(0.0, score.HypergeometricPValue);
        Assert.Equal("3.162E-346", score.PValueText());
        Assert.Equal("1.000E+000", new CellTypeScore { HypergeometricPValue = 1.0 }.PValueText());
        Assert.Equal("1.234E-012", new CellTypeScore { HypergeometricPValue = 1.234e-12, MinusLog10PValue = 11.9 }.PValueText());
        Assert.Equal(300.0, new CellTypeScore { HypergeometricPValue = 0.0 }.MinusLog10PValue);   // a result stored before the value was kept
    }

    [Fact]
    public void AClassWithoutSpreadIsNotScoredAndNeverWins()
    {
        var database = new TranscriptomicDatabase();
        void Class(string name, params double[] medians) => database.CellTypeProfiles[name] = new CellTypeProfile
        {
            CellType = name,
            MedianExpression = medians.Select((m, i) => (m, i)).ToDictionary(x => TestProjects.Gene(x.i), x => x.m),
            PercentExpressing = new Dictionary<string, double>(),
        };
        Class("A", 1, 1, 1, 1);      // a count reference of shallow cells: every median is 1
        Class("B", 1, 5, 3, 4);
        Class("C", 4, 1, 2, 1);
        var cell = new Dictionary<string, double> { [TestProjects.Gene(0)] = 10, [TestProjects.Gene(1)] = 50, [TestProjects.Gene(2)] = 30, [TestProjects.Gene(3)] = 40 };

        var result = new CellTypePredictor(database).PredictCellType(cell);

        Assert.Equal("B", result.TopCellType);
        Assert.Equal(["B", "C"], result.Scores.Keys);
        Assert.All(result.Scores.Values, s => Assert.True(double.IsFinite(s.CompositeScore)));
        Assert.InRange(result.Confidence, 0.5, 1.0);

        // A cell without spread correlates with no class: it gets no call, as in the Profile method.
        var flat = new CellTypePredictor(database).PredictCellType(cell.ToDictionary(kv => kv.Key, _ => 7.0));
        Assert.Null(flat.TopCellType);
        Assert.Empty(flat.Scores);
    }
}
