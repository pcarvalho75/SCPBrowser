using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace SCPBrowser.Services
{
    /// <summary>
    /// Fingerprints of what a classification call was made from, so that a stored call is served again only for the
    /// same input. A run's fingerprint covers the run's name and the gene values the classifier reads for it (after the
    /// project's preprocessing, which made those values), the reference (every profile value, its scales and its
    /// held-out cells) and the pass's parameters (method, its settings, key markers, priors, exclusions). Any change to
    /// one of them gives another fingerprint.
    /// </summary>
    public static class ClassificationInputs
    {
        /// <summary>Runs whose gene values are built at once; the classification pass reads them in blocks of the same size.</summary>
        private const int RunsPerBlock = 256;

        /// <summary>A digest of everything of <paramref name="reference"/> a classification reads; "" for no reference.</summary>
        public static string ReferenceDigest(TranscriptomicDatabase reference)
        {
            if (reference == null) return "";
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            Add(hash, reference.ExpressionScale?.ToString() ?? "");
            Add(hash, reference.DetectionScale?.ToString() ?? "");
            foreach (var (name, profile) in (reference.CellTypeProfiles ?? new Dictionary<string, CellTypeProfile>())
                         .OrderBy(kv => kv.Key, StringComparer.Ordinal))
            {
                Add(hash, name);
                Add(hash, profile?.CellCount ?? 0);
                AddValues(hash, profile?.MedianExpression);
                AddValues(hash, profile?.MeanExpression);
                AddValues(hash, profile?.PercentExpressing);
            }
            foreach (var cell in (reference.HeldOutCells ?? new List<HeldOutCell>())
                         .OrderBy(c => c.Run, StringComparer.Ordinal).ThenBy(c => c.Class, StringComparer.Ordinal))
            {
                Add(hash, cell.Run);
                Add(hash, cell.Class);
                Add(hash, cell.Margin);
                Add(hash, cell.OwnCorrelation);
                Add(hash, cell.Call);
            }
            return Convert.ToHexString(hash.GetHashAndReset());
        }

        /// <summary>
        /// The fingerprint of each of <paramref name="runs"/> in <paramref name="data"/>, for a pass with
        /// <paramref name="parameters"/> against the reference of <paramref name="referenceDigest"/>.
        /// </summary>
        public static Dictionary<string, string> RunFingerprints(ProteomicsData data, IEnumerable<string> runs,
            string parameters, string referenceDigest)
        {
            var fingerprints = new Dictionary<string, string>(StringComparer.Ordinal);
            if (data == null) return fingerprints;
            var all = runs.Where(r => !string.IsNullOrEmpty(r)).Distinct(StringComparer.Ordinal).ToList();
            var geneNames = CellTypeClassificationManager.ResolveGeneNames(data);
            for (int start = 0; start < all.Count; start += RunsPerBlock)
            {
                var block = all.Skip(start).Take(RunsPerBlock).ToList();
                var values = CellTypeClassificationManager.ExtractGeneAbundances(data, block, geneNames: geneNames);
                // Each run's fingerprint depends on that run alone, so the block's runs are hashed in parallel.
                var digests = new string[block.Count];
                System.Threading.Tasks.Parallel.For(0, block.Count, i =>
                {
                    string run = block[i];
                    digests[i] = RunFingerprint(run, values[run], parameters, referenceDigest);
                });
                for (int i = 0; i < block.Count; i++)
                    fingerprints[block[i]] = digests[i];
            }
            return fingerprints;
        }

        /// <summary>The fingerprint of one run's <paramref name="values"/> for a pass with <paramref name="parameters"/> against <paramref name="referenceDigest"/>.</summary>
        public static string RunFingerprint(string run, IReadOnlyDictionary<string, double> values,
            string parameters, string referenceDigest)
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            Add(hash, parameters);
            Add(hash, referenceDigest);
            Add(hash, run);
            AddValues(hash, values);
            return Convert.ToHexString(hash.GetHashAndReset(), 0, 16);
        }

        private static void AddValues(IncrementalHash hash, IReadOnlyDictionary<string, double> values)
        {
            if (values == null)
            {
                Add(hash, -1);
                return;
            }
            Add(hash, values.Count);
            foreach (var key in values.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase).ThenBy(k => k, StringComparer.Ordinal))
            {
                Add(hash, key);
                Add(hash, values[key]);
            }
        }

        private static void Add(IncrementalHash hash, string text)
        {
            text ??= "";
            hash.AppendData(BitConverter.GetBytes(text.Length));
            hash.AppendData(Encoding.UTF8.GetBytes(text));
        }

        private static void Add(IncrementalHash hash, int value) => hash.AppendData(BitConverter.GetBytes(value));

        private static void Add(IncrementalHash hash, double value) => hash.AppendData(BitConverter.GetBytes(value));
    }
}
