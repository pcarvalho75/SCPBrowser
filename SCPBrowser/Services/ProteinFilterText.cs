namespace SCPBrowser.Services;

/// <summary>Methods text for the filters and measured columns of one imported result.</summary>
public static class ProteinFilterText
{
    /// <summary>Methods for the imports that contributed the selected runs, in input order.</summary>
    public static IReadOnlyList<string> LinesForRuns(ProteomicsData? data, IEnumerable<string>? runs = null) =>
        data == null ? Array.Empty<string>() : data.FilterRecords(runs).Select(record =>
            record.FileName + " \u00b7 " + Build(record.Values, record.QColumn, record.HasPeptideLists,
                record.HasFragmentCounts, record.Engine)).ToArray();

    public static string Build(ProteinFilterValues values, string? qColumn, bool hasPeptideLists,
        bool hasFragmentCounts, string engine)
    {
        string groups = DescribeGroups(values, qColumn, hasPeptideLists);
        string fragments = DescribeFragments(values, hasFragmentCounts, engine);
        return fragments.Length == 0 ? groups : groups + " " + fragments;
    }

    private static string DescribeGroups(ProteinFilterValues values, string? qColumn, bool hasPeptideLists)
    {
        bool hasQ = !string.IsNullOrWhiteSpace(qColumn);
        bool filterQ = hasQ && values.FiltersQ;
        bool filterPeptides = hasPeptideLists && values.FiltersPeptides;
        string qReason = hasQ
            ? "Not filtered by protein q-value (filtering disabled)."
            : "Not filtered by protein q-value (no protein q-values in this input).";

        if (filterPeptides)
        {
            string minimum = FormattableString.Invariant($"with at least {values.MinimumPeptides} peptides.");
            return filterQ
                ? FormattableString.Invariant($"Protein groups filtered at {qColumn} <= {values.ProteinGroupQ} ") + minimum
                : "Protein groups filtered to those " + minimum + " " + qReason;
        }

        string method = filterQ
            ? FormattableString.Invariant($"Protein groups filtered at {qColumn} <= {values.ProteinGroupQ}.")
            : qReason;
        if (values.FiltersPeptides)
            method += " Minimum peptides could not be applied (no peptide lists in this input).";
        return method;
    }

    private static string DescribeFragments(ProteinFilterValues values, bool hasFragmentCounts, string engine)
    {
        if (engine == SearchEngines.DiaNn)
            return "The co-eluting fragment filter does not apply to DIA-NN files.";
        if (engine != SearchEngines.Orion || !values.FiltersFragments)
            return string.Empty;
        if (!hasFragmentCounts)
            return "Co-eluting fragment counts are unavailable in this input.";

        return FormattableString.Invariant(
            $"After Orion's identification q-value cut, identifications with fewer than {values.MinimumFragments} measured co-eluting fragments (evidence_fragments) were removed.")
            + " Unmeasured identifications were retained. The original q-values were retained, so the FDR is a nominal bound on the kept list."
            + " Protein groups with no identifications left in any run were removed. A protein group that keeps an identification"
            + " in one run is counted, with its quantity, in every run where Orion lists it, also where none of its identifications"
            + " has the minimum. Protein quantities are reported as Orion computed them.";
    }
}
