using System.Diagnostics;
using PCANipals;
using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Classification;
using SCPBrowser.Tests.Infrastructure;
using Xunit.Abstractions;

namespace SCPBrowser.Tests.Numerics;

/// <summary>
/// PCA from one eigen-decomposition of the smaller-side Gram matrix gives NIPALS's components, with NIPALS's signs, so
/// the embedding does not move when the faster method replaces the iterations.
/// </summary>
public class GramPcaTests(ITestOutputHelper output)
{
    // Rows by columns with a few latent factors of clearly different strength, plus noise.
    private static double[,] Structured(int rows, int columns, int seed)
    {
        var rng = new Random(seed);
        var m = new double[rows, columns];
        double[] strength = [9, 6, 4, 2.5, 1.6, 1.0];
        var factors = strength.Select(_ => Enumerable.Range(0, rows).Select(_ => rng.NextDouble() * 2 - 1).ToArray()).ToArray();
        var weights = strength.Select(_ => Enumerable.Range(0, columns).Select(_ => rng.NextDouble() * 2 - 1).ToArray()).ToArray();
        for (int i = 0; i < rows; i++)
            for (int j = 0; j < columns; j++)
            {
                double v = 5 + 0.05 * (rng.NextDouble() - 0.5);
                for (int f = 0; f < strength.Length; f++) v += strength[f] * factors[f][i] * weights[f][j];
                m[i, j] = v;
            }
        return m;
    }

    private static PcaResult Nipals(double[,] m, int k) =>
        NipalsAlgorithm.Compute(m, nComponents: k, maxIterations: 500, tolerance: 1e-9, center: true, scale: false);

    // Largest difference of a component's scores, relative to its largest score.
    private static double RelativeDifference(PcaResult a, PcaResult b, int h)
    {
        int n = a.Scores.GetLength(0);
        double scale = 0, diff = 0;
        for (int i = 0; i < n; i++)
        {
            scale = Math.Max(scale, Math.Abs(a.Scores[i, h]));
            diff = Math.Max(diff, Math.Abs(a.Scores[i, h] - b.Scores[i, h]));
        }
        return diff / scale;
    }

    [Theory]
    [InlineData(40, 60)]
    [InlineData(60, 20)]
    public void SameComponentsAndSignsAsNipals(int rows, int columns)
    {
        var m = Structured(rows, columns, seed: rows * 100 + columns);
        var nipals = Nipals(m, 6);
        var gram = GramPca.Compute(m, 6);

        Assert.All(nipals.ComponentConverged, Assert.True);
        for (int h = 0; h < 6; h++)
        {
            Assert.True(RelativeDifference(nipals, gram, h) < 1e-6, $"PC{h + 1}: {RelativeDifference(nipals, gram, h):E2}");
            Assert.Equal(nipals.VarianceExplained[h], gram.VarianceExplained[h], 9);
            for (int j = 0; j < columns; j++)
                Assert.Equal(nipals.Loadings[j, h], gram.Loadings[j, h], 6);
        }
        Assert.Equal(nipals.Means, gram.Means);
    }

