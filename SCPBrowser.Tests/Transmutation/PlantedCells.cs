using TransmutationLearning;

namespace SCPBrowser.Tests.Transmutation;

/// <summary>
/// Made-up cells of a few types for the tests of TransmutationLearning. Every protein has its own level, a shift per type
/// (log2) and a chance per type of being detected; the values are the same for the same seed.
/// </summary>
internal static class PlantedCells
{
    public static double Normal(Random random) =>
        Math.Sqrt(-2 * Math.Log(1 - random.NextDouble())) * Math.Cos(2 * Math.PI * random.NextDouble());

    /// <summary>Types T0, T1, ... with <paramref name="perType"/> cells each; runs are named prefix, type, number.</summary>
    public static TransmutationDataset Create(int[] perType, int proteins, Func<int, int, double> shift,
        Func<int, int, double>? detection = null, int seed = 1, string prefix = "r", double noise = 0.5,
        string dataFile = "cells.parquet", string classificationFile = "singler.tsv", double delta = 0.2)
    {
        var random = new Random(seed);
        var cells = perType.SelectMany((count, type) => Enumerable.Range(0, count).Select(i => (Run: $"{prefix}{type}_{i}", Type: type))).ToList();
        var dataset = new TransmutationDataset { DataFile = dataFile, ClassificationFile = classificationFile };
        for (int p = 0; p < proteins; p++)
        {
            double level = 14 + 6 * random.NextDouble();
            var row = new Dictionary<string, double>();
            foreach (var (run, type) in cells)
                if (random.NextDouble() < (detection?.Invoke(p, type) ?? 1))
                    row[run] = Math.Pow(2, level + shift(p, type) + noise * Normal(random));
            dataset.ProteinMatrix["P" + p] = row;
            dataset.AllProteins.Add("P" + p);
        }
        dataset.AllRuns = cells.Select(c => c.Run).ToList();
        dataset.CellTypes = Enumerable.Range(0, perType.Length).Select(t => "T" + t).ToList();
        for (int i = 0; i < cells.Count; i++)
        {
            var cell = new CellClassification { Run = cells[i].Run, Labels = "T" + cells[i].Type, DeltaNext = delta + 0.001 * int.Parse(cells[i].Run.Split('_')[1]) };
            cell.Scores["T" + cells[i].Type] = 0.8;
            cell.ComputeRankings();
            dataset.Classifications.Add(cell);
        }
        return dataset;
    }

    /// <summary>Two types of ten cells and forty proteins, half of them four times higher in one type.</summary>
    public static TransmutationDataset TwoTypes(string prefix = "r", string dataFile = "cells.parquet", double delta = 0.2, int seed = 1) =>
        Create(new[] { 10, 10 }, 40, (p, t) => p < 10 && t == 0 || p is >= 10 and < 20 && t == 1 ? 2 : 0, seed: seed, prefix: prefix,
            dataFile: dataFile, delta: delta);
}
