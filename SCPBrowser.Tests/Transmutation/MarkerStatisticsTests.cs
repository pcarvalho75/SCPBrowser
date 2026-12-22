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
}