    [Fact]
    public void LanczosGivesTheLeadingEigenpairsOfAFullDecomposition()
    {
        // A positive semi-definite 600 x 600 matrix with a slowly decaying spectrum, as a Gram matrix of cells is.
        var x = Structured(600, 700, seed: 600);
        var g = new double[600, 600];
        for (int i = 0; i < 600; i++)
            for (int r = i; r < 600; r++)
            {
                double s = 0;
                for (int j = 0; j < 700; j++) s += x[i, j] * x[r, j];
                g[i, r] = g[r, i] = s;
            }
        var full = GramPca.TopEigenFull(g, 30);
        var lanczos = GramPca.TopEigenLanczos(g, 30);

        Assert.NotNull(lanczos);
        double largest = full.Values[0];
        for (int h = 0; h < 30; h++)
        {
            // Every pair is an eigenpair to 1e-10 of the largest eigenvalue, and the eigenvalues agree.
            Assert.Equal(full.Values[h], lanczos!.Value.Values[h], largest * 1e-10);
            double residual = 0;
            for (int i = 0; i < 600; i++)
            {
                double gu = 0;
                for (int r = 0; r < 600; r++) gu += g[i, r] * lanczos.Value.Vectors[r, h];
                residual += Math.Pow(gu - lanczos.Value.Values[h] * lanczos.Value.Vectors[i, h], 2);
            }
            Assert.True(Math.Sqrt(residual) < largest * 1e-10, $"eigenpair {h + 1}: residual {Math.Sqrt(residual) / largest:E1}");
        }
        // Where the eigenvalues are well apart (the six factors), the vectors are the same up to sign. Past them the
        // eigenvalues are a cluster of noise, where any vector of the cluster is as good and both methods differ by
        // about residual over gap.
        for (int h = 0; h < 6; h++)
        {
            double dot = 0;
            for (int i = 0; i < 600; i++) dot += full.Vectors[i, h] * lanczos!.Value.Vectors[i, h];
            Assert.True(Math.Abs(Math.Abs(dot) - 1) < 1e-10, $"eigenvector {h + 1}: |cos| = {Math.Abs(dot):R}");
        }
    }

    [Fact]
    public void LargeMatricesTakeTheLanczosPathAndStillMatchNipals()
    {
        var m = Structured(500, 450, seed: 500);
        Assert.True(Math.Min(500, 450) > GramPca.FullDecompositionLimit);
        var nipals = Nipals(m, 6);
        var gram = GramPca.Compute(m, 6);
        for (int h = 0; h < 6; h++)
            Assert.True(RelativeDifference(nipals, gram, h) < 1e-6, $"PC{h + 1}: {RelativeDifference(nipals, gram, h):E2}");
    }

    // Rows by columns with column c holding +a at row 2c and -a at row 2c + 1 (a from amplitudes), zeros elsewhere: the
    // columns are centred and orthogonal, so the nonzero eigenvalues are 2 a squared, as many times as an amplitude recurs.
    private static double[,] Pairs(int rows, int columns, double[] amplitudes)
    {
        var m = new double[rows, columns];
        for (int c = 0; c < amplitudes.Length; c++)
        {
            m[2 * c, c] = amplitudes[c];
            m[2 * c + 1, c] = -amplitudes[c];
        }
        return m;
    }

    private static void AssertShares(PcaResult r, double total, params double[] eigenvalues)
    {
        Assert.Equal(eigenvalues.Length, r.VarianceExplained.Length);
        for (int h = 0; h < eigenvalues.Length; h++)
            Assert.Equal(eigenvalues[h] / total, r.VarianceExplained[h], 12);
    }

    [Fact]
    public void FourPairedColumnsWithARepeatedLeadingEigenvalue()
    {
        // 402 rows by 401 columns, centred, the first four columns holding pairs of amplitude 2, 2, 1.5 and 1: Xt X has
        // diagonal 8, 8, 4.5, 2, 0, ... on the large (Lanczos) path. Two components: 8 and 8, each 35.56% of 22.5.
        var m = Pairs(402, 401, [2, 2, 1.5, 1]);
        Assert.True(401 > GramPca.FullDecompositionLimit);
        AssertShares(GramPca.Compute(m, 2), 22.5, 8, 8);
        AssertShares(GramPca.Compute(m, 3), 22.5, 8, 8, 4.5);
        Assert.Equal(0.3556, GramPca.Compute(m, 2).VarianceExplained[1], 4);

        // Lanczos itself finds both 8s (not the full decomposition behind it).
        var lanczos = GramPca.TopEigenLanczos(XtX(m), 2);
        Assert.NotNull(lanczos);
        Assert.Equal([8.0, 8.0], lanczos!.Value.Values.Select(v => Math.Round(v, 9)));
    }

