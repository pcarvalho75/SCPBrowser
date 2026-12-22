using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using Xunit.Abstractions;

namespace SCPBrowser.Tests.Numerics;

/// <summary>
/// The embedding's corrections read measured values only in a new project: batch correction, depth regression, smoothing
/// and per-cell normalisation remove what was planted. A project saved without this setting keeps the earlier rules, whose
/// leftovers are written down here too, so its stored embedding stays as it was.
/// </summary>
public class MeasuredStepsTests(ITestOutputHelper output)
{
    private const double PlateOffset = 2.0;

    private static double Gaussian(Random rng) =>
        Math.Sqrt(-2 * Math.Log(1.0 - rng.NextDouble())) * Math.Cos(2 * Math.PI * rng.NextDouble());

    // Cells and proteins from a log2 level; null is "not measured".
    private static ProteomicsData Data(int cells, int proteins, Func<int, int, double?> log2)
    {
        var data = new ProteomicsData { TotalRawFiles = cells };
        for (int i = 0; i < cells; i++) data.RawFileNames.Add($"cell{i:D3}");
        for (int j = 0; j < proteins; j++)
        {
            var row = new Dictionary<string, double>();
            for (int i = 0; i < cells; i++)
                if (log2(i, j) is double level) row[data.RawFileNames[i]] = Math.Pow(2, level) - 1;
            data.ProteinQuantMatrix[$"P{j:D3}"] = row;
        }
        foreach (var run in data.RawFileNames)
            data.ProteinCountPerFile[run] = data.ProteinQuantMatrix.Values.Count(row => row.ContainsKey(run));
        return data;
    }

    // A new project's settings, or the same ones by the earlier rules, with no per-cell normalisation and no floor.
    private static DimensionReductionSettings Settings(bool measured, Action<DimensionReductionSettings>? change = null)
    {
        var s = DimensionReductionSettings.NewProjectDefaults();
        s.AllStepsOnMeasuredValues = measured;
        s.Normalization = CellNormalization.None;
        s.MinDetectionRate = 0;
        change?.Invoke(s);
        return s;
    }

    private static double[,] Input(ProteomicsData data, DimensionReductionSettings settings, out EmbeddingEngine engine,
        Dictionary<string, int>? plates = null, Dictionary<string, string>? conditions = null, IEnumerable<string>? proteins = null)
    {
        engine = new EmbeddingEngine(new ScatterPlotOptions
        {
            DimRedSettings = settings, ApplyBatchCorrection = plates != null, BatchLabelPerFile = plates, BioConditionPerFile = conditions
        }, proteins, hideUnselected: false);
        return engine.PreparePcaInput(data, out _, out _);
    }

    /// <summary>
    /// Three conditions on two plates. A third of the proteins is absent from the condition of the first cell, a third from
    /// the last one. The plate offset leaves all of them, and the difference between the conditions stays.
    /// </summary>
    [Fact]
    public void ThePlateOffsetLeavesProteinsThatOneConditionLacks()
    {
        var rng = new Random(821);
        int Condition(int i) => i / 20;             // 0, 1, 2
        int Plate(int i) => i % 2;
        var noise = new double[60, 90];
        for (int i = 0; i < 60; i++) for (int j = 0; j < 90; j++) noise[i, j] = 0.1 * Gaussian(rng);
        var data = Data(60, 90, (i, j) => j % 3 == 1 && Condition(i) == 0 || j % 3 == 2 && Condition(i) == 2 ? null
            : 12 + 0.05 * j + Condition(i) + PlateOffset * Plate(i) + noise[i, j]);
        var plates = data.RawFileNames.Select((run, i) => (run, i)).ToDictionary(x => x.run, x => Plate(x.i));

        double[,] Corrected(bool measured, out string? warning)
        {
            var conditions = data.RawFileNames.Select((run, i) => (run, i)).ToDictionary(x => x.run, x => $"condition {Condition(x.i)}");
            var matrix = Input(data, Settings(measured, s => s.ZScoreScale = false), out var engine, plates, conditions);
            warning = engine.BatchCorrectionWarning;
            return matrix;
        }
        double Mean(double[,] m, int kind, int condition, int plate) => Enumerable.Range(0, 90).Where(j => j % 3 == kind)
            .Average(j => Enumerable.Range(0, 60).Where(i => Condition(i) == condition && Plate(i) == plate).Average(i => m[i, j]));

        var now = Corrected(true, out var said);
        Assert.Null(said);
        foreach (int kind in new[] { 0, 1, 2 })
            foreach (int condition in new[] { 0, 1, 2 }.Where(c => !(kind == 1 && c == 0) && !(kind == 2 && c == 2)))
                Assert.True(Math.Abs(Mean(now, kind, condition, 1) - Mean(now, kind, condition, 0)) < 0.05 * PlateOffset, $"kind {kind}, condition {condition}");
        Assert.Equal(1.0, Mean(now, 1, 2, 0) - Mean(now, 1, 1, 0), 0.1);

        // The earlier rule left the proteins of the other two conditions as they were.
        var before = Corrected(false, out said);
        Assert.Contains("30 protein(s)", said);
        Assert.Equal(PlateOffset, Mean(before, 1, 1, 1) - Mean(before, 1, 1, 0), 0.1);
        Assert.Equal(Mean(before, 0, 1, 0), Mean(now, 0, 1, 0), 0.02);
    }

