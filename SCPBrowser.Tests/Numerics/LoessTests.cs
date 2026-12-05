using System.Diagnostics;
using SCPBrowser.Services;
using SCPBrowser.Tests.Classification;
using SCPBrowser.Tests.Infrastructure;
using Xunit.Abstractions;

namespace SCPBrowser.Tests.Numerics;

/// <summary>
/// The LOESS of the highly variable protein ranking reads each window outward from a single sort instead of sorting
/// every point by distance for every fit. It must give the same fit to the bit, so the ranking cannot move.
/// </summary>
public class LoessTests(ITestOutputHelper output)
{
    /// <summary>The fit as it was: every point sorted by distance for every fit. Kept verbatim as the reference.</summary>
    private static class FullSortLoess
    {
            public static double[] FitLoess(double[] x, double[] y, double span)
            {
                int n = x.Length;

                // Need minimum points for quadratic fit
                if (n < 5)
                    return (double[])y.Clone();

                // Calculate window size, ensuring it's within valid bounds
                int windowSize = (int)(span * n);
                windowSize = Math.Max(3, windowSize);   // At least 3 points for quadratic fit
                windowSize = Math.Min(windowSize, n);   // At most n points (prevents IndexOutOfRange)

                var fitted = new double[n];
                var indices = Enumerable.Range(0, n).ToArray();

                for (int i = 0; i < n; i++)
                {
                    double xi = x[i];

                    // Find k nearest neighbors by x distance
                    var nearestIndices = indices
                        .Select(j => new { Index = j, Dist = Math.Abs(x[j] - xi) })
                        .OrderBy(p => p.Dist)
                        .Take(windowSize)
                        .ToList();

                    int actualK = nearestIndices.Count;

                    // Safety: need at least 3 points for quadratic fit
                    if (actualK < 3)
                    {
                        fitted[i] = y[i];
                        continue;
                    }

                    // Maximum distance for weight calculation
                    double maxDist = nearestIndices.Last().Dist;
                    if (maxDist < 1e-10) maxDist = 1.0;

                    // Extract local data and weights
                    var x_local = new double[actualK];
                    var y_local = new double[actualK];
                    var w_local = new double[actualK];

                    for (int k = 0; k < actualK; k++)
                    {
                        int idx = nearestIndices[k].Index;
                        x_local[k] = x[idx];
                        y_local[k] = y[idx];
                        w_local[k] = TricubeWeight(nearestIndices[k].Dist / maxDist);
                    }

                    fitted[i] = WeightedLocalRegression(xi, x_local, y_local, w_local);

                }

                return fitted;
            }

            /// <summary>
            /// Weighted local polynomial regression (degree 2 = quadratic).
            /// Solves the weighted least squares problem using Cramer's rule.
            /// </summary>
            private static double WeightedLocalRegression(double xi, double[] x, double[] y, double[] w, int count = -1)
            {
                // Build weighted normal equations for quadratic fit: y = a + b*x + c*x²
                // Matrix form: (X'WX)β = X'Wy

                int n = count > 0 ? count : x.Length;
                double sumW = 0, sumWX = 0, sumWX2 = 0, sumWX3 = 0, sumWX4 = 0;
                double sumWY = 0, sumWXY = 0, sumWX2Y = 0;

                for (int i = 0; i < n; i++)
                {
                    double wi = w[i];
                    double xi_val = x[i];
                    double yi = y[i];
                    double xi2 = xi_val * xi_val;

                    sumW += wi;
                    sumWX += wi * xi_val;
                    sumWX2 += wi * xi2;
                    sumWX3 += wi * xi2 * xi_val;
                    sumWX4 += wi * xi2 * xi2;
                    sumWY += wi * yi;
                    sumWXY += wi * xi_val * yi;
                    sumWX2Y += wi * xi2 * yi;
                }

                // Normal equations matrix
                double[,] A = {
                    { sumW,   sumWX,  sumWX2 },
                    { sumWX,  sumWX2, sumWX3 },
                    { sumWX2, sumWX3, sumWX4 }
                };
                double[] B = { sumWY, sumWXY, sumWX2Y };

                double det = Determinant3x3(A);

                // If matrix is singular (collinear points), fall back to weighted mean
                if (Math.Abs(det) < 1e-10)
                {
                    return sumW > 0 ? sumWY / sumW : 0;
                }

                // Solve using Cramer's rule
                double a = Determinant3x3(ReplaceColumn(A, B, 0)) / det;
                double b = Determinant3x3(ReplaceColumn(A, B, 1)) / det;
                double c = Determinant3x3(ReplaceColumn(A, B, 2)) / det;

                return a + b * xi + c * xi * xi;
            }

