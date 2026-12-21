using System;
using System.Collections.Generic;
using System.Linq;

namespace SCPBrowser.Services
{
    /// <summary>
    /// The project's database says which runs are the project's. A report file can hold runs the project no longer has:
    /// when a condition is deleted, its runs leave the database but the file stays, shared with the runs that are left.
    /// </summary>
    public static class RegisteredRuns
    {
        /// <summary>
        /// Takes out of <paramref name="data"/>, as just loaded from the project's files, every run that
        /// <paramref name="registered"/> does not hold: from the run list, every per-run map and the quantity matrix (a
        /// protein left with no run goes too), and the counts are made again from what is left. Returns the runs taken
        /// out, in the order they were loaded; nothing changes when every loaded run is registered.
        /// </summary>
        public static List<string> KeepOnly(ProteomicsData data, IReadOnlySet<string> registered)
        {
            var removed = data.RawFileNames.Where(run => !registered.Contains(run)).ToList();
            if (removed.Count == 0)
                return removed;

            var gone = new HashSet<string>(removed, StringComparer.Ordinal);
            data.RawFileNames = data.RawFileNames.Where(run => !gone.Contains(run)).ToList();
            foreach (string run in removed)
            {
                data.ProteinCountPerFile.Remove(run);
                data.PeptideCountPerFile.Remove(run);
                data.TotalIonCurrentPerFile.Remove(run);
                data.TargetProteinRatioPerFile.Remove(run);
                data.ProteinSignalPerFile.Remove(run);
                data.BiologicalConditionPerFile.Remove(run);
                data.ProteinsPerFile.Remove(run);
                data.PeptidesPerFile.Remove(run);
                data.PeptideProteinGroupsPerFile.Remove(run);
                data.ParallaxAddedPerFile.Remove(run);
                data.ParallaxExcludedRuns.Remove(run);
                data.FilterRecordPerFile.Remove(run);
            }
            foreach (string protein in data.ProteinQuantMatrix.Keys.ToList())
            {
                var perRun = data.ProteinQuantMatrix[protein];
                foreach (string run in removed)
                    perRun.Remove(run);
                if (perRun.Count == 0)
                    data.ProteinQuantMatrix.Remove(protein);
            }

            data.TotalRawFiles = data.RawFileNames.Count;
            data.TotalProteinGroups = data.ProteinQuantMatrix.Count;
            if (data.IsGeneMatrix)
            {
                data.TotalPeptides = data.TotalProteinGroups;   // a gene matrix counts genes in the peptides' place
            }
            else if (data.PeptidesPerFile.Count > 0)
            {
                // The distinct peptides of the runs that are left, as the loader counts them over a file's runs.
                var peptides = new HashSet<string>(StringComparer.Ordinal);
                foreach (string run in data.RawFileNames)
                    if (data.PeptidesPerFile.TryGetValue(run, out var sequences))
                        peptides.UnionWith(sequences);
                data.AllPeptideSequences = peptides;
                data.TotalPeptides = peptides.Count;
            }
            return removed;
        }
    }
}
