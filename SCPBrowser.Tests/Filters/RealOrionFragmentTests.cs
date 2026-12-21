using System.Globalization;
using System.Text;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using Xunit.Abstractions;

namespace SCPBrowser.Tests.Filters;

/// <summary>
/// The fragment minimum on the three real Orion results (opt-in, <see cref="OrionDataFactAttribute"/>), against DIA2PLP's
/// reference counts. SCPBrowser filters the rows it lists for the matrices (rule 10); DIA2PLP counts its removed
/// identifications among the admitted (Identified) rows, but writes its precursor sheet from the matrix rows. So at 3
/// fragments alone and at the defaults the protein groups removed, the groups kept, the precursor rows left, the peptide
/// histogram and the unmeasured identifications are DIA2PLP's, while the identification counts and the fragment histogram
/// differ by that population and are written down with the rule named. The fragment bins hold every listed row and its
/// Parallax part.
/// Each comparison goes to the data folder's test-output/orion-fragments folder.
/// </summary>
public sealed class RealOrionFragmentTests(ITestOutputHelper output)
{
    private static ImportOptions Options(ProteinFilterValues values) =>
        values.WriteTo(new ImportOptions { ProteinQuantity = ImportOptions.ProteinGroupQuantity }, SearchEngines.Orion);

    /// <summary>The precursor rows a reading leaves: the rows it lists with their peptide (a row the fragment minimum removes has none).</summary>
    private static int RowsLeft(string path, ImportOptions options)
    {
        int rows = 0;
        OrionResultReader.ReadCountedRows(path, options, row => rows += row.Peptide.Length > 0 ? 1 : 0);
        return rows;
    }

    private static string FragmentBins(ProteinFilterSummary summary) => string.Join(", ", summary.FragmentBins.Select(bin =>
        $"{(bin.Fragments == 0 ? "not measured" : bin.Fragments == ProteinGroupFilter.OverflowBin ? "16+" : bin.Fragments.ToString(CultureInfo.InvariantCulture))} {bin.Kept}/{bin.Removed} ({bin.ParallaxKept}/{bin.ParallaxRemoved})"));

    private static string ReferenceFragmentBins(string file, string setting)
    {
        var lines = File.ReadLines(TestData.RequireFile("filters", "dia2plp-reference", $"{Path.GetFileNameWithoutExtension(file)}__{setting}.summary.txt"))
            .SkipWhile(l => l != "fragment_histogram:").Skip(1).TakeWhile(l => l.StartsWith("bin ", StringComparison.Ordinal));
        return string.Join(", ", lines.Select(l =>
        {
            string body = l["bin ".Length..];
            int kept = body.IndexOf(" kept=", StringComparison.Ordinal);
            var values = body[(kept + 1)..].Split(' ').Select(part => part[(part.IndexOf('=') + 1)..]).ToArray();
            return $"{body[..kept]} {values[0]}/{values[1]} ({values[2]}/{values[3]})";
        }));
    }

    [OrionDataTheory]
    [InlineData(OrionData.Hela)]
    [InlineData(OrionData.K562)]
    [InlineData(OrionData.ThirtyCells)]
    [Trait(TestCategory.Name, TestCategory.Slow)]
    public void AtThreeFragmentsTheGroupsAndPrecursorRowsAreDia2plpsAndTheIdentificationCountsAreNamed(string file)
    {
        string path = OrionData.PathOf(file);
        var off = OrionResultReader.Read(path, Options(ProteinFilterValues.Off), keepFilter: true);
        var record = off.ProteinFilter!;
        var table = off.ProteinQuantMatrix.Keys.ToHashSet(StringComparer.Ordinal);
        int offRows = RowsLeft(path, Options(ProteinFilterValues.Off));
        int added = off.ParallaxAddedPerFile.Values.Sum();
        Assert.True(record.HasFragmentCounts);
        Assert.Equal(Dia2plpReference.Number(file, "off", "precursor_sheet_rows"), offRows);
        var log = new StringBuilder();
        log.AppendLine(CultureInfo.InvariantCulture,
            $"{file}: {offRows} rows listed (identifications counting in their runs), {added} added by Parallax; DIA2PLP {Dia2plpReference.Number(file, "off", "admitted_identifications")} admitted identifications");

        foreach (var (setting, values) in new[] { ("frag3-only", new ProteinFilterValues(-1, 1, 3)), ("default", ProteinFilterValues.NewImportDefaults) })
        {
            var summary = record.Summarize(values, 0);
            var removed = (record.ExcludedGroups(values) ?? new HashSet<string>()).Where(table.Contains).ToHashSet(StringComparer.Ordinal);
            var reference = Dia2plpReference.RemovedGroups(file, setting);
            int left = RowsLeft(path, Options(values));
            var filtered = OrionResultReader.Read(path, Options(values));
            int referenceRemoved = Dia2plpReference.Number(file, setting, "identifications_removed_by_fragments");
            log.AppendLine(CultureInfo.InvariantCulture,
                $"{setting}: SCPBrowser removes {removed.Count} protein-table groups, keeps {summary.KeptGroups}, {left} precursor rows left, " +
                $"{summary.IdentificationsRemovedByFragments} identifications removed by fragments (listed rows), {summary.PrecursorsRemoved} rows removed in all; " +
                $"DIA2PLP removes {reference.Count}, keeps {Dia2plpReference.Number(file, setting, "kept")}, {Dia2plpReference.Number(file, setting, "precursor_sheet_rows")} precursor rows, " +
                $"{referenceRemoved} identifications removed (admitted rows; rule 10)");
            log.AppendLine("  SCPBrowser peptide bins:  " + Dia2plpReference.PeptideBins(summary));
            log.AppendLine("  DIA2PLP peptide bins:     " + Dia2plpReference.PeptideBins(file, setting));
            log.AppendLine("  SCPBrowser fragment bins: " + FragmentBins(summary));
            log.AppendLine("  DIA2PLP fragment bins:    " + ReferenceFragmentBins(file, setting));

            Assert.True(removed.SetEquals(reference));
            Assert.Equal(Dia2plpReference.Number(file, setting, "kept"), summary.KeptGroups);
            Assert.Equal(Dia2plpReference.Number(file, setting, "precursor_sheet_rows"), left);
            Assert.Equal(offRows - left, summary.PrecursorsRemoved);
            Assert.Equal(summary.KeptGroups, filtered.TotalProteinGroups);
            Assert.Equal(offRows, summary.FragmentBins.Sum(bin => bin.Total));
            Assert.Equal(added, summary.FragmentBins.Sum(bin => bin.ParallaxKept + bin.ParallaxRemoved));
            Assert.Equal(Dia2plpReference.PeptideBins(file, setting), Dia2plpReference.PeptideBins(summary));
            Assert.Equal(Dia2plpReference.Number(file, setting, "not_measured"), summary.FragmentBins[0].Total);
        }

        output.WriteLine(log.ToString());
        string folder = TestData.PathOf("test-output", "orion-fragments");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, Path.GetFileNameWithoutExtension(file) + ".txt"), log.ToString());
    }
}
