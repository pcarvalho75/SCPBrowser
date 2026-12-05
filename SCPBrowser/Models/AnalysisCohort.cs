using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using SCPBrowser.Services;

namespace SCPBrowser.Models
{
    /// <summary>
    /// The settings beyond the protein cutoffs that decide which runs an analysis covers: the contaminant-ratio cutoff,
    /// Hide Grey Dots, the plates ticked in the plate bar, and the excluded runs with the reason recorded for each. The
    /// analysis report prints its lines and the state dump holds the same values (view "Cohort"), so the two cannot say
    /// different things.
    /// </summary>
    /// <param name="ContaminantCutoff">The contaminant-ratio cutoff as a fraction; 1 means not filtered.</param>
    /// <param name="RunsAboveContaminantCutoff">Runs the last filter pass left out for their contaminant ratio.</param>
    /// <param name="HideGreyDots">Whether unticked populations are hidden, and so left out of the embedding.</param>
    /// <param name="PlatesTicked">Names of the plates ticked in the plate bar, in ordinal order.</param>
    /// <param name="PlateCount">Plates the project has.</param>
    /// <param name="Exclusions">Excluded runs with their reason ("" when none was recorded), in ordinal order of run.</param>
    public sealed record AnalysisCohort(
        double ContaminantCutoff,
        int RunsAboveContaminantCutoff,
        bool HideGreyDots,
        IReadOnlyList<string> PlatesTicked,
        int PlateCount,
        IReadOnlyList<KeyValuePair<string, string>> Exclusions)
    {
        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        /// <summary>The cutoff in full (the filter compares it unrounded), or "not filtered".</summary>
        public string ContaminantText => ContaminantCutoff >= 1.0
            ? "not filtered"
            : string.Format(Inv, "{0} or less ({1} runs above it)", ContaminantCutoff.ToString("R", Inv), RunsAboveContaminantCutoff);

        public string HideGreyDotsText => HideGreyDots ? "on (unticked populations left out of the embedding)" : "off";

        public string PlatesText => string.Format(Inv, "{0} ({1} of {2})",
            PlatesTicked.Count == 0 ? "none" : string.Join(", ", PlatesTicked), PlatesTicked.Count, PlateCount);

        public string ExclusionsText => Exclusions.Count.ToString(Inv);

        /// <summary>The four lines of the report, label and value.</summary>
        public IEnumerable<(string Label, string Value)> ReportLines()
        {
            yield return ("Contaminant ratio cutoff", ContaminantText);
            yield return ("Hide Grey Dots", HideGreyDotsText);
            yield return ("Plates in the plate bar", PlatesText);
            yield return ("Excluded runs", ExclusionsText);
        }

        /// <summary>One line per excluded run: its name and the reason recorded for it.</summary>
        public IEnumerable<string> ExclusionLines() =>
            Exclusions.Select(e => $"{e.Key}: {(string.IsNullOrEmpty(e.Value) ? "no reason recorded" : e.Value)}");

        /// <summary>The cohort as a view of the state dump: the runs the filter pass kept, and the four values as facts.</summary>
        public ViewState ToViewState(ProteomicsData? filtered) => new()
        {
            View = "Cohort",
            HasData = filtered != null,
            RunsShown = ViewState.Sorted(filtered?.RawFileNames),
            RunsExcluded = ViewState.Sorted(Exclusions.Select(e => e.Key)),
            DataVersion = filtered == null ? string.Empty : ViewState.Fingerprint(filtered),
            Facts =
            {
                ["contaminantCutoff"] = ContaminantText,
                ["hideGreyDots"] = HideGreyDotsText,
                ["plates"] = PlatesText,
                ["excludedRuns"] = ExclusionsText,
                ["exclusions"] = string.Join("; ", ExclusionLines()),
            },
        };
    }
}
