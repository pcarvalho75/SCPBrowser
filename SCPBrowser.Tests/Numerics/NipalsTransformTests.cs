using PCANipals;

namespace SCPBrowser.Tests.Numerics;

/// <summary>
/// Transforming the matrix a NIPALS PCA was fitted on gives back the fitted scores: the transform applies the centring
/// and scaling the fit recorded, scores each component from what the earlier ones left, and gives 0 where the fit did
/// (too few observed values). With and without centring, with and without missing values.
/// </summary>
public class NipalsTransformTests
{
    /// <summary>A 14 by 7 matrix with structure on two directions, and about <paramref name="missing"/> of it NaN.</summary>
    private static double[,] Matrix(double missing, int seed)
    {
        var rng = new Random(seed);
        var x = new double[14, 7];
        for (int i = 0; i < 14; i++)
        {
            double a = rng.NextDouble() * 4 - 2, b = rng.NextDouble() * 2 - 1;
            for (int j = 0; j < 7; j++)
            {
                x[i, j] = 10 + j + a * (j % 3 + 1) + b * (j % 2 == 0 ? 1 : -1) + 0.3 * rng.NextDouble();
                if (rng.NextDouble() < missing)
                    x[i, j] = double.NaN;
            }
        }
        return x;
    }

    private static void AssertReproduces(PcaResult fit, double[,] data)
    {
        var transformed = fit.Transform(data);
        Assert.Equal(fit.Scores.GetLength(0), transformed.GetLength(0));
        Assert.Equal(fit.Scores.GetLength(1), transformed.GetLength(1));
        for (int i = 0; i < transformed.GetLength(0); i++)
            for (int h = 0; h < transformed.GetLength(1); h++)
                Assert.True(Math.Abs(fit.Scores[i, h] - transformed[i, h]) <= 1e-9 * (1 + Math.Abs(fit.Scores[i, h])),
                    $"row {i}, PC{h + 1}: fitted {fit.Scores[i, h]:R}, transformed {transformed[i, h]:R}");
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public void TheCompleteTrainingMatrixGivesBackItsScores(bool center, bool scale)
    {
        var data = Matrix(0, seed: 301);

        var fit = NipalsAlgorithm.Compute(data, nComponents: 4, center: center, scale: scale);

        Assert.Equal(center, fit.WasCentered);
        AssertReproduces(fit, data);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheTrainingMatrixWithMissingValuesGivesBackItsScores(bool scale)
    {
        var data = Matrix(0.2, seed: 302);

        // Centring is forced when values are missing; the result records it.
        var fit = NipalsAlgorithm.Compute(data, nComponents: 4, center: false, scale: scale);

        Assert.True(fit.WasCentered);
        AssertReproduces(fit, data);
    }

    [Fact]
    public void ARowWithTooFewObservedValuesScoresZeroAsInTheFit()
    {
        var data = Matrix(0.1, seed: 303);
        for (int j = 1; j < data.GetLength(1); j++)
            data[5, j] = double.NaN; // one observed value, below the minimum support of 2

        var fit = NipalsAlgorithm.Compute(data, nComponents: 3, minSupportForScore: 2);

        Assert.Equal(0.0, fit.Scores[5, 0]);
        AssertReproduces(fit, data);
    }

    [Fact]
    public void ANewRowIsScoredAsTheSameRowInsideTheMatrix()
    {
        var data = Matrix(0.15, seed: 304);
        var fit = NipalsAlgorithm.Compute(data, nComponents: 3);
        var row = new double[1, data.GetLength(1)];
        for (int j = 0; j < data.GetLength(1); j++)
            row[0, j] = data[8, j];

        var alone = fit.Transform(row);

        for (int h = 0; h < 3; h++)
            Assert.Equal(fit.Scores[8, h], alone[0, h], 9);
    }
}
