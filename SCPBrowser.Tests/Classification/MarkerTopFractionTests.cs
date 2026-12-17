using SCPBrowser.Services;

namespace SCPBrowser.Tests.Classification;

/// <summary>
/// The marker panel's "top X% of expressers": the number of cells kept is X% of the expressing cells rounded up, at
/// least one, and every cell tied with the last one kept is kept too. Each cell here has three background genes at 100,
/// so its median is 100 and its marker M reads at its value divided by 100; M is detected in every cell, so the cut
/// applies (it is above the 50% detection gate).
/// </summary>
public class MarkerTopFractionTests
{
    private static Dictionary<string, Dictionary<string, double>> Levels(params double[] marker)
    {
        var levels = new Dictionary<string, Dictionary<string, double>>();
        for (int i = 0; i < marker.Length; i++)
            levels[$"cell{i}"] = new Dictionary<string, double> { ["bg1"] = 100, ["bg2"] = 100, ["bg3"] = 100, ["M"] = marker[i] };
        return levels;
    }

    /// <summary>The cells whose M passes the cut, in cell order.</summary>
    private static string[] Kept(double topFraction, params double[] marker) =>
        MarkerClassificationService.HighExpressionGenes(Levels(marker), topFraction, gatePrevalence: 0.5)
            .Where(kv => kv.Value.Contains("M")).Select(kv => kv.Key).OrderBy(c => c, StringComparer.Ordinal).ToArray();

    [Fact]
    public void FourDistinctIntensitiesAtFiftyPercentKeepTwo()
    {
        Assert.Equal(["cell2", "cell3"], Kept(0.5, 40, 80, 120, 160));
    }

    [Fact]
    public void TwoDistinctIntensitiesAtFiftyPercentKeepOne()
    {
        Assert.Equal(["cell1"], Kept(0.5, 50, 150));
    }

    [Fact]
    public void CellsTiedWithTheLastOneKeptAreKeptToo()
    {
        // At 50% of four cells two are kept; the second highest value, 120, is shared, so both cells holding it stay.
        Assert.Equal(["cell1", "cell2", "cell3"], Kept(0.5, 40, 120, 120, 160));
        // At 25% one is kept; the highest value is shared by two cells, and both stay.
        Assert.Equal(["cell2", "cell3"], Kept(0.25, 40, 80, 160, 160));
        // A tie below the cut changes nothing.
        Assert.Equal(["cell2", "cell3"], Kept(0.5, 40, 40, 120, 160));
    }

    [Theory]
    [InlineData(10, 0.3, 3)]    // 0.3 x 10 is 3.0000000000000004 in floating point: still three cells, not four
    [InlineData(10, 0.25, 3)]   // 2.5 rounds up
    [InlineData(10, 1.0, 10)]
    [InlineData(10, 0.01, 1)]   // at least one
    [InlineData(1, 0.5, 1)]
    public void TheNumberKeptIsTheFractionOfTheExpressersRoundedUp(int cells, double fraction, int kept)
    {
        var values = Enumerable.Range(1, cells).Select(i => (double)i).ToList();
        double cut = MarkerClassificationService.TopFractionCut(values, fraction);
        Assert.Equal(kept, values.Count(v => v >= cut));
    }

    [Fact]
    public void AMarkerDetectedInFewCellsIsTrustedOnDetection()
    {
        // M detected in two of five cells (40%, not above the 50% gate): both keep it, whatever their intensity.
        var levels = Levels(40, 160);
        for (int i = 2; i < 5; i++)
            levels[$"cell{i}"] = new Dictionary<string, double> { ["bg1"] = 100, ["bg2"] = 100, ["bg3"] = 100 };
        var kept = MarkerClassificationService.HighExpressionGenes(levels, topFraction: 0.5, gatePrevalence: 0.5)
            .Where(kv => kv.Value.Contains("M")).Select(kv => kv.Key).OrderBy(c => c, StringComparer.Ordinal);
        Assert.Equal(["cell0", "cell1"], kept);
    }
}
