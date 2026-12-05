using SCPBrowser.Services;

namespace SCPBrowser.Tests.Plot
{
    /// <summary>Small in-memory projects for Explorer tests: every run measures every protein.</summary>
    internal static class SyntheticProject
    {
        /// <summary><paramref name="cells"/> runs by <paramref name="proteins"/> proteins, values drawn from a fixed seed.</summary>
        public static ProteomicsData Create(int cells, int proteins, int seed = 7)
        {
            var rng = new Random(seed);
            var data = new ProteomicsData();
            for (int c = 0; c < cells; c++)
            {
                string run = $"run{c:D2}";
                data.RawFileNames.Add(run);
                data.PeptideCountPerFile[run] = 1000 + 37 * c;
                data.ProteinCountPerFile[run] = proteins;
                data.TotalIonCurrentPerFile[run] = 1e8 * (1 + c);
                data.TargetProteinRatioPerFile[run] = 0.01;
            }
            for (int p = 0; p < proteins; p++)
            {
                var row = new Dictionary<string, double>();
                foreach (var run in data.RawFileNames)
                    row[run] = Math.Exp(10 + rng.NextDouble() * 4);
                data.ProteinQuantMatrix[$"P{p:D3}"] = row;
            }
            data.TotalRawFiles = cells;
            data.TotalProteinGroups = proteins;
            return data;
        }
    }
}
