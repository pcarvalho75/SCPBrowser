using MathNet.Numerics.Distributions;
using MathNet.Numerics.Statistics;
using TransmutationLearning;

namespace SCPBrowser.Tests.Transmutation;

/// <summary>The numbers behind the choice of the markers, against another library or a rule written out in the test.</summary>
public class MarkerStatisticsTests
{
    [Fact]
    public void SpearmanOverSharedCellsAgreesWithMathNet()
    {
        var random = new Random(8);
        for (int trial = 0; trial < 200; trial++)
        {
            // Whole numbers give ties; three values in ten are missing.
            double[] Draw() => Enumerable.Range(0, 30).Select(_ => random.NextDouble() < 0.3 ? double.NaN : random.Next(12)).ToArray();
            double[] x = Draw(), y = Draw();
            var shared = Enumerable.Range(0, 30).Where(i => !double.IsNaN(x[i]) && !double.IsNaN(y[i])).ToList();

            double expected = Correlation.Spearman(shared.Select(i => x[i]), shared.Select(i => y[i]));

            Assert.Equal(expected, StatisticsHelper.Spearman(new RankedValues(x), new RankedValues(y), minShared: 5), 10);
        }
    }

    [Fact]
    public void SpearmanIsZeroWithTooFewSharedCellsOrWithoutVariation()
    {
        var rising = new RankedValues([1, 2, 3, 4, double.NaN]);
        Assert.Equal(0, StatisticsHelper.Spearman(rising, rising, minShared: 5));
        Assert.Equal(1, StatisticsHelper.Spearman(rising, rising, minShared: 4), 12);
        Assert.Equal(0, StatisticsHelper.Spearman(rising, new RankedValues([7, 7, 7, 7, 7]), minShared: 4));
    }

    [Fact]
    public void AStrongPValueIsATinyNumberAndNotZero()
    {
        // With 2 degrees of freedom the tail is exp(-x/2); with 1 and x = 100, R gives pchisq(100, 1, lower = FALSE) = 1.52397e-23.
        foreach (double x in new[] { 0.5, 3, 80, 400, 1300 })
            Assert.Equal(1, StatisticsHelper.ChiSquaredPValue(x, 2) / Math.Exp(-x / 2), 6);
        Assert.Equal(1.52397, StatisticsHelper.ChiSquaredPValue(100, 1) * 1e23, 4);
        Assert.Equal(1, StatisticsHelper.ChiSquaredPValue(0, 3));
    }

    [Fact]
    public void KruskalWallisHoldsForMoreCellsThanTheSquareRootOfAnInteger()
    {
        // 50,000 values: the number of cells times itself no longer fits 32 bits.
        var random = new Random(2);
        var groups = Enumerable.Range(0, 2).Select(_ => Enumerable.Range(0, 25_000).Select(_ => random.NextDouble()).ToList()).ToList();

        var (h, p) = StatisticsHelper.KruskalWallisTest(groups);

        Assert.InRange(h, 0, 10);
        Assert.InRange(p, 0.001, 1);
    }

    [Theory]
    [InlineData(8, 10, 12, 40)]
    [InlineData(3, 10, 12, 40)]
    [InlineData(20, 20, 20, 400)]
    [InlineData(5, 30, 35, 40)]
    public void FishersTestIsTheTailOfTheHypergeometricDistribution(int inType, int cellsOfType, int detected, int cells)
    {
        double expected = Enumerable.Range(inType, cellsOfType - inType + 1).Where(k => k <= detected)
            .Sum(k => Hypergeometric.PMF(cells, cellsOfType, detected, k));

        Assert.Equal(1, StatisticsHelper.FisherMoreOften(inType, cellsOfType, detected, cells) / expected, 6);
    }
}
