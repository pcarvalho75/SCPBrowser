using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Plot;

namespace SCPBrowser.Tests.Numerics;

/// <summary>
/// The numbers of the embedding's own steps: the depth regression and the smoothing on a complete matrix, compared with
/// the same sums written out here, and the label purity against a full sort of the distances.
/// </summary>
[Collection(UmapCollection.Name)]
public class EmbeddingStepsTests
{
    private const int Cells = 40, Proteins = 12;

    // Every value measured. Protein p rises with the cell's depth by 0.02 * (p - 4) log2 per protein counted (P04 does not
    // depend on it) and carries its own pattern, which is not correlated with depth by more than chance.
    private static ProteomicsData Complete()
    {
        var rng = new Random(85);
        var data = new ProteomicsData { TotalRawFiles = Cells, TotalProteinGroups = Proteins };
        for (int i = 0; i < Cells; i++)
        {
            data.RawFileNames.Add(Run(i));
            data.ProteinCountPerFile[Run(i)] = Depth(i);
        }
        for (int p = 0; p < Proteins; p++)
            data.ProteinQuantMatrix[$"P{p:D2}"] = Enumerable.Range(0, Cells)
                .ToDictionary(Run, i => Math.Pow(2, 15 + 0.02 * (p - 4) * (Depth(i) - 120) + rng.NextDouble()) - 1);
        return data;
    }

    private static string Run(int i) => $"cell{i:D2}";
    private static int Depth(int i) => 100 + (i * 7) % 41;

    // The log2 values themselves: nothing scaled, filled or left out.
    private static DimensionReductionSettings Bare()
    {
        var s = DimensionReductionSettings.CreateDefaults();
        s.Normalization = CellNormalization.None;
        s.MinDetectionRate = 0;
        s.ZScoreScale = false;
        s.RegressDepth = false;
        s.SmoothingNeighbors = 0;
        return s;
    }

    private static double[,] Prepared(ProteomicsData data, DimensionReductionSettings settings, out List<string> proteins)
    {
        var matrix = new EmbeddingEngine(new ScatterPlotOptions { DimRedSettings = settings }, null, false).PreparePcaInput(data, out proteins, out var runs);
        Assert.Equal(data.RawFileNames, runs);
        return matrix;
    }

    private static double Slope(double[,] matrix, int column)
    {
        double mean = Enumerable.Range(0, Cells).Average(i => (double)Depth(i));
        return Enumerable.Range(0, Cells).Sum(i => (Depth(i) - mean) * matrix[i, column])
             / Enumerable.Range(0, Cells).Sum(i => (Depth(i) - mean) * (Depth(i) - mean));
    }

    [Fact]
    public void TheDepthRegressionRemovesTheSlopeOnDepthAndNothingElse()
    {
        var data = Complete();
        var before = Prepared(data, Bare(), out var proteins);
        var settings = Bare();
        settings.RegressDepth = true;
        var after = Prepared(data, settings, out var same);

        Assert.Equal(proteins, same);
        double mean = Enumerable.Range(0, Cells).Average(i => (double)Depth(i));
        for (int j = 0; j < proteins.Count; j++)
        {
            double planted = 0.02 * (int.Parse(proteins[j][1..]) - 4), slope = Slope(before, j);
            Assert.InRange(slope, planted - 0.01, planted + 0.01);
            Assert.Equal(0.0, Slope(after, j), 12);
            for (int i = 0; i < Cells; i++)
                Assert.Equal(before[i, j] - slope * (Depth(i) - mean), after[i, j], 9);
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public void TheSmoothingAveragesEachCellWithItsNearestNeighbours(int steps)
    {
        const int k = 5;
        var data = Complete();
        var expected = Prepared(data, Bare(), out var proteins);
        int columns = proteins.Count;

        // Each cell keeps weight 1 on itself; its k nearest cells weigh exp(-(d / distance of the k-th)^2).
        var plain = expected;
        double Distance(int a, int b) => Math.Sqrt(Enumerable.Range(0, columns).Sum(c => Math.Pow(plain[a, c] - plain[b, c], 2)));
        var weights = Enumerable.Range(0, Cells).Select(i =>
        {
            var near = Enumerable.Range(0, Cells).Where(j => j != i).OrderBy(j => Distance(i, j)).Take(k).ToList();
            double reach = Distance(i, near[^1]);
            var w = near.ToDictionary(j => j, j => Math.Exp(-Math.Pow(Distance(i, j) / reach, 2)));
            w[i] = 1.0;
            double sum = w.Values.Sum();
            return w.ToDictionary(kv => kv.Key, kv => kv.Value / sum);
        }).ToList();
        for (int s = 0; s < steps; s++)
        {
            var next = new double[Cells, columns];
            for (int i = 0; i < Cells; i++)
                foreach (var (j, w) in weights[i])
                    for (int c = 0; c < columns; c++)
                        next[i, c] += w * expected[j, c];
            expected = next;
        }

        var settings = Bare();
        settings.SmoothingNeighbors = k;
        settings.SmoothingSteps = steps;
        var smoothed = Prepared(data, settings, out _);

        for (int i = 0; i < Cells; i++)
            for (int c = 0; c < columns; c++)
                Assert.Equal(expected[i, c], smoothed[i, c], 9);
    }

    [Fact]
    public void TheLabelPurityIsTheOneOfAFullSortOfTheDistances()
    {
        var rng = new Random(851);
        var labels = Enumerable.Range(0, Cells).Where(i => i % 9 != 0)   // a few cells have no label
            .ToDictionary(Run, _ => new CellTypePredictionResult { TopCellType = "ABC"[rng.Next(3)].ToString(), Confidence = 1 });
        var settings = Bare();
        settings.UmapEngine = UmapEngineKind.Legacy;   // the purity is of the PCA space, so the quicker engine will do
        settings.UmapNeighbors = 8;

        var data = Complete();
        var engine = new EmbeddingEngine(new ScatterPlotOptions { DimRedSettings = settings, CellTypePredictions = labels }, null, false);
        engine.ComputePca(data);
        engine.ComputeUmap(data);

        var scores = engine.PcaResult.Scores;
        int components = Math.Min(settings.NumPcaComponents, scores.GetLength(1));
        var labelled = Enumerable.Range(0, Cells).Where(i => labels.ContainsKey(Run(i))).ToList();
        string Label(int i) => labels[Run(i)].TopCellType;
        double Squared(int a, int b) => Enumerable.Range(0, components).Sum(c => (scores[a, c] - scores[b, c]) * (scores[a, c] - scores[b, c]));
        double purity = labelled.Average(i => labelled.Where(j => j != i).OrderBy(j => Squared(i, j)).Take(8).Count(j => Label(j) == Label(i)) / 8.0);
        Assert.Equal(purity, engine.LabelPurity!.Value, 12);
        Assert.InRange(purity, 0.1, 0.6);
    }
}
