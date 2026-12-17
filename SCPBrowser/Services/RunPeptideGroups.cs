using System;
using System.Collections.Generic;

namespace SCPBrowser.Services
{
    /// <summary>
    /// The protein groups each peptide sequence of one run was identified under, in that run. Most sequences are
    /// identified under one group in the whole report, so the report-wide map, one object shared by every run of the
    /// report, answers for them. A sequence the report identifies under two or more groups is answered from the run's own
    /// record, so that removing a group from a run removes the sequences that run saw only under it, whatever other runs
    /// saw them under.
    /// </summary>
    public sealed class RunPeptideGroups
    {
        public RunPeptideGroups(IReadOnlyDictionary<string, string[]> report, IReadOnlyDictionary<string, string[]>? own = null)
        {
            Report = report ?? throw new ArgumentNullException(nameof(report));
            Own = own;
        }

        /// <summary>Every group each sequence was identified under anywhere in the report.</summary>
        public IReadOnlyDictionary<string, string[]> Report { get; }

        /// <summary>
        /// This run's own groups of the sequences the report identifies under two or more groups; null when the run has
        /// none of them.
        /// </summary>
        public IReadOnlyDictionary<string, string[]>? Own { get; }

        /// <summary>The groups this run identified <paramref name="peptide"/> under; false when no group is on record.</summary>
        public bool TryGetValue(string peptide, out string[] groups)
        {
            if (Own != null && Own.TryGetValue(peptide, out groups!))
                return true;
            return Report.TryGetValue(peptide, out groups!);
        }

        /// <summary>
        /// Adds <paramref name="group"/> to the groups <paramref name="run"/> identified <paramref name="peptide"/> under,
        /// in <paramref name="ownByRun"/> (the runs' own records while a report is read).
        /// </summary>
        internal static void AddOwn(Dictionary<string, Dictionary<string, string[]>> ownByRun, string run, string peptide, string group)
        {
            if (!ownByRun.TryGetValue(run, out var own))
                ownByRun[run] = own = new Dictionary<string, string[]>(StringComparer.Ordinal);
            ref var groups = ref System.Runtime.InteropServices.CollectionsMarshal.GetValueRefOrAddDefault(own, peptide, out bool seen);
            if (!seen)
                groups = new[] { group };
            else if (Array.IndexOf(groups!, group) < 0)
                groups = [.. groups!, group];
        }
    }
}