            /// <summary>
            /// Tricube weight function: w(u) = (1 - |u|³)³ for |u| &lt; 1, else 0
            /// </summary>
            private static double TricubeWeight(double u)
            {
                if (u >= 1.0) return 0.0;
                double t = 1.0 - u * u * u;
                return t * t * t;
            }



            /// <summary>
            /// Calculates the determinant of a 3x3 matrix using the rule of Sarrus.
            /// </summary>
            private static double Determinant3x3(double[,] m)
            {
                return m[0, 0] * (m[1, 1] * m[2, 2] - m[1, 2] * m[2, 1])
                     - m[0, 1] * (m[1, 0] * m[2, 2] - m[1, 2] * m[2, 0])
                     + m[0, 2] * (m[1, 0] * m[2, 1] - m[1, 1] * m[2, 0]);
            }

            /// <summary>
            /// Creates a copy of matrix with one column replaced (for Cramer's rule).
            /// </summary>
            private static double[,] ReplaceColumn(double[,] m, double[] col, int colIndex)
            {
                var result = (double[,])m.Clone();
                result[0, colIndex] = col[0];
                result[1, colIndex] = col[1];
                result[2, colIndex] = col[2];
                return result;
            }
    }

    private static void AssertSameBits(double[] expected, double[] actual)
    {
        Assert.Equal(expected.Length, actual.Length);
        for (int i = 0; i < expected.Length; i++)
            Assert.True(BitConverter.DoubleToInt64Bits(expected[i]) == BitConverter.DoubleToInt64Bits(actual[i]),
                $"point {i}: {expected[i]:R} before, {actual[i]:R} now");
    }

    [Theory]
    [InlineData(0.3)]
    [InlineData(0.1)]
    [InlineData(0.75)]
    [InlineData(1.0)]
    public void SameFitToTheBitWithTiesAndRepeatedX(double span)
    {
        var rng = new Random(303);
        const int n = 700;
        var x = new double[n];
        var y = new double[n];
        for (int i = 0; i < n; i++)
        {
            // Repeated values, and values placed symmetrically around others so distances tie across both sides.
            x[i] = i % 7 == 0 ? 3.0 : i % 11 == 0 ? Math.Round(2 + 2 * rng.NextDouble(), 1) : 2 + 2 * rng.NextDouble();
            y[i] = 1.5 * x[i] - 0.2 * x[i] * x[i] + 0.3 * rng.NextDouble();
        }
        x[5] = 2.5; x[6] = 3.5; x[8] = 2.9; x[9] = 3.1; // equal distance to 3.0 on both sides

        AssertSameBits(FullSortLoess.FitLoess(x, y, span), Loess.Fit(x, y, span));
    }

    [Fact]
    public void SameFitForTinyInputs()
    {
        foreach (int n in new[] { 3, 5, 6, 9, 12 })
        {
            var x = Enumerable.Range(0, n).Select(i => (double)(i % 3)).ToArray();
            var y = Enumerable.Range(0, n).Select(i => 0.1 * i * i).ToArray();
            AssertSameBits(FullSortLoess.FitLoess(x, y, 0.3), Loess.Fit(x, y, 0.3));
        }
    }

