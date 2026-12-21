using OrionMS.OrnReading;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using static SCPBrowser.Tests.Infrastructure.OrnFixture;

namespace SCPBrowser.Tests.Filters;

/// <summary>
/// The fragment minimum on an Orion result, through the package's rule (OrnMatrix.PassesFragmentMinimum) on the rows
/// SCPBrowser lists: an identification below the minimum leaves the precursor amounts, the peptide lists and its group's
/// q-value and peptides, while 0 (no measured evidence) and a missing cell pass; a group left with no identification is
/// removed and counts against the fragment filter only; the groups kept keep Orion's cells in every run; the fragment
/// histogram counts every identification with its Parallax part; a minimum of 0, a DIA-NN report and a file without the
/// column change nothing.
/// </summary>
public sealed class OrionFragmentFilterTests : IDisposable
{
    private readonly ScratchFolder _scratch = TestData.Scratch("orionfragments");

    public void Dispose() => _scratch.Dispose();

    private const string A = "P0F001", E = "P0F002", U = "P0F003", P = "P0F004", X = "P0F005";

    // A: 5 and 2 fragments in run 1, 4 in run 2. E: only 1. U: 0 (no measured evidence). NOGK: no group, 1. P: 2 in run 1
    // (added by Parallax), 4 in run 2. X: a missing cell.
    private static readonly Row[] Planted =
    [
        new(Run1, "AAAK", 2, A, "GA", 0.001, 100f, 0.001, 0.001, 1000f, EvidenceFragments: 5),
        new(Run1, "BBBK", 2, A, "GA", 0.001, 200f, 0.001, 0.001, 1000f, EvidenceFragments: 2),
        new(Run1, "EEEK", 2, E, "GE", 0.001, 300f, 0.002, 0.002, 500f, EvidenceFragments: 1),
        new(Run1, "UUUK", 2, U, "GU", 0.002, 400f, 0.003, 0.003, 600f, EvidenceFragments: 0),
        new(Run1, "NOGK", 2, "", "GA;GU", 0.002, 50f, double.NaN, double.NaN, float.NaN, NoPrivateWitness, EvidenceFragments: 1),
        new(Run1, "PPPK", 2, P, "GP", 0.001, 30f, 0.001, 0.001, 40f, Provenance: OrnProvenance.Added, EvidenceFragments: 2),
        new(Run1, "XXXK", 2, X, "GX", 0.001, 70f, 0.001, 0.001, 80f, EvidenceFragments: null),
        new(Run2, "AAAK", 2, A, "GA", 0.001, 110f, 0.002, 0.001, 1100f, EvidenceFragments: 4),
        new(Run2, "PPQK", 2, P, "GP", 0.002, 35f, 0.002, 0.001, 45f, EvidenceFragments: 4),
    ];

    private string Result(bool fragments = true)
    {
        string path = Path.Combine(_scratch.Path, fragments ? "fragments.orn" : "plain.orn");
        Write(path, new Options { Rows = Planted, Fragments = fragments });
        return path;
    }

    private static ImportOptions Options(int fragments, double q = -1, bool excludeAdded = false) =>
        new ProteinFilterValues(q, 1, fragments).WriteTo(
            new ImportOptions { ProteinQuantity = ImportOptions.ProteinGroupQuantity, ExcludeParallaxAdded = excludeAdded }, SearchEngines.Orion);

    private static List<string> Keys(ProteomicsData data) => data.ProteinQuantMatrix.Keys.Order(StringComparer.Ordinal).ToList();

    [Fact]
    public void AnIdentificationBelowTheMinimumLeavesThePeptidesAndAmountsAndAnEmptiedGroupGoes()
    {
        string path = Result();
        var off = OrionResultReader.Read(path, Options(0), keepFilter: true);
        var at3 = OrionResultReader.Read(path, Options(3));

        Assert.Equal([A, E, U, P, X], Keys(off));
        Assert.Equal([A, U, P, X], Keys(at3));   // E's only identification has 1
        Assert.Equal(["AAAK", "UUUK", "XXXK"], at3.PeptidesPerFile[Run1].Order());   // 0 and a missing cell pass
        Assert.Equal(["AAAK", "PPQK"], at3.PeptidesPerFile[Run2].Order());
        Assert.Equal(100 + 400 + 70, at3.TotalIonCurrentPerFile[Run1]);
        Assert.Equal([A, U, P, X], at3.ProteinsPerFile[Run1].Order(StringComparer.Ordinal));   // P's run 1 cell stays Orion's
        Assert.Equal(40, at3.ProteinQuantMatrix[P][Run1]);
        foreach (string group in Keys(at3))
            Assert.Equal(off.ProteinQuantMatrix[group], at3.ProteinQuantMatrix[group]);

        var summary = off.ProteinFilter!.Summarize(new ProteinFilterValues(-1, 1, 3), runMinimum: 0);
        Assert.Equal((5, 4, 0, 0, 1, 1), (summary.TotalGroups, summary.KeptGroups, summary.RemovedByQ, summary.RemovedByPeptides,
            summary.RemovedByFragments, summary.RemovedAcrossAll));
        Assert.Equal((4, 4), (summary.IdentificationsRemovedByFragments, summary.PrecursorsRemoved));   // BBBK, EEEK, NOGK, PPPK
        Assert.Equal(new PeptideBin(1, 4, 0), summary.PeptideBins.Single(bin => bin.Peptides == 1));   // A keeps AAAK only, P PPQK; U, X
        Assert.Equal(new PeptideBin(0, 0, 1), summary.PeptideBins.Single(bin => bin.Peptides == 0));   // E emptied
    }