    /// <summary>
    /// One protein, or one cell on each plate, leaves nothing to estimate a correction from: both ways of correcting refuse
    /// and the data stay as they are. They used to report success with NaN, or with every value replaced by a mean.
    /// </summary>
    [Fact]
    public void ACorrectionWithNothingToEstimateItFromIsRefused()
    {
        var oneProtein = new double[8, 1];
        for (int i = 0; i < 8; i++) oneProtein[i, 0] = 10 + i % 3 + 2 * (i % 2);
        var oneCellPerPlate = new double[,] { { 1, 5 }, { 4, 2 } };
        foreach (var (data, plates, reason) in new[]
        {
            (oneProtein, Enumerable.Range(0, 8).Select(i => i % 2).ToList(), "at least two proteins"),
            (oneCellPerPlate, new List<int> { 1, 2 }, "too few cells")
        })
        {
            var before = (double[,])data.Clone();
            var measured = new bool[data.GetLength(0), data.GetLength(1)];
            for (int i = 0; i < data.GetLength(0); i++) for (int j = 0; j < data.GetLength(1); j++) measured[i, j] = true;
            foreach (var result in new[] { new ComBatService().Apply(data, plates), new ComBatService().CorrectObservedInPlace(data, measured, plates) })
            {
                Assert.False(result.Success);
                Assert.Contains(reason, result.ErrorMessage);
                Assert.Equal(before, data);
            }
        }
    }

    /// <summary>
    /// Every protein rises with the depth of its cell and is measured in a part of the cells. Regressed on the measured
    /// values the trend is gone and the header's number falls with it; fitted after filling most of it stayed.
    /// </summary>
    [Fact]
    public void DepthLeavesProteinsMeasuredInAPartOfTheCells()
    {
        var rng = new Random(823);
        const double share = 0.3;
        const int cells = 120, proteins = 300;
        var depth = Enumerable.Range(0, cells).Select(_ => 2 * rng.NextDouble() - 1).ToArray();
        var data = Data(cells, proteins, (i, j) => rng.NextDouble() < share * (1 + 0.5 * depth[i]) ? 12 + 0.02 * j + 1.5 * depth[i] + 0.5 * Gaussian(rng) : null);
        (double Trend, double Header) After(bool measured, bool regress)
        {
            var settings = Settings(measured, s => { s.RegressDepth = regress; s.NumPcaComponents = 5; });
            var m = Input(data, settings, out var engine);
            Assert.Equal(regress, engine.DepthRegressed);
            engine.ComputePca(data);
            double trend = Enumerable.Range(0, proteins).Average(j =>
            {
                var seen = Enumerable.Range(0, cells).Where(i => data.ProteinQuantMatrix[$"P{j:D3}"].ContainsKey(data.RawFileNames[i])).ToArray();
                return Correlation(seen.Select(i => (double)data.ProteinCountPerFile[data.RawFileNames[i]]).ToArray(), seen.Select(i => m[i, j]).ToArray());
            });
            return (trend, engine.DepthPcCorrelation);
        }

        var none = After(true, regress: false);
        var before = After(false, regress: true);
        var now = After(true, regress: true);
        output.WriteLine($"{share:P0} measured, mean correlation with depth / header: not regressed {none.Trend:F2} / {none.Header:F2}, after filling {before.Trend:F2} / {before.Header:F2}, on measured values {now.Trend:F3} / {now.Header:F2}");
        Assert.True(none.Trend > 0.6 && none.Header > 0.9);
        Assert.True(Math.Abs(now.Trend) < 1e-9, $"trend {now.Trend}");
        Assert.True(now.Header < 0.5, $"header {now.Header}");
        Assert.True(before.Trend > 0.1 && before.Header > 0.5, "The earlier rule leaves a trend.");
    }

