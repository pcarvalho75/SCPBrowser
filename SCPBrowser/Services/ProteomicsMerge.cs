using System;
using System.Collections.Generic;
using System.Linq;

namespace SCPBrowser.Services
{
    /// <summary>
    /// Puts the data of a project's files together, one after another: search results and Excel matrices by the same rule.
    /// A run belongs to one file. Per-run counts are the sizes of sets built within one file, so a run found in a second one
    /// cannot be put together: added up it would show about double its identifications, and taken from the last file it would
    /// keep values of the first. Two files that claim a run are an error in the project, refused with their names.
    /// </summary>
    public sealed class ProteomicsMerge
    {
        // The file each run came from, for the message.
        private readonly Dictionary<string, string> _fileOfRun = new(StringComparer.Ordinal);
        private ProteomicsData? _data;

        /// <summary>The data of the files added, with the totals of all of them; the first file's own object, filled up with the others.</summary>
        public ProteomicsData Data => _data ?? new ProteomicsData();

        /// <summary>Adds the data of <paramref name="file"/>.</summary>
        /// <exception cref="InvalidOperationException">A run of it is in a file added before; nothing of it was added.</exception>
        public void Add(string file, ProteomicsData data)
        {
            var shared = data.RawFileNames.Where(_fileOfRun.ContainsKey).ToList();
            if (shared.Count > 0)
                throw new InvalidOperationException(
                    $"'{file}' and '{_fileOfRun[shared[0]]}' both contain {shared.Count} of the same run(s): " +
                    $"{string.Join(", ", shared.Take(10))}{(shared.Count > 10 ? $", ... (+{shared.Count - 10} more)" : "")}. " +
                    "Per-run protein counts, peptide counts and the summed precursor quantity cannot be merged across files that share a run. Delete one of the " +
                    $"two imports from the project ({ParquetDataService.DeleteImportPlace}).");
            foreach (var run in data.RawFileNames)
                _fileOfRun[run] = file;

            if (_data == null)
                _data = data;
            else
                AddTo(_data, data);
            _data.TotalRawFiles = _data.RawFileNames.Count;
            _data.TotalProteinGroups = _data.ProteinQuantMatrix.Count;
            _data.TotalPeptides = _data.IsGeneMatrix ? _data.TotalProteinGroups : _data.AllPeptideSequences.Count;
        }

        private static void AddTo(ProteomicsData merged, ProteomicsData data)
        {
            // Files read with different filters: the description names each, so no count claims one filter.
            if (!string.Equals(merged.IdentificationFilter, data.IdentificationFilter, StringComparison.Ordinal)
                && !merged.IdentificationFilter.Split("; ").Contains(data.IdentificationFilter))
                merged.IdentificationFilter = $"{merged.IdentificationFilter}; {data.IdentificationFilter}";
            if (data.ProteinQuantityLabel.Length > 0
                && !merged.ProteinQuantityLabel.Split("; ").Contains(data.ProteinQuantityLabel))
                merged.ProteinQuantityLabel = merged.ProteinQuantityLabel.Length == 0
                    ? data.ProteinQuantityLabel
                    : $"{merged.ProteinQuantityLabel}; {data.ProteinQuantityLabel}";
            merged.RowsAreProteinGroups |= data.RowsAreProteinGroups;

            // One entry per run in each; no run is in both.
            merged.RawFileNames.AddRange(data.RawFileNames);
            AddRuns(merged.ProteinCountPerFile, data.ProteinCountPerFile);
            AddRuns(merged.PeptideCountPerFile, data.PeptideCountPerFile);
            AddRuns(merged.ProteinsPerFile, data.ProteinsPerFile);
            AddRuns(merged.PeptidesPerFile, data.PeptidesPerFile);
            AddRuns(merged.PeptideProteinGroupsPerFile, data.PeptideProteinGroupsPerFile);
            AddRuns(merged.ProteinSignalPerFile, data.ProteinSignalPerFile);
            AddRuns(merged.ParallaxAddedPerFile, data.ParallaxAddedPerFile);
            AddRuns(merged.FilterRecordPerFile, data.FilterRecordPerFile);
            AddRuns(merged.TotalIonCurrentPerFile, data.TotalIonCurrentPerFile);
            AddRuns(merged.BiologicalConditionPerFile, data.BiologicalConditionPerFile);
            merged.ParallaxExcludedRuns.UnionWith(data.ParallaxExcludedRuns);

            foreach (var (protein, values) in data.ProteinQuantMatrix)
            {
                if (!merged.ProteinQuantMatrix.TryGetValue(protein, out var row))
                    merged.ProteinQuantMatrix[protein] = row = new Dictionary<string, double>();
                AddRuns(row, values);
            }
            foreach (var (protein, genes) in data.ProteinToGeneMap)
                merged.ProteinToGeneMap[protein] = genes;
            merged.AllPeptideSequences.UnionWith(data.AllPeptideSequences);
        }

        private static void AddRuns<T>(IDictionary<string, T> merged, IEnumerable<KeyValuePair<string, T>> runs)
        {
            foreach (var (run, value) in runs)
                merged[run] = value;
        }
    }
}
