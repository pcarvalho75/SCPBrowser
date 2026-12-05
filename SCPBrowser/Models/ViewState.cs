using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Windows.Media;
using SCPBrowser.Services;

namespace SCPBrowser.Models
{
    /// <summary>
    /// What one view shows at a moment, in terms that can be compared between views after a user action: the runs it
    /// shows, those it marks as left out, those selected, which data it holds and which colours it uses. Every list is
    /// sorted (ordinal), so two states that agree are equal line by line when written out.
    /// </summary>
    public sealed class ViewState
    {
        /// <summary>Name of the view ("Explorer", "Protein Groups", "Protein Matrix", "Project Browser", "Export").</summary>
        public string View { get; set; } = string.Empty;

        /// <summary>False when the view holds no data (nothing loaded, or a snapshot view never opened).</summary>
        public bool HasData { get; set; }

        /// <summary>The runs the view shows: plotted points, bars, matrix columns, listed runs or runs to export.</summary>
        public List<string> RunsShown { get; set; } = new();

        /// <summary>Runs the view shows but marks as left out of the analysis (grey points or bars), for any reason.</summary>
        public List<string> RunsExcluded { get; set; } = new();

        /// <summary>Runs currently selected in the view (lasso, legend ticks, grid selection); empty when it has no selection.</summary>
        public List<string> RunsSelected { get; set; } = new();

        public int RunCount => RunsShown.Count;
        public int ExcludedCount => RunsExcluded.Count;
        public int SelectionSize => RunsSelected.Count;

        /// <summary>
        /// Fingerprint of the data object the view draws from (<see cref="Fingerprint"/>): equal fingerprints mean the
        /// same runs, proteins and values.
        /// </summary>
        public string DataVersion { get; set; } = string.Empty;

        /// <summary>Hash of the colour map the view paints with (<see cref="ColourHash"/>); empty when it uses none.</summary>
        public string ColourMapHash { get; set; } = string.Empty;

        /// <summary>The plate name the view gives each run it shows, where it shows plates.</summary>
        public SortedDictionary<string, string> PlateOfRun { get; set; } = new(StringComparer.Ordinal);

        /// <summary>Further named run sets the view keeps apart (for example "excludedByHand", "contaminantRatio").</summary>
        public SortedDictionary<string, List<string>> RunSets { get; set; } = new(StringComparer.Ordinal);

        /// <summary>Other facts, written as text (colour mode, cutoffs, counts).</summary>
        public SortedDictionary<string, string> Facts { get; set; } = new(StringComparer.Ordinal);

        /// <summary>The runs sorted ordinal, without duplicates or blanks.</summary>
        public static List<string> Sorted(IEnumerable<string>? runs) =>
            runs == null
                ? new List<string>()
                : runs.Where(r => !string.IsNullOrEmpty(r)).Distinct(StringComparer.Ordinal)
                      .OrderBy(r => r, StringComparer.Ordinal).ToList();

        /// <summary>
        /// "runs=N proteins=P values=V #hash", the hash taken over the sorted run names, then for each protein (sorted)
        /// its id and every measured value with its run (sorted by run). Empty for no data. It names the content, not
        /// the object: two views that hold equal copies get equal fingerprints, and a change of any value changes it.
        /// </summary>
        public static string Fingerprint(ProteomicsData? data)
        {
            if (data == null)
                return string.Empty;
            ulong hash = Fnv.Start;
            foreach (string run in Sorted(data.RawFileNames))
                hash = Fnv.Add(hash, "r:" + run);
            long values = 0;
            foreach (string protein in data.ProteinQuantMatrix.Keys.OrderBy(p => p, StringComparer.Ordinal))
            {
                hash = Fnv.Add(hash, "p:" + protein);
                foreach (var (run, value) in data.ProteinQuantMatrix[protein].OrderBy(kv => kv.Key, StringComparer.Ordinal))
                {
                    hash = Fnv.Add(hash, run);
                    hash = Fnv.Add(hash, BitConverter.DoubleToInt64Bits(value));
                    values++;
                }
            }
            return $"runs={data.RawFileNames.Count} proteins={data.ProteinQuantMatrix.Count} values={values} #{hash:x16}";
        }

        /// <summary>"n=K #hash" over the entries sorted by key, each as key=#RRGGBB. Empty for no map.</summary>
        public static string ColourHash(IEnumerable<KeyValuePair<string, Color>>? map)
        {
            if (map == null)
                return string.Empty;
            var entries = map.OrderBy(kv => kv.Key, StringComparer.Ordinal).ToList();
            if (entries.Count == 0)
                return string.Empty;
            ulong hash = Fnv.Start;
            foreach (var (key, colour) in entries)
                hash = Fnv.Add(hash, $"{key}=#{colour.R:X2}{colour.G:X2}{colour.B:X2}");
            return $"n={entries.Count} #{hash:x16}";
        }

        /// <summary>The same hash for a map keyed by plate id, written with the plate names the view would show.</summary>
        public static string ColourHash(IEnumerable<KeyValuePair<int, Color>>? map, IReadOnlyDictionary<int, string>? plateNames) =>
            map == null
                ? string.Empty
                : ColourHash(map.Select(kv => new KeyValuePair<string, Color>(
                    plateNames != null && plateNames.TryGetValue(kv.Key, out var name) ? name : $"Plate {kv.Key}", kv.Value)));

        // 64-bit FNV-1a over UTF-8, with a separator byte after each item so that ("ab","c") and ("a","bc") differ.
        private static class Fnv
        {
            public const ulong Start = 14695981039346656037UL;
            private const ulong Prime = 1099511628211UL;

            public static ulong Add(ulong hash, long item)
            {
                for (int i = 0; i < 8; i++)
                {
                    hash ^= (byte)(item >> (8 * i));
                    hash *= Prime;
                }
                return hash;
            }

            public static ulong Add(ulong hash, string item)
            {
                foreach (byte b in Encoding.UTF8.GetBytes(item))
                {
                    hash ^= b;
                    hash *= Prime;
                }
                hash ^= 0x1F;
                hash *= Prime;
                return hash;
            }
        }
    }
}