    [Fact]
    public void ARepeatedValueStraddlingTheLastComponent()
    {
        // Eigenvalues 9, 5, 5, 3: with two components the second is one of the two equal 5s, with three both are there.
        var m = Pairs(402, 401, [Math.Sqrt(4.5), Math.Sqrt(2.5), Math.Sqrt(2.5), Math.Sqrt(1.5)]);
        AssertShares(GramPca.Compute(m, 2), 22, 9, 5);
        AssertShares(GramPca.Compute(m, 3), 22, 9, 5, 5);
        AssertShares(GramPca.Compute(m, 4), 22, 9, 5, 5, 3);
        var lanczos = GramPca.TopEigenLanczos(XtX(m), 3);
        Assert.NotNull(lanczos);
        Assert.Equal([9.0, 5.0, 5.0], lanczos!.Value.Values.Select(v => Math.Round(v, 9)));
    }

    [Fact]
    public void RepeatedEigenvaluesOnTheRunsSideGramMatrix()
    {
        // 402 rows by 403 columns: the 402 x 402 X Xt matrix goes the Lanczos way and holds the same 8, 8, 4.5, 2.
        var m = Pairs(402, 403, [2, 2, 1.5, 1]);
        AssertShares(GramPca.Compute(m, 2), 22.5, 8, 8);
        var full = GramPca.TopEigenFull(XtX(m), 4);
        Assert.Equal([8, 8, 4.5, 2], full.Values.Select(v => Math.Round(v, 9)));
    }

    private static double[,] XtX(double[,] m)
    {
        int n = m.GetLength(0), p = m.GetLength(1);
        var c = new double[p, p];
        for (int a = 0; a < p; a++)
            for (int b = 0; b < p; b++)
            {
                double s = 0;
                for (int i = 0; i < n; i++) s += m[i, a] * m[i, b];
                c[a, b] = s;
            }
        return c;
    }

    [Fact]
    public void AMatrixWithGapsIsNotComplete()
    {
        var m = Structured(5, 4, seed: 1);
        Assert.True(GramPca.IsComplete(m));
        m[2, 3] = double.NaN;
        Assert.False(GramPca.IsComplete(m));
        Assert.Throws<ArgumentException>(() => GramPca.Compute(m, 2));
    }

    [Fact]
    public void TheEngineComputesItsPcaThisWay()
    {
        // The engine's PCA input is complete (missing values are filled), so with Fast PCA its result is the Gram one: a
        // new project's, and a stored project's once the user turns the setting on. A stored project keeps NIPALS.
        var data = Plot.SyntheticProject.Create(30, 40, seed: 77);
        string? warning = null;
        PcaResult Pca(DimensionReductionSettings settings, out double[,] input)
        {
            var engine = new EmbeddingEngine(new ScatterPlotOptions { DimRedSettings = settings }, null, false);
            input = engine.PreparePcaInput(data, out _, out _);
            engine.ComputePca(data);
            warning = engine.PcaConvergenceWarning;
            return engine.PcaResult!;
        }
        void AssertGram(PcaResult result, double[,] input)
        {
            Assert.Null(warning);
            var expected = GramPca.Compute(input, result.Scores.GetLength(1));
            Assert.All(result.Iterations, i => Assert.Equal(0, i));
            for (int i = 0; i < 30; i++)
                for (int h = 0; h < expected.Scores.GetLength(1); h++)
                    Assert.Equal(expected.Scores[i, h], result.Scores[i, h]);
        }

        var stored = Pca(DimensionReductionSettings.CreateDefaults(), out _);
        Assert.Contains(stored.Iterations, i => i > 0);

        var fresh = Pca(DimensionReductionSettings.NewProjectDefaults(), out var freshInput);
        AssertGram(fresh, freshInput);

        var turnedOn = DimensionReductionSettings.CreateDefaults();
        turnedOn.FastPca = true;
        var storedFast = Pca(turnedOn, out var storedInput);
        AssertGram(storedFast, storedInput);
    }

