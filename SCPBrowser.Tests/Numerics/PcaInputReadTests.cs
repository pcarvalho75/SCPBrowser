using System.Diagnostics;
using System.Security.Cryptography;
using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Classification;
using SCPBrowser.Tests.Infrastructure;
using Xunit.Abstractions;

namespace SCPBrowser.Tests.Numerics;

/// <summary>
/// The PCA input is read from each kept protein's own row through the cohort's run index, instead of two dictionary
/// lookups for every cell and protein: the same input to the bit, and nothing larger than the matrix is allocated, so a
/// small cohort of a huge sparse project prepares as cheaply as before. Run alone: the allocation check reads the
/// process's allocation counter.
/// </summary>
[Collection(RunsAloneCollection.Name)]
public class PcaInputReadTests(ITestOutputHelper output)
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
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void PcaInputIsTheSameToTheBitAsOneReadFromTheDictionaries(bool totalIntensity, bool aRunListedTwice)
    {
        var data = Sparse(32);
        if (aRunListedTwice)
            data.RawFileNames.Insert(20, data.RawFileNames[7]);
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

    [Fact]
    public void ASmallCohortOfAHugeSparseProjectAllocatesOnlyItsOwnMatrix()
    {
        // 40,000 runs by 60,000 protein groups, Hide Grey Dots keeping a population of 100 runs. 30 proteins are measured
        // in every kept run; the others hold two values each, in runs outside the population. All proteins by all runs
        // would be 2.4 billion values, beyond the largest array the runtime allows; the kept corner is 100 by 30.
        const int runs = 40_000, proteins = 60_000, kept = 100;
        var rng = new Random(77);
        var data = new ProteomicsData();
        var predictions = new Dictionary<string, CellTypePredictionResult>();
        for (int i = 0; i < runs; i++)
        {
            string run = $"r{i:D5}";
            data.RawFileNames.Add(run);
            data.ProteinCountPerFile[run] = i < kept ? 30 : 0;
            predictions[run] = new CellTypePredictionResult { TopCellType = i < kept ? "Kept" : "Hidden", Confidence = 0.9 };
        }
        for (int p = 0; p < proteins; p++)
        {
            var row = new Dictionary<string, double>();
            if (p < 30)
                for (int i = 0; i < kept; i++) row[$"r{i:D5}"] = Math.Exp(10 + 3 * rng.NextDouble());
            else
                for (int k = 0; k < 2; k++) row[$"r{rng.Next(kept, runs):D5}"] = 1000;
            data.ProteinQuantMatrix[$"G{p:D5}"] = row;
        }
        data.TotalRawFiles = runs;
        data.TotalProteinGroups = proteins;
        Assert.True((long)runs * proteins > Array.MaxLength);

        var settings = DimensionReductionSettings.CreateDefaults();
        settings.MinDetectionRate = 0.2;
        var options = new ScatterPlotOptions { DimRedSettings = settings, CellTypePredictions = predictions, CheckedCellTypes = ["Kept"] };
        var engine = new EmbeddingEngine(options, null, hideUnselected: true);
        long before = GC.GetTotalAllocatedBytes(precise: true);
        var input = engine.PreparePcaInput(data, out var used, out var cohort);
        long allocated = GC.GetTotalAllocatedBytes(precise: true) - before;
        output.WriteLine($"{cohort.Count} x {used.Count} input, {allocated / 1048576.0:F1} MB allocated while preparing it");

        Assert.Equal(kept, cohort.Count);
        Assert.Equal(30, used.Count);
        Assert.Equal(kept, input.GetLength(0));
        Assert.True(allocated < 64L << 20, $"{allocated:N0} bytes allocated");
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