    /// <summary>
    /// With smoothing on, a protein not measured in a cell has the average of its neighbours after z-scoring; only where
    /// no neighbour measured it is it 0. The earlier rule put all of them back to 0.
    /// </summary>
    [Fact]
    public void SmoothedValuesSurviveTheZScores()
    {
        var rng = new Random(825);
        const int cells = 60, proteins = 150;
        var data = Data(cells, proteins, (i, j) => rng.NextDouble() < 0.5 ? 12 + (i < 30 ? 1 : 0) * (j % 2) + 0.3 * Gaussian(rng) : null);
        (int Zero, int All) Unmeasured(bool measured)
        {
            var m = Input(data, Settings(measured, s => s.SmoothingNeighbors = 10), out var engine);
            Assert.Equal(10, engine.SmoothingApplied);
            int zero = 0, all = 0;
            for (int i = 0; i < cells; i++)
                for (int j = 0; j < proteins; j++)
                    if (!data.ProteinQuantMatrix[$"P{j:D3}"].ContainsKey(data.RawFileNames[i])) { all++; if (m[i, j] == 0) zero++; }
            return (zero, all);
        }
        var now = Unmeasured(true);
        var before = Unmeasured(false);
        output.WriteLine($"unmeasured entries that are 0: {now.Zero} of {now.All}, by the earlier rule {before.Zero}");
        Assert.True(now.Zero < 0.01 * now.All);
        Assert.Equal(before.All, before.Zero);
    }

    /// <summary>
    /// Two populations with the same amount of protein differ fourfold in 20 of 420 proteins, and only those 20 are
    /// embedded. Scaled over the 420 they keep their difference; scaled over the 20 it was gone. The five deepest cells
    /// also have 200 weak proteins, below the detection floor, which do not count.
    /// </summary>
    [Theory]
    [InlineData(CellNormalization.MedianCentre)]
    [InlineData(CellNormalization.TotalIntensity)]
    public void NormalisationReadsTheProteinsAboveTheFloor(CellNormalization normalization)
    {
        var rng = new Random(826);
        var load = Enumerable.Range(0, 40).Select(_ => 2 * rng.NextDouble()).ToArray();
        var data = Data(40, 620, (i, j) => j >= 420 ? i >= 35 ? 8 + load[i] : null : 14 + 0.01 * j + load[i] + (j < 20 && i >= 20 ? 2 : 0));
        double[] Differences(bool measured)
        {
            var m = Input(data, Settings(measured, s => { s.Normalization = normalization; s.ZScoreScale = false; s.MinDetectionRate = 0.2; }), out _,
                proteins: Enumerable.Range(0, 20).Select(j => $"P{j:D3}"));
            for (int i = 1; i < 20; i++) Assert.Equal(m[0, 0], m[i, 0], 1e-3);        // the cells' loads are gone either way
            return Enumerable.Range(20, 20).Select(i => m[i, 0] - m[0, 0]).ToArray();
        }
        double[] now = Differences(true), before = Differences(false);
        output.WriteLine($"{normalization}: {now.Min():F2} to {now.Max():F2} of 2.00 kept, {before.Min():F2} to {before.Max():F2} by the earlier rule");
        Assert.All(now, kept => Assert.InRange(kept, 1.75, 2.001));
        Assert.All(before, kept => Assert.InRange(kept, -0.001, 0.001));
    }

    [Fact]
    public async Task NewProjectsStartWithItAndStoredOnesKeepTheirRules()
    {
        string created = Path.Combine(TestData.NewScratchFolder("measured-new"), "project.db");
        await new ProjectDatabaseService(created).CreateProjectAsync("measured", "");
        string old = Path.Combine(TestData.NewScratchFolder("measured-old"), "project.db");
        await new ProjectDatabaseService(old).CreateSchemaOnlyAsync();

        var fresh = await DimensionReductionSettings.LoadAsync(new ProjectDatabaseService(created));
        var stored = await DimensionReductionSettings.LoadAsync(new ProjectDatabaseService(old));
        var switched = stored.Clone();
        switched.AllStepsOnMeasuredValues = true;
        await switched.SaveAsync(new ProjectDatabaseService(old));
        var reloaded = await DimensionReductionSettings.LoadAsync(new ProjectDatabaseService(old));
        SqlitePools.Release(created, old);

        Assert.True(fresh.AllStepsOnMeasuredValues);
        Assert.False(stored.AllStepsOnMeasuredValues);
        Assert.True(switched.DiffersFrom(stored));
        Assert.True(switched.Clone().AllStepsOnMeasuredValues);
        Assert.True(reloaded.AllStepsOnMeasuredValues);
    }

    private static double Correlation(double[] x, double[] y)
    {
        double mx = x.Average(), my = y.Average(), xy = 0, xx = 0, yy = 0;
        for (int i = 0; i < x.Length; i++) { xy += (x[i] - mx) * (y[i] - my); xx += (x[i] - mx) * (x[i] - mx); yy += (y[i] - my) * (y[i] - my); }
        return xy / Math.Sqrt(xx * yy);
    }
}