    [Fact]
    public void FastPcaIsOnForNewProjectsOnlyAndTravelsWithTheSettings()
    {
        Assert.False(DimensionReductionSettings.CreateDefaults().FastPca);
        Assert.True(DimensionReductionSettings.NewProjectDefaults().FastPca);
        var copy = DimensionReductionSettings.NewProjectDefaults().Clone();
        Assert.True(copy.FastPca);
        copy.FastPca = false;
        Assert.True(DimensionReductionSettings.NewProjectDefaults().DiffersFrom(copy));
    }

    // How far loading p is from an eigenvector of the centred matrix's Xt X: |Xt X p - lambda p| / lambda, lambda = |X p|^2.
    private static double EigenResidual(double[,] m, double[] means, PcaResult r, int h)
    {
        int n = m.GetLength(0), p = m.GetLength(1);
        var t = new double[n];
        for (int i = 0; i < n; i++)
        {
            double s = 0;
            for (int j = 0; j < p; j++) s += (m[i, j] - means[j]) * r.Loadings[j, h];
            t[i] = s;
        }
        double lambda = t.Sum(v => v * v), worst = 0;
        for (int j = 0; j < p; j++)
        {
            double s = 0;
            for (int i = 0; i < n; i++) s += (m[i, j] - means[j]) * t[i];
            worst += (s - lambda * r.Loadings[j, h]) * (s - lambda * r.Loadings[j, h]);
        }
        return Math.Sqrt(worst) / lambda;
    }

    // Share of a NIPALS component's scores that lies in the span of the Gram components whose eigenvalues are within 1%
    // of its own: near-equal eigenvalues have no single eigenvector, only a shared subspace, which both methods must find.
    private static double CapturedByCluster(PcaResult nipals, PcaResult gram, int h)
    {
        int n = nipals.Scores.GetLength(0), k = gram.Scores.GetLength(1);
        double lambda = gram.VarianceExplained[h];
        var cluster = Enumerable.Range(0, k).Where(c => Math.Abs(gram.VarianceExplained[c] - lambda) <= 0.01 * lambda).ToList();
        double total = 0, captured = 0;
        for (int i = 0; i < n; i++) total += nipals.Scores[i, h] * nipals.Scores[i, h];
        foreach (int c in cluster)
        {
            double dot = 0, norm = 0;
            for (int i = 0; i < n; i++) { dot += nipals.Scores[i, h] * gram.Scores[i, c]; norm += gram.Scores[i, c] * gram.Scores[i, c]; }
            captured += dot * dot / norm;
        }
        return captured / total;
    }