    // The ranking's LOESS input on GroundTruth2: log10 mean against log10 variance of the proteins the ranking scores,
    // in the order the service fits them.
    private static (double[] X, double[] Y, List<HvpResult> Scored) GroundTruth2Trend()
    {
        var matrix = GroundTruth2.Data.ProteinQuantMatrix;
        var results = new HighlyVariableProteinsService().FindHighlyVariableProteins(
            matrix, nTopProteins: 2000, loessSpan: 0.3, minDetectionRate: 0.05, minAbsoluteDetections: 20);
        var byId = results.ToDictionary(r => r.ProteinId);
        var scored = matrix.Keys.Select(k => byId[k]).Where(r => r.IsScored).ToList();
        return (scored.Select(r => Math.Log10(r.Mean)).ToArray(), scored.Select(r => Math.Log10(r.Variance)).ToArray(), scored);
    }

    [DataFact]
    public void GroundTruth2RankingKeepsItsExpectedVariancesAndRanks()
    {
        var (x, y, scored) = GroundTruth2Trend();
        // The reference fit is the slow one; a quarter of the proteins in input order keeps this test short while
        // reading real values with their real ties.
        int n = x.Length / 4;
        var xs = x.Take(n).ToArray();
        var ys = y.Take(n).ToArray();
        AssertSameBits(FullSortLoess.FitLoess(xs, ys, 0.3), Loess.Fit(xs, ys, 0.3));
        output.WriteLine($"{n} of {x.Length} scored GroundTruth2 proteins fitted to the same bits");

        // The ranking itself reads the new fit: its expected variances are 10 to the fitted values.
        var fitted = Loess.Fit(x, y, 0.3);
        for (int i = 0; i < scored.Count; i++)
            Assert.Equal(BitConverter.DoubleToInt64Bits(Math.Pow(10, fitted[i])), BitConverter.DoubleToInt64Bits(scored[i].VarianceExpected));
    }

    [BenchmarkFact]
    [Trait(TestCategory.Name, TestCategory.Slow)]
    public void GroundTruth2WholeFitAndTimesBeforeAndAfter()
    {
        var (x, y, _) = GroundTruth2Trend();
        var watch = Stopwatch.StartNew();
        var before = FullSortLoess.FitLoess(x, y, 0.3);
        long beforeMs = watch.ElapsedMilliseconds;
        watch.Restart();
        var after = Loess.Fit(x, y, 0.3);
        long afterMs = watch.ElapsedMilliseconds;
        AssertSameBits(before, after);
        output.WriteLine($"GroundTruth2, {x.Length} scored proteins: full sort {beforeMs} ms, one sort {afterMs} ms, same bits");

        foreach (int n in new[] { 2500, 5000 })
        {
            var rng = new Random(n);
            var xs = Enumerable.Range(0, n).Select(_ => 4 + 4 * rng.NextDouble()).ToArray();
            var ys = xs.Select(v => 2 * v - 1 + rng.NextDouble()).ToArray();
            watch.Restart();
            var b = FullSortLoess.FitLoess(xs, ys, 0.3);
            beforeMs = watch.ElapsedMilliseconds;
            watch.Restart();
            var a = Loess.Fit(xs, ys, 0.3);
            afterMs = watch.ElapsedMilliseconds;
            AssertSameBits(b, a);
            output.WriteLine($"{n} proteins: full sort {beforeMs} ms, one sort {afterMs} ms, same bits");
        }

        // The whole ranking on a generated project of 3,000 runs by 5,000 proteins, every value measured.
        var generator = new Random(3000);
        var runs = Enumerable.Range(0, 3000).Select(r => $"run{r:D4}").ToArray();
        var matrix = new Dictionary<string, Dictionary<string, double>>();
        for (int p = 0; p < 5000; p++)
        {
            double level = Math.Pow(2, 8 + 12 * generator.NextDouble());
            var row = new Dictionary<string, double>(runs.Length);
            foreach (var run in runs)
                row[run] = level * (0.5 + generator.NextDouble());
            matrix[$"P{p:D4}"] = row;
        }
        watch.Restart();
        var ranked = new HighlyVariableProteinsService().FindHighlyVariableProteins(
            matrix, nTopProteins: 2000, loessSpan: 0.3, minDetectionRate: 0.05, minAbsoluteDetections: 20);
        output.WriteLine($"3,000 runs by 5,000 proteins: whole HVP ranking {watch.ElapsedMilliseconds} ms with the one-sort fit ({ranked.Count(h => h.IsScored)} proteins scored)");
    }
}
