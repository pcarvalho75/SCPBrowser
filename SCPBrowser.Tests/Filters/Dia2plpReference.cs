using System.Globalization;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Filters;

/// <summary>
/// DIA2PLP's reference counts on the five kept files (the data folder's filters/dia2plp-reference, one summary and one
/// removed-groups list per input and setting: off, q-only, pep2-only, frag3-only, default), read for the comparisons of
/// the opt-in tests.
/// </summary>
internal static class Dia2plpReference
{
    private static string PathOf(string file, string setting, string kind) =>
        TestData.RequireFile("filters", "dia2plp-reference", $"{Path.GetFileNameWithoutExtension(file)}__{setting}.{kind}");

    /// <summary>The protein groups DIA2PLP removes from <paramref name="file"/> at <paramref name="setting"/>.</summary>
    public static HashSet<string> RemovedGroups(string file, string setting) =>
        File.ReadLines(PathOf(file, setting, "removed-groups.tsv")).Skip(1).Select(line => line.Split('\t')[0]).ToHashSet(StringComparer.Ordinal);

    /// <summary>A whole-number line of DIA2PLP's summary ("total_protein_groups", "kept", "precursor_sheet_rows").</summary>
    public static int Number(string file, string setting, string key)
    {
        string line = File.ReadLines(PathOf(file, setting, "summary.txt")).First(l => l.StartsWith(key + ": ", StringComparison.Ordinal));
        return int.Parse(line[(key.Length + 2)..], CultureInfo.InvariantCulture);
    }

    /// <summary>DIA2PLP's peptide histogram as "bin kept/removed", joined by ", " (the lines after "peptide_histogram:").</summary>
    public static string PeptideBins(string file, string setting)
    {
        var bins = File.ReadLines(PathOf(file, setting, "summary.txt"))
            .SkipWhile(l => l != "peptide_histogram:").Skip(1).TakeWhile(l => l.StartsWith("bin ", StringComparison.Ordinal))
            .Select(l =>
            {
                var parts = l.Split(' ');
                return $"{parts[1]} {parts[2]["kept=".Length..]}/{parts[3]["removed=".Length..]}";
            });
        return string.Join(", ", bins);
    }

    /// <summary>SCPBrowser's peptide histogram in the same words.</summary>
    public static string PeptideBins(ProteinFilterSummary summary) => string.Join(", ", summary.PeptideBins.Select(bin =>
        $"{(bin.Peptides switch { null => "unavailable", ProteinGroupFilter.OverflowBin => "16+", int n => n.ToString(CultureInfo.InvariantCulture) })} {bin.Kept}/{bin.Removed}"));
}
