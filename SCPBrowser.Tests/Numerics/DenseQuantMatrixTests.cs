using System.Diagnostics;
using System.Security.Cryptography;
using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Classification;
using SCPBrowser.Tests.Infrastructure;
using Xunit.Abstractions;

namespace SCPBrowser.Tests.Numerics;

/// <summary>
/// The PCA input is read from a dense proteins-by-runs view of the data instead of two dictionary lookups per value:
/// the view holds exactly the data's values, and the PCA input built through it is the same to the bit. Run alone: a test
/// running at the same time may clear the views (ScatterPlotControl.InvalidateCaches), and these tests check when one is built.
/// </summary>
[Collection(RunsAloneCollection.Name)]
public class DenseQuantMatrixTests(ITestOutputHelper output)
{
    // 50 runs by 80 proteins, each value present with a probability that falls with the protein index.
    private static ProteomicsData Sparse(int seed)
    {
        var rng = new Random(seed);
        var data = new ProteomicsData();
        for (int i = 0; i < 50; i++)
        {
            string run = $"run{i:D2}";
            data.RawFileNames.Add(run);
            data.ProteinCountPerFile[run] = 0;
        }
        for (int p = 0; p < 80; p++)
        {
            var row = new Dictionary<string, double>();
            foreach (var run in data.RawFileNames)
                if (rng.NextDouble() < 0.95 - 0.8 * p / 80.0)
                {
                    row[run] = Math.Exp(8 + 6 * rng.NextDouble());
                    data.ProteinCountPerFile[run]++;
                }
            data.ProteinQuantMatrix[$"P{p:D2}"] = row;
        }
        data.TotalRawFiles = 50;
        return data;
    }

    [Fact]
    public void TheViewHoldsEveryValueOfTheDataAndIsBuiltOncePerDataObject()
    {
        var data = Sparse(31);
        var dense = DenseQuantMatrix.Of(data);

        Assert.Same(dense, DenseQuantMatrix.Of(data));
        Assert.NotSame(dense, DenseQuantMatrix.Of(Sparse(31)));
        Assert.Equal(data.RawFileNames, dense.Runs);
        Assert.Equal(data.ProteinQuantMatrix.Keys, dense.Proteins);
        foreach (var (protein, row) in data.ProteinQuantMatrix)
            foreach (var run in data.RawFileNames)
            {
                int p = dense.ProteinIndex[protein], r = dense.RunIndex[run];
                bool held = row.TryGetValue(run, out double expected);
                Assert.Equal(held, dense.TryGet(p, r, out double value));
                if (held)
                    Assert.Equal(BitConverter.DoubleToInt64Bits(expected), BitConverter.DoubleToInt64Bits(value));
                else
                    Assert.True(double.IsNaN(dense[p, r]));
            }
    }

    [Fact]
    public void AViewIsBuiltAgainOnceTheEngineIsToldTheDataChangedInPlace()
    {
        var data = Sparse(33);
        var before = DenseQuantMatrix.Of(data);
        string run = data.ProteinQuantMatrix["P00"].Keys.First();
        data.ProteinQuantMatrix["P00"][run] *= 50;

        EmbeddingEngine.ForgetContentKeys();
        var after = DenseQuantMatrix.Of(data);
        Assert.NotSame(before, after);
        Assert.True(after.TryGet(after.ProteinIndex["P00"], after.RunIndex[run], out double value));
        Assert.Equal(data.ProteinQuantMatrix["P00"][run], value);
    }

