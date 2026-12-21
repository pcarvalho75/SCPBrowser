using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using SCPBrowser.Models;

namespace SCPBrowser.Services
{
    /// <summary>
    /// The project's database says which runs are the project's. A report file can hold runs the project no longer has:
    /// when a condition is deleted, its runs leave the database but the file stays, shared with the runs that are left.
    /// </summary>
    public static class RegisteredRuns
    {
        /// <summary>A run the project registers and the file its import names, which was read and does not hold it.</summary>
        public sealed record RunNotInItsFile(string Run, string File);

        /// <summary>
        /// The runs of <paramref name="registered"/> that the data read from <paramref name="loadedFiles"/> does not hold
        /// although the file of their import is one of those: the file was replaced by another of the same name, for
        /// example. The runs of an import whose file was not read are not here (a missing file is reported on its own).
        /// <paramref name="fileOfImport"/> gives each import's file name. Ordered by file, then run.
        /// </summary>
        public static List<RunNotInItsFile> NotInTheirFiles(ProteomicsData data, IEnumerable<RawFileInfo> registered,
            IReadOnlyDictionary<int, string> fileOfImport, IEnumerable<string> loadedFiles)
        {
            var loadedRuns = new HashSet<string>(data.RawFileNames, StringComparer.Ordinal);
            var read = new HashSet<string>(loadedFiles.Select(path => Path.GetFileName(path) ?? ""), StringComparer.OrdinalIgnoreCase);
            return registered.Where(run => !loadedRuns.Contains(run.RawFileName))
                .Select(run => new RunNotInItsFile(run.RawFileName, fileOfImport.GetValueOrDefault(run.ImportId, "")))
                .Where(run => read.Contains(run.File))
                .Distinct().OrderBy(run => run.File, StringComparer.Ordinal).ThenBy(run => run.Run, StringComparer.Ordinal).ToList();
        }

        /// <summary>
        /// Gives <paramref name="runs"/>, as the project's database holds them, the counts and the signal the loaded data has
        /// for them, so a view that lists them agrees with every other: what the import stored can predate the 1% FDR filter
        /// or be read by another rule. A run <paramref name="data"/> does not hold (its file is missing) keeps what the import
        /// stored. Returns the names of those.
        /// </summary>
        public static HashSet<string> TakeLoadedCounts(IEnumerable<RawFileInfo> runs, ProteomicsData data)
        {
            var asStored = new HashSet<string>(StringComparer.Ordinal);
            foreach (var run in runs)
            {
                if (!data.ProteinCountPerFile.TryGetValue(run.RawFileName, out int proteins))
                {
                    asStored.Add(run.RawFileName);
                    continue;
                }
                run.ProteinCount = proteins;
                run.PeptideCount = data.PeptideCountPerFile.GetValueOrDefault(run.RawFileName);
                run.TotalIonCurrent = data.TotalIonCurrentPerFile.GetValueOrDefault(run.RawFileName);
            }
            return asStored;
        }

        /// <summary>
        /// Takes out of <paramref name="data"/>, as just loaded from the project's files, every run that
        /// <paramref name="registered"/> does not hold: from the run list, every per-run map and the quantity matrix (a
        /// protein no run left holds goes too, <see cref="ProteomicsData.IdentifiedIn"/>), and the counts are made again
        /// from what is left. Returns the runs taken out, in the order they were loaded; nothing changes when every loaded
        /// run is registered.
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
            foreach (var perRun in data.ProteinQuantMatrix.Values)
                foreach (string run in removed)
                    perRun.Remove(run);
            var empty = data.ProteinQuantMatrix.Where(row => row.Value.Count == 0).Select(row => row.Key).ToList();
            var stays = data.IdentifiedIn(data.RawFileNames, empty);
            foreach (string protein in empty)
                if (!stays.Contains(protein))
                    data.ProteinQuantMatrix.Remove(protein);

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
