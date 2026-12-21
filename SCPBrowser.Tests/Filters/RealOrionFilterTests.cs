using System.Globalization;
using System.Text;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using Xunit.Abstractions;

namespace SCPBrowser.Tests.Filters;

/// <summary>
/// The protein filters on the three real Orion results (opt-in, <see cref="OrionDataFactAttribute"/>), against DIA2PLP's
/// reference counts: with every filter off the rows and protein groups SCPBrowser counts are those of the release before
/// the filters (4,685 rows and 885 groups; 69,635 and 5,506; 331,929 and 4,008), and at q 0.01 and at 2 peptides the
/// protein-table groups removed, the groups kept, the precursor rows left and the peptide histogram are DIA2PLP's.
/// Each comparison is written to the data folder's test-output/orion-filters folder.
/// </summary>
public sealed class RealOrionFilterTests
{
    private readonly ITestOutputHelper _output;

    public RealOrionFilterTests(ITestOutputHelper output) => _output = output;

    private static ImportOptions Options(double q, int peptides) =>
        new() { ProteinQuantity = ImportOptions.ProteinGroupQuantity, ProteinGroupQ = q, MinimumPeptides = peptides };

    private static int Rows(string path, ImportOptions options)
    {
        int rows = 0;
        OrionResultReader.ReadCountedRows(path, options, _ => rows++);
        return rows;
    }

    [OrionDataTheory]
    [InlineData(OrionData.Hela, 4_685, 885)]
    [InlineData(OrionData.K562, 69_635, 5_506)]
    [InlineData(OrionData.ThirtyCells, 331_929, 4_008)]
    [Trait(TestCategory.Name, TestCategory.Slow)]
    public void TheGroupsAndRowsRemovedAreDia2plps(string file, int rowsBefore, int groupsBefore)
    {
        string path = OrionData.PathOf(file);
        var off = OrionResultReader.Read(path, Options(-1, 1), keepFilter: true);
        var record = off.ProteinFilter!;
        var table = off.ProteinQuantMatrix.Keys.ToHashSet(StringComparer.Ordinal);
        int offRows = Rows(path, Options(-1, 1));
        var log = new StringBuilder();
        log.AppendLine(CultureInfo.InvariantCulture,
            $"{file}: off {offRows} rows and {table.Count} protein groups (DIA2PLP {Dia2plpReference.Number(file, "off", "precursor_sheet_rows")} rows, {Dia2plpReference.Number(file, "off", "total_protein_groups")} groups)");
        Assert.Equal((rowsBefore, groupsBefore), (offRows, table.Count));
        Assert.Equal(table.Count, record.TotalGroups);
        Assert.Equal(Dia2plpReference.Number(file, "off", "total_protein_groups"), record.TotalGroups);
        Assert.Equal(Dia2plpReference.Number(file, "off", "precursor_sheet_rows"), offRows);

        foreach (var (setting, q, peptides) in new[] { ("q-only", 0.01, 1), ("pep2-only", -1.0, 2) })
        {
            var values = new ProteinFilterValues(q, peptides, 0);
            var summary = record.Summarize(values, 0);
            var removed = record.ExcludedGroups(values)!.Where(table.Contains).ToHashSet(StringComparer.Ordinal);
            var reference = Dia2plpReference.RemovedGroups(file, setting);
            int rows = Rows(path, Options(q, peptides));
            var filtered = OrionResultReader.Read(path, Options(q, peptides));
            log.AppendLine(CultureInfo.InvariantCulture,
                $"{setting}: SCPBrowser removes {removed.Count} protein-table groups, keeps {summary.KeptGroups}, {rows} rows left ({summary.PrecursorsRemoved} removed, {summary.PrecursorsRemovedByQ} by q); " +
                $"DIA2PLP removes {reference.Count}, keeps {Dia2plpReference.Number(file, setting, "kept")}, {Dia2plpReference.Number(file, setting, "precursor_sheet_rows")} precursor rows");
            foreach (string group in removed.Except(reference).Order(StringComparer.Ordinal))
                log.AppendLine("  only SCPBrowser removes " + group);
            foreach (string group in reference.Except(removed).Order(StringComparer.Ordinal))
                log.AppendLine("  only DIA2PLP removes " + group);
            log.AppendLine("  SCPBrowser bins: " + Dia2plpReference.PeptideBins(summary));
            log.AppendLine("  DIA2PLP bins:    " + Dia2plpReference.PeptideBins(file, setting));

            Assert.True(removed.SetEquals(reference));
            Assert.Equal(Dia2plpReference.Number(file, setting, "kept"), summary.KeptGroups);
            Assert.Equal(Dia2plpReference.Number(file, setting, "precursor_sheet_rows"), rows);
            Assert.Equal(offRows - rows, summary.PrecursorsRemoved);
            Assert.Equal(summary.KeptGroups, filtered.TotalProteinGroups);
            Assert.Equal(Dia2plpReference.PeptideBins(file, setting), Dia2plpReference.PeptideBins(summary));
        }

        _output.WriteLine(log.ToString());
        string folder = TestData.PathOf("test-output", "orion-filters");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, Path.GetFileNameWithoutExtension(file) + ".txt"), log.ToString());
    }
}