    // The PCA input of these settings written out from the dictionaries: proteins measured in at least the floor's share
    // of the runs, in the data's order, log2(value times the cell's scale plus 1) where measured and 0 elsewhere.
    private static double[,] FromDictionaries(ProteomicsData data, double floor, bool totalIntensity, out List<string> proteins)
    {
        var runs = data.RawFileNames;
        int need = (int)Math.Ceiling(floor * runs.Count);
        proteins = data.ProteinQuantMatrix.Where(kv => kv.Value.Count(v => v.Value > 0) >= need).Select(kv => kv.Key).ToList();
        var scale = Enumerable.Repeat(1.0, runs.Count).ToArray();
        if (totalIntensity)
        {
            var totals = new double[runs.Count];
            for (int i = 0; i < runs.Count; i++)
                foreach (var protein in proteins)
                    if (data.ProteinQuantMatrix[protein].TryGetValue(runs[i], out double v) && v > 0)
                        totals[i] += v;
            var positive = totals.Where(t => t > 0).ToList();
            double reference = positive.Average();
            for (int i = 0; i < runs.Count; i++) scale[i] = totals[i] > 0 ? reference / totals[i] : 1.0;
        }
        var m = new double[runs.Count, proteins.Count];
        for (int i = 0; i < runs.Count; i++)
            for (int j = 0; j < proteins.Count; j++)
                m[i, j] = data.ProteinQuantMatrix[proteins[j]].TryGetValue(runs[i], out double v) && v > 0 ? Math.Log2(v * scale[i] + 1) : 0;
        return m;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PcaInputIsTheSameToTheBitAsOneReadFromTheDictionaries(bool totalIntensity)
    {
        var data = Sparse(32);
        var settings = DimensionReductionSettings.CreateDefaults();
        settings.Normalization = totalIntensity ? CellNormalization.TotalIntensity : CellNormalization.None;
        settings.MissingValues = MissingValueMode.Zero;
        settings.ZScoreScale = false;
        settings.MinDetectionRate = 0.3;
        var engine = new EmbeddingEngine(new ScatterPlotOptions { DimRedSettings = settings }, null, false);
        var actual = engine.PreparePcaInput(data, out var proteins, out _);
        var expected = FromDictionaries(data, 0.3, totalIntensity, out var expectedProteins);

        Assert.Equal(expectedProteins, proteins);
        Assert.True(proteins.Count < 80 && proteins.Count >= 20);
        for (int i = 0; i < expected.GetLength(0); i++)
            for (int j = 0; j < expected.GetLength(1); j++)
                Assert.Equal(BitConverter.DoubleToInt64Bits(expected[i, j]), BitConverter.DoubleToInt64Bits(actual[i, j]));
    }

    private static string Hash(double[,] m)
    {
        var bytes = new byte[m.Length * sizeof(double)];
        Buffer.BlockCopy(m, 0, bytes, 0, bytes.Length);
        return Convert.ToHexString(SHA256.HashData(bytes))[..16];
    }

    /// <summary>The PCA input's hash and preparation time on GroundTruth2 (stored settings) and on the generated project.</summary>
    [BenchmarkFact]
    [Trait(TestCategory.Name, TestCategory.Slow)]
    public async Task PcaInputHashAndPreparationTime()
    {
        string copy = Path.Combine(TestData.NewScratchFolder("dense-gt2"), "project.db");
        File.Copy(TestData.RequireFile("groundtruth2", "project.db"), copy);
        var gt2Settings = await DimensionReductionSettings.LoadAsync(new ProjectDatabaseService(copy));
        foreach (var round in new[] { "first", "second" })
        {
            var data = GroundTruth2.Data;
            var watch = Stopwatch.StartNew();
            var m = new EmbeddingEngine(new ScatterPlotOptions { DimRedSettings = gt2Settings }, null, false).PreparePcaInput(data, out _, out _);
            output.WriteLine($"GroundTruth2 PCA input ({round} preparation): {watch.ElapsedMilliseconds} ms, {m.GetLength(0)} x {m.GetLength(1)}, hash {Hash(m)}");
        }

        string folder = TestData.NewScratchFolder("dense-large");
        var (project, _) = await Scenarios.LargeProject.CreateAsync(folder);
        var large = await new ParquetDataService(project).LoadParquetFileAsync(Path.Combine(folder, "imports", "report.parquet"), Views.SyntheticReport.Mapping);
        var largeSettings = await DimensionReductionSettings.LoadAsync(new ProjectDatabaseService(project));
        foreach (var round in new[] { "first", "second" })
        {
            var watch = Stopwatch.StartNew();
            var m = new EmbeddingEngine(new ScatterPlotOptions { DimRedSettings = largeSettings }, null, false).PreparePcaInput(large, out _, out _);
            output.WriteLine($"generated project PCA input ({round} preparation): {watch.ElapsedMilliseconds} ms, {m.GetLength(0)} x {m.GetLength(1)}, hash {Hash(m)}");
        }
    }
}