    /// <summary>GroundTruth2's PCA input with its stored settings, NIPALS against Gram: scores to 1e-6 and the time of each.</summary>
    [BenchmarkFact]
    [Trait(TestCategory.Name, TestCategory.Slow)]
    public async Task GroundTruth2ScoresMatchNipals()
    {
        string copy = Path.Combine(TestData.NewScratchFolder("gram-gt2"), "project.db");
        File.Copy(TestData.RequireFile("groundtruth2", "project.db"), copy);
        var settings = await DimensionReductionSettings.LoadAsync(new ProjectDatabaseService(copy));
        var engine = new EmbeddingEngine(new ScatterPlotOptions { DimRedSettings = settings }, null, false);
        var input = engine.PreparePcaInput(GroundTruth2.Data, out var proteins, out var runs);
        int k = Math.Min(settings.NumPcaComponents, Math.Min(runs.Count - 1, proteins.Count - 1));

        var watch = Stopwatch.StartNew();
        var nipals = Nipals(input, k);
        long nipalsMs = watch.ElapsedMilliseconds;
        watch.Restart();
        var gram = GramPca.Compute(input, k);
        long gramMs = watch.ElapsedMilliseconds;
        output.WriteLine($"GroundTruth2 {runs.Count} x {proteins.Count}, {k} components: NIPALS {nipalsMs} ms, Gram {gramMs} ms");

        int used = Math.Min(settings.NumPcsForUmap, k);
        for (int h = 0; h < k; h++)
        {
            double d = RelativeDifference(nipals, gram, h);
            output.WriteLine($"PC{h + 1}: NIPALS {(nipals.ComponentConverged[h] ? "converged" : "did not converge")} in {nipals.Iterations[h]} iterations, " +
                             $"relative score difference {d:E2}, variance {nipals.VarianceExplained[h]:P3} / {gram.VarianceExplained[h]:P3}, " +
                             $"eigen residual NIPALS {EigenResidual(input, nipals.Means, nipals, h):E1} / Gram {EigenResidual(input, gram.Means, gram, h):E1}");
        }
        // Every Gram component is an eigenvector to rounding. Wherever NIPALS reached an eigenvector too (its own residual
        // under 1e-8; its convergence flag is not enough, it stops on a small change between iterations), the scores agree
        // to 1e-6 with the same sign.
        for (int h = 0; h < k; h++)
        {
            Assert.True(EigenResidual(input, gram.Means, gram, h) < 1e-8, $"PC{h + 1} of Gram is not an eigenvector");
            if (EigenResidual(input, nipals.Means, nipals, h) < 1e-8)
                Assert.True(RelativeDifference(nipals, gram, h) < 1e-6, $"PC{h + 1}");
        }
        Assert.All(Enumerable.Range(0, Math.Min(used, 19)), h => Assert.True(EigenResidual(input, nipals.Means, nipals, h) < 1e-8, $"NIPALS PC{h + 1}"));

        // The size of the generated large project: 3,000 cells by 4,300 proteins left after the 20% floor.
        var large = Structured(3000, 4300, seed: 3000);
        watch.Restart();
        var largeGram = GramPca.Compute(large, 30);
        output.WriteLine($"3,000 x 4,300 matrix, 30 components: Gram {watch.ElapsedMilliseconds} ms (NIPALS took 1,223,141 ms on the generated project's PCA input)");
        Assert.Equal(30, largeGram.Scores.GetLength(1));
    }

    /// <summary>
    /// The generated project of 3,000 cells by 5,000 proteins: its PCA input as a new project computes it, NIPALS against
    /// Gram, scores and times. NIPALS takes about twenty minutes here, so this runs only on request.
    /// </summary>
    [BenchmarkFact]
    [Trait(TestCategory.Name, TestCategory.Slow)]
    public async Task GeneratedProjectScoresMatchNipals()
    {
        string folder = TestData.NewScratchFolder("gram-large");
        var (project, _) = await Scenarios.LargeProject.CreateAsync(folder);
        var data = await new ParquetDataService(project).LoadParquetFileAsync(Path.Combine(folder, "imports", "report.parquet"), Views.SyntheticReport.Mapping);
        var settings = await DimensionReductionSettings.LoadAsync(new ProjectDatabaseService(project));
        var engine = new EmbeddingEngine(new ScatterPlotOptions { DimRedSettings = settings }, null, false);
        var input = engine.PreparePcaInput(data, out var proteins, out var runs);
        int k = Math.Min(settings.NumPcaComponents, Math.Min(runs.Count - 1, proteins.Count - 1));

        var watch = Stopwatch.StartNew();
        var gram = GramPca.Compute(input, k);
        long gramMs = watch.ElapsedMilliseconds;
        watch.Restart();
        var nipals = Nipals(input, k);
        long nipalsMs = watch.ElapsedMilliseconds;
        output.WriteLine($"generated project {runs.Count} x {proteins.Count}, {k} components: NIPALS {nipalsMs} ms, Gram {gramMs} ms");
        for (int h = 0; h < k; h++)
            output.WriteLine($"PC{h + 1}: NIPALS {(nipals.ComponentConverged[h] ? "converged" : "did not converge")} in {nipals.Iterations[h]} iterations, " +
                             $"relative score difference {RelativeDifference(nipals, gram, h):E2}, variance {nipals.VarianceExplained[h]:P3} / {gram.VarianceExplained[h]:P3}, " +
                             $"eigen residual NIPALS {EigenResidual(input, nipals.Means, nipals, h):E1} / Gram {EigenResidual(input, gram.Means, gram, h):E1}");

        // Every Gram component is an eigenvector to rounding; where NIPALS reached one too, the scores agree to 1e-6. Where
        // eigenvalues are near-equal, NIPALS's component lies in the subspace of the Gram components of that cluster up to
        // NIPALS's own error.
        for (int h = 0; h < k; h++)
        {
            double nipalsResidual = EigenResidual(input, nipals.Means, nipals, h);
            output.WriteLine($"PC{h + 1}: share of NIPALS's scores inside the Gram cluster within 1% of its eigenvalue {CapturedByCluster(nipals, gram, h):F6}");
            Assert.True(EigenResidual(input, gram.Means, gram, h) < 1e-8, $"PC{h + 1} of Gram is not an eigenvector");
            if (nipalsResidual < 1e-8)
                Assert.True(RelativeDifference(nipals, gram, h) < 1e-6, $"PC{h + 1}");
        }
        for (int h = 0; h < 4; h++)
            Assert.True(CapturedByCluster(nipals, gram, h) > 0.999, $"PC{h + 1}");
    }

