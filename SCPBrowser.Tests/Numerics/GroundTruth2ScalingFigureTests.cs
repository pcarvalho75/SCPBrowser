using System.Globalization;
using System.Text;
using Microsoft.Data.Sqlite;
using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Classification;
using SCPBrowser.Tests.Infrastructure;
using Xunit.Abstractions;

namespace SCPBrowser.Tests.Numerics;

/// <summary>
/// GroundTruth2's 90 benchmark cells embedded under the project's stored settings (z-scores over every cell after
/// filling, no detection floor), with measured-value scaling alone, and with the settings a new project starts with
/// (measured-value scaling and a 20% floor). Writes the coordinates beside the test's scratch folder for a side by side
/// figure and checks that measured-value scaling removes the inflated z-scores of sparsely measured proteins. A
/// benchmark of about a minute: it runs only with SCPBROWSER_BENCHMARK=1. The same properties are guarded on small
/// synthetic data by <see cref="ObservedScalingTests"/>.
/// </summary>
public class GroundTruth2ScalingFigureTests(ITestOutputHelper output)
{
    private sealed record Embedded(string Rule, List<string> Runs, double[,] Pcs, float[][] Umap, int Proteins, double SparseMaxZ, double Purity);

    private static double KnnPurity(double[,] scores, int pcs, List<string> runs, IReadOnlyDictionary<string, string> classOf, int k)
    {
        int n = runs.Count;
        double total = 0;
        for (int i = 0; i < n; i++)
        {
            var dist = new List<(double D, int J)>(n - 1);
            for (int j = 0; j < n; j++)
            {
                if (j == i) continue;
                double s = 0;
                for (int c = 0; c < pcs; c++) { double d = scores[i, c] - scores[j, c]; s += d * d; }
                dist.Add((s, j));
            }
            int same = dist.OrderBy(t => t.D).ThenBy(t => t.J).Take(k).Count(t => classOf[runs[t.J]] == classOf[runs[i]]);
            total += same / (double)k;
        }
        return total / n;
    }

    private static Embedded Embed(string rule, ProteomicsData data, DimensionReductionSettings settings, HashSet<string> leftOut,
        IReadOnlyDictionary<string, string> classOf)
    {
        var options = new ScatterPlotOptions { DimRedSettings = settings, ContaminantRatioExcludedRuns = leftOut, UseUmapView = true };
        var engine = new EmbeddingEngine(options, hvpProteinIds: null, hideUnselected: false);

        // The largest z-score of a protein measured in under 20% of the cohort, in the matrix PCA receives.
        var input = engine.PreparePcaInput(data, out var proteins, out var runs);
        double sparseMax = 0;
        for (int j = 0; j < proteins.Count; j++)
        {
            var row = data.ProteinQuantMatrix[proteins[j]];
            int seen = runs.Count(r => row.TryGetValue(r, out var v) && v > 0);
            if (seen == 0 || seen >= 0.2 * runs.Count) continue;
            for (int i = 0; i < runs.Count; i++)
                sparseMax = Math.Max(sparseMax, Math.Abs(input[i, j]));
        }

        engine.ComputePca(data);
        engine.ComputeUmap(data);
        Assert.Null(engine.PcaFailure);
        Assert.Null(engine.UmapFailure);
        var scores = engine.PcaResult!.Scores;
        int pcs = Math.Min(settings.NumPcsForUmap, scores.GetLength(1));
        double purity = KnnPurity(scores, pcs, engine.DimRedRawFiles, classOf, 10);
        return new Embedded(rule, engine.DimRedRawFiles, scores, engine.UmapResult!, engine.EmbeddingProteinCount, sparseMax, purity);
    }

    [BenchmarkFact]
    [Trait(TestCategory.Name, TestCategory.Slow)]
    public async Task BeforeAndAfterSideBySide()
    {
        var data = GroundTruth2.Data;
        var classOf = data.BiologicalConditionPerFile
            .Where(kv => GroundTruth2.Classes.Contains(kv.Value))
            .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);
        var leftOut = new HashSet<string>(data.RawFileNames.Where(r => !classOf.ContainsKey(r)), StringComparer.Ordinal);
        Assert.Equal(90, data.RawFileNames.Count - leftOut.Count);

        string copy = Path.Combine(TestData.NewScratchFolder("scaling-figure"), "project.db");
        File.Copy(TestData.RequireFile("groundtruth2", "project.db"), copy);
        var stored = await DimensionReductionSettings.LoadAsync(new ProjectDatabaseService(copy));
        SqliteConnection.ClearAllPools();
        Assert.False(stored.ScaleOnObservedValues);

        var scaledOnly = stored.Clone();
        scaledOnly.ScaleOnObservedValues = true;
        var switched = scaledOnly.Clone();
        switched.MinDetectionRate = DimensionReductionSettings.NewProjectDefaults().MinDetectionRate;

        var results = new[]
        {
            Embed("stored", data, stored, leftOut, classOf),
            Embed("measured-value scaling", data, scaledOnly, leftOut, classOf),
            Embed("new-project rule", data, switched, leftOut, classOf),
        };

        var inv = CultureInfo.InvariantCulture;
        var csv = new StringBuilder("rule,run,class,pc1,pc2,umap1,umap2\n");
        foreach (var e in results)
        {
            output.WriteLine(string.Format(inv, "{0}: {1} cells, {2} proteins, largest |z| of a protein in under 20% of cells {3:0.00}, 10-NN class purity in PCA space {4:0.000}",
                e.Rule, e.Runs.Count, e.Proteins, e.SparseMaxZ, e.Purity));
            for (int i = 0; i < e.Runs.Count; i++)
                csv.Append(string.Format(inv, "{0},{1},{2},{3:R},{4:R},{5:R},{6:R}\n", e.Rule, e.Runs[i], classOf[e.Runs[i]],
                    e.Pcs[i, 0], e.Pcs[i, 1], e.Umap[i][0], e.Umap[i][1]));
        }
        string path = Path.Combine(Path.GetDirectoryName(copy)!, "groundtruth2_scaling_embeddings.csv");
        File.WriteAllText(path, csv.ToString());
        output.WriteLine("coordinates: " + path);

        Assert.All(results, e => Assert.Equal(90, e.Runs.Count));
        // Measured-value scaling bounds a sparse protein's z-scores by its measured spread; the stored rule inflates them.
        Assert.True(results[1].SparseMaxZ < results[0].SparseMaxZ);
        // The floor leaves no protein measured in under 20% of the cells.
        Assert.Equal(0.0, results[2].SparseMaxZ);
    }
}
