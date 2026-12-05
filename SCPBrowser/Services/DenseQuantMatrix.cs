using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace SCPBrowser.Services
{
    /// <summary>
    /// The protein quantities of one data object as a dense proteins-by-runs array with an index for each side, so that
    /// a pass over every protein of every cell reads an array instead of looking up two dictionaries per value. A value
    /// the data does not hold is NaN. Built once per data object, on first use, and kept as long as the data object
    /// lives, like the embedding's content key: filter passes build new data objects rather than edit one, and a caller
    /// that changes a data object in place says so through <see cref="ForgetAll"/>, which
    /// <see cref="EmbeddingEngine.ForgetContentKeys"/> calls.
    /// </summary>
    public sealed class DenseQuantMatrix
    {
        private static readonly ConditionalWeakTable<ProteomicsData, DenseQuantMatrix> Cache = new();

        /// <summary>The proteins, in the order of <see cref="ProteomicsData.ProteinQuantMatrix"/>.</summary>
        public IReadOnlyList<string> Proteins { get; }

        /// <summary>The runs, in the order of <see cref="ProteomicsData.RawFileNames"/>, then any run found only in the matrix.</summary>
        public IReadOnlyList<string> Runs { get; }

        public IReadOnlyDictionary<string, int> ProteinIndex { get; }
        public IReadOnlyDictionary<string, int> RunIndex { get; }

        private readonly double[] _values; // protein-major: _values[protein * Runs.Count + run]

        private DenseQuantMatrix(ProteomicsData data)
        {
            var runs = new List<string>(data.RawFileNames.Count);
            var runIndex = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var run in data.RawFileNames)
                if (run != null && runIndex.TryAdd(run, runs.Count))
                    runs.Add(run);
            foreach (var row in data.ProteinQuantMatrix.Values)
                foreach (var run in row.Keys)
                    if (runIndex.TryAdd(run, runs.Count))
                        runs.Add(run);

            var proteins = new List<string>(data.ProteinQuantMatrix.Count);
            var proteinIndex = new Dictionary<string, int>(data.ProteinQuantMatrix.Count, StringComparer.Ordinal);
            foreach (var protein in data.ProteinQuantMatrix.Keys)
            {
                proteinIndex[protein] = proteins.Count;
                proteins.Add(protein);
            }

            int nRuns = runs.Count;
            _values = new double[(long)proteins.Count * nRuns];
            Array.Fill(_values, double.NaN);
            int p = 0;
            foreach (var row in data.ProteinQuantMatrix.Values)
            {
                long offset = (long)p * nRuns;
                foreach (var (run, value) in row)
                    _values[offset + runIndex[run]] = value;
                p++;
            }

            Proteins = proteins;
            Runs = runs;
            ProteinIndex = proteinIndex;
            RunIndex = runIndex;
        }

        /// <summary>The dense view of <paramref name="data"/>, built on the first call for that object.</summary>
        public static DenseQuantMatrix Of(ProteomicsData data)
        {
            if (data == null) throw new ArgumentNullException(nameof(data));
            return Cache.GetValue(data, d => new DenseQuantMatrix(d));
        }

        /// <summary>Forgets every view built so far, so the next <see cref="Of"/> reads its data object again.</summary>
        public static void ForgetAll() => Cache.Clear();

        /// <summary>The quantity of protein <paramref name="protein"/> in run <paramref name="run"/>, NaN when the data holds none.</summary>
        public double this[int protein, int run] => _values[(long)protein * Runs.Count + run];

        /// <summary>True, with the value, when the data holds a quantity for that protein and run (as TryGetValue on the dictionary).</summary>
        public bool TryGet(int protein, int run, out double value)
        {
            value = _values[(long)protein * Runs.Count + run];
            if (double.IsNaN(value))
            {
                value = 0;
                return false;
            }
            return true;
        }
    }
}