    /// <summary>The generated project's PCA input: how long the Gram PCA takes and whether its components are eigenvectors.</summary>
    [BenchmarkFact]
    [Trait(TestCategory.Name, TestCategory.Slow)]
    public async Task GeneratedProjectGramTime()
    {
        string folder = TestData.NewScratchFolder("gram-large-time");
        var (project, _) = await Scenarios.LargeProject.CreateAsync(folder);
        var data = await new ParquetDataService(project).LoadParquetFileAsync(Path.Combine(folder, "imports", "report.parquet"), Views.SyntheticReport.Mapping);
        var settings = await DimensionReductionSettings.LoadAsync(new ProjectDatabaseService(project));
        var input = new EmbeddingEngine(new ScatterPlotOptions { DimRedSettings = settings }, null, false).PreparePcaInput(data, out var proteins, out var runs);
        var watch = Stopwatch.StartNew();
        var gram = GramPca.Compute(input, 30);
        output.WriteLine($"generated project {runs.Count} x {proteins.Count}: Gram {watch.ElapsedMilliseconds} ms");
        double worst = Enumerable.Range(0, 30).Max(h => EigenResidual(input, gram.Means, gram, h));
        output.WriteLine($"largest eigen residual {worst:E1}");
        Assert.True(worst < 1e-8);

        // The same Gram matrix decomposed in full (the path NIPALS was compared against) and by Lanczos (the path taken).
        int n = input.GetLength(0), p = input.GetLength(1);
        var x = new double[n, p];
        for (int i = 0; i < n; i++)
            for (int j = 0; j < p; j++)
                x[i, j] = input[i, j] - gram.Means[j];
        var g = new double[n, n];
        Parallel.For(0, n, i =>
        {
            for (int r = i; r < n; r++)
            {
                double s = 0;
                for (int j = 0; j < p; j++) s += x[i, j] * x[r, j];
                g[i, r] = s;
            }
        });
        for (int i = 0; i < n; i++)
            for (int r = 0; r < i; r++)
                g[i, r] = g[r, i];
        watch.Restart();
        var lanczos = GramPca.TopEigenLanczos(g, 30);
        long lanczosMs = watch.ElapsedMilliseconds;
        watch.Restart();
        var full = GramPca.TopEigenFull(g, 30);
        long fullMs = watch.ElapsedMilliseconds;
        Assert.NotNull(lanczos);
        output.WriteLine($"eigenpairs of the {n} x {n} Gram matrix: Lanczos {lanczosMs} ms, full decomposition {fullMs} ms");
        for (int h = 0; h < 30; h++)
        {
            double dot = 0;
            for (int i = 0; i < n; i++) dot += full.Vectors[i, h] * lanczos!.Value.Vectors[i, h];
            output.WriteLine($"PC{h + 1}: eigenvalue {full.Values[h]:E6} / {lanczos!.Value.Values[h]:E6}, |cos| between the vectors 1 - {1 - Math.Abs(dot):E1}");
            Assert.Equal(full.Values[h], lanczos.Value.Values[h], full.Values[0] * 1e-10);
        }
    }
}