    [Fact]
    public void TheFragmentHistogramCountsEveryIdentificationWithItsParallaxPart()
    {
        var record = OrionResultReader.Read(Result(), Options(0), keepFilter: true).ProteinFilter!;

        var bins = record.Summarize(new ProteinFilterValues(-1, 1, 3), 0).FragmentBins;

        Assert.Equal(17, bins.Count);   // not measured, 1 to 15, 16+
        Assert.Equal(9, bins.Sum(bin => bin.Total));   // every identification that counts in its run
        Assert.Equal(new FragmentBin(0, 2, 0, 0, 0), bins[0]);   // UUUK (0) and XXXK (missing)
        Assert.Equal(new FragmentBin(1, 0, 2, 0, 0), bins[1]);   // EEEK, NOGK
        Assert.Equal(new FragmentBin(2, 0, 2, 0, 1), bins[2]);   // BBBK, PPPK (added)
        Assert.Equal(new FragmentBin(4, 2, 0, 0, 0), bins[4]);
        Assert.Equal(new FragmentBin(5, 1, 0, 0, 0), bins[5]);
        Assert.Equal(9, record.Summarize(ProteinFilterValues.Off, 0).FragmentBins.Sum(bin => bin.Kept));   // off keeps all

        var excluding = OrionResultReader.Read(Result(), Options(0, excludeAdded: true), keepFilter: true).ProteinFilter!;
        Assert.Equal(8, excluding.Summarize(new ProteinFilterValues(-1, 1, 3), 0).FragmentBins.Sum(bin => bin.Total));   // Parallax first
    }

    [Fact]
    public void FragmentsComeBeforeTheGroupsQValueAndPeptides()
    {
        // At 2 peptides A and P keep two each without the fragment minimum; with it each keeps one, so both go.
        string path = Result();
        var record = OrionResultReader.Read(path, Options(0), keepFilter: true).ProteinFilter!;
        ImportOptions At(int peptides, int fragments) =>
            new ProteinFilterValues(-1, peptides, fragments).WriteTo(new ImportOptions { ProteinQuantity = ImportOptions.ProteinGroupQuantity }, SearchEngines.Orion);

        Assert.Equal([E, U, X], record.ExcludedGroups(new ProteinFilterValues(-1, 2, 0))!.Order(StringComparer.Ordinal));
        Assert.Equal([A, E, U, P, X], record.ExcludedGroups(new ProteinFilterValues(-1, 2, 3))!.Order(StringComparer.Ordinal));
        Assert.Equal([A, P], Keys(OrionResultReader.Read(path, At(2, 0))));
        Assert.Empty(Keys(OrionResultReader.Read(path, At(2, 3))));
        var summary = record.Summarize(new ProteinFilterValues(-1, 2, 3), 0);
        Assert.Equal((1, 4), (summary.RemovedByFragments, summary.RemovedByPeptides));   // E by fragments only
    }

    [Fact]
    public void AMinimumOfZeroAFileWithoutTheColumnAndADiannReportChangeNothing()
    {
        string path = Result(), plain = Result(fragments: false);
        var before = OrionResultReader.Read(path, new ImportOptions { ProteinQuantity = ImportOptions.ProteinGroupQuantity });
        var atZero = OrionResultReader.Read(path, Options(0));
        Assert.Equal(Keys(before), Keys(atZero));
        Assert.Equal(before.PeptideCountPerFile, atZero.PeptideCountPerFile);
        Assert.Equal(before.TotalIonCurrentPerFile, atZero.TotalIonCurrentPerFile);

        var withoutColumn = OrionResultReader.Read(plain, Options(3), keepFilter: true);
        Assert.Equal(Keys(OrionResultReader.Read(plain)), Keys(withoutColumn));
        Assert.False(withoutColumn.ProteinFilter!.HasFragmentCounts);
        Assert.False(withoutColumn.FilterRecordPerFile[Run1].HasFragmentCounts);
        Assert.True(OrionResultReader.Read(path, Options(3)).FilterRecordPerFile[Run1].HasFragmentCounts);
        Assert.Empty(withoutColumn.ProteinFilter.Summarize(new ProteinFilterValues(-1, 1, 3), 0).FragmentBins);
    }

    [Fact]
    public async Task ADiannReportHasNoFragmentFilter()
    {
        string report = Path.Combine(_scratch.Path, "report.parquet");
        await FilterReport.WriteAsync(report, [new("CELL_1", "KEEP", "KA", 10, 0.002f), new("CELL_1", "OTHER", "OA", 20, 0.002f)]);

        var data = await new ParquetDataService().ReadImportPreviewAsync(report, SearchEngines.DiaNn, new ImportOptions { MinimumFragments = 3 });

        Assert.Equal(2, data.TotalProteinGroups);
        Assert.False(data.ProteinFilter!.HasFragmentCounts);
        Assert.Null(data.ProteinFilter.ExcludedGroups(new ProteinFilterValues(-1, 1, 3)));
    }

    [Fact]
    public void ANegativeMinimumIsRefusedBeforeTheRuleIsAsked()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new ProteinFilterValues(-1, 1, -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => OrnMatrix.PassesFragmentMinimum(3, -1));   // the package's own guard
    }
}
