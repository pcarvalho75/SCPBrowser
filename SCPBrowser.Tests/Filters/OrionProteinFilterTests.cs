using OrionMS.OrnReading;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using static SCPBrowser.Tests.Infrastructure.OrnFixture;

namespace SCPBrowser.Tests.Filters;

/// <summary>
/// The protein filters on an Orion result: one population, every row SCPBrowser lists that counts in its run (after the
/// Parallax choice), each under its own protein group whether or not it counts toward the group there; a removed group
/// takes all those rows out of the peptide lists, the precursor amounts and every count, while OrnMatrix's cells of the
/// groups kept stay as Orion wrote them; the counts of groups are of the protein table, and the precursor rows removed
/// are counted apart; with every filter off the result reads as before.
/// </summary>
public sealed class OrionProteinFilterTests : IDisposable
{
    private readonly ScratchFolder _scratch = TestData.Scratch("orionfilter-groups");

    public void Dispose() => _scratch.Dispose();

    internal const string A = "P0A001", One = "P0A002", Split = "P0A003", Hidden = "P0A004", Px = "P0A005";

    // A: two peptides (DDDK's run q fails, so it never counts). ONE: one peptide. SPLIT: group q 0.02 in run 1 (the row counts
    // in the run, not toward the group) and 0.008 in run 2. HIDDEN: group q 0.02 and 0.03 in its runs (its cohort group q
    // passes, so the package lists its rows for the matrices), never in the protein table. PX: its
    // only row at group q 0.001 was added by Parallax; without it the group is at 0.02.
    internal static readonly Row[] Planted =
    [
        new(Run1, "AAAK", 2, A, "GA", 0.001, 100f, 0.001, 0.001, 1000f),
        new(Run1, "BBBK", 2, A, "GA", 0.001, 200f, 0.001, 0.001, 1000f),
        new(Run1, "CCCK", 2, One, "GO", 0.001, 300f, 0.004, 0.004, 500f),
        new(Run1, "HHHK", 2, Hidden, "GH", 0.002, 400f, 0.02, 0.001, float.NaN, NoIdentifiedPrecursor),
        new(Run1, "SSSK", 2, Split, "GS", 0.001, 50f, 0.02, 0.008, 70f),
        new(Run1, "PPPK", 2, Px, "GP", 0.001, 30f, 0.001, 0.001, 40f, Provenance: OrnProvenance.Added),
        new(Run2, "AAAK", 2, A, "GA", 0.001, 110f, 0.002, 0.001, 1100f),
        new(Run2, "SSTK", 2, Split, "GS", 0.001, 60f, 0.008, 0.008, 80f),
        new(Run2, "HHHK", 2, Hidden, "GH", 0.003, 410f, 0.03, 0.001, float.NaN, NoIdentifiedPrecursor),
        new(Run2, "DDDK", 2, A, "GA", 0.03, 999f, 0.001, 0.001, 1100f),
        new(Run2, "PPQK", 2, Px, "GP", 0.002, 35f, 0.02, 0.001, 45f),
    ];

    private string Result(string name = "groups.orn")
    {
        string path = Path.Combine(_scratch.Path, name);
        Write(path, new Options { Rows = Planted });
        return path;
    }

    private static ImportOptions Options(double q, int peptides = 1, bool excludeAdded = false) =>
        new() { ProteinQuantity = ImportOptions.ProteinGroupQuantity, ExcludeParallaxAdded = excludeAdded, ProteinGroupQ = q, MinimumPeptides = peptides };

    private static List<string> Sorted(params string[] groups) => groups.Order(StringComparer.Ordinal).ToList();

    private static List<string> Keys(ProteomicsData data) => data.ProteinQuantMatrix.Keys.Order(StringComparer.Ordinal).ToList();

    private static List<string> CountedPeptides(string path, ImportOptions options)
    {
        var peptides = new List<string>();
        OrionResultReader.ReadCountedRows(path, options, row => peptides.Add($"{row.Run}:{row.Peptide}:{row.ProteinGroup}"));
        return peptides;
    }

    [Fact]
    public void AGroupWhoseGroupQNeverPassesTakesItsRowsOutOfThePeptidesAndAmountsWithoutBeingAProteinTableGroup()
    {
        string path = Result();
        var off = OrionResultReader.Read(path, Options(-1), keepFilter: true);
        var on = OrionResultReader.Read(path, Options(0.01));

        Assert.Equal(Sorted(A, One, Px, Split), Keys(off));   // HIDDEN never counts toward its group
        Assert.Contains("HHHK", off.PeptidesPerFile[Run1]);   // ... but its rows count in their runs
        Assert.Equal(1080, off.TotalIonCurrentPerFile[Run1]);   // 100 + 200 + 300 + 400 + 50 + 30
        Assert.Equal(Sorted(A, One, Px, Split), Keys(on));
        Assert.Equal(["AAAK", "BBBK", "CCCK", "PPPK", "SSSK"], on.PeptidesPerFile[Run1].Order());
        Assert.Equal(["AAAK", "PPQK", "SSTK"], on.PeptidesPerFile[Run2].Order());
        Assert.Equal((680.0, 205.0), (on.TotalIonCurrentPerFile[Run1], on.TotalIonCurrentPerFile[Run2]));
        Assert.DoesNotContain(CountedPeptides(path, Options(0.01)), row => row.Contains("HHHK"));   // the coverage index takes these rows

        var summary = off.ProteinFilter!.Summarize(new ProteinFilterValues(0.01, 1, 0), runMinimum: 0);
        Assert.Equal((4, 4, 0, 0), (summary.TotalGroups, summary.KeptGroups, summary.RemovedByQ, summary.RemovedAcrossAll));
        Assert.Equal((2, 2), (summary.PrecursorsRemovedByQ, summary.PrecursorsRemoved));   // HIDDEN's two rows
        Assert.Equal(OrnColumnCatalog.GroupQ.Id, summary.QColumn);
    }

    [Fact]
    public void AGroupsMinimumAndPeptidesTakeItsRowsThatCountInTheirRunButNotTowardIt()
    {
        string path = Result();

        // SPLIT's lowest group q is 0.008 (run 2); at 0.005 it goes, its run 1 row (never toward the group) with it.
        var tight = OrionResultReader.Read(path, Options(0.005), keepFilter: true);
        Assert.Equal(Sorted(A, One, Px), Keys(tight));
        Assert.DoesNotContain("SSSK", tight.PeptidesPerFile[Run1]);
        Assert.Equal(630, tight.TotalIonCurrentPerFile[Run1]);   // 100 + 200 + 300 + 30
        var summary = tight.ProteinFilter!.Summarize(new ProteinFilterValues(0.005, 1, 0), 0);
        Assert.Equal((4, 3, 1, 4), (summary.TotalGroups, summary.KeptGroups, summary.RemovedByQ, summary.PrecursorsRemovedByQ));

        // At 2 peptides SPLIT keeps its two (SSSK counts in run 1, SSTK in run 2); ONE and HIDDEN have one each.
        var peptides = OrionResultReader.Read(path, Options(-1, peptides: 2), keepFilter: true);
        Assert.Equal(Sorted(A, Px, Split), Keys(peptides));
        Assert.DoesNotContain("HHHK", peptides.PeptidesPerFile[Run2]);
        var byPeptides = peptides.ProteinFilter!.Summarize(new ProteinFilterValues(-1, 2, 0), 0);
        Assert.Equal((1, 0, 3), (byPeptides.RemovedByPeptides, byPeptides.PrecursorsRemovedByQ, byPeptides.PrecursorsRemoved));
        Assert.Equal(new PeptideBin(1, 0, 1), byPeptides.PeptideBins.Single(bin => bin.Peptides == 1));   // ONE; HIDDEN is no table group
        Assert.Equal(new PeptideBin(2, 3, 0), byPeptides.PeptideBins.Single(bin => bin.Peptides == 2));
    }

    [Fact]
    public void OrionsCellsOfTheGroupsKeptStayAsOrionWroteThem()
    {
        string path = Result();
        var off = OrionResultReader.Read(path, Options(-1));
        var on = OrionResultReader.Read(path, Options(0.005, peptides: 2));

        foreach (string group in on.ProteinQuantMatrix.Keys)
            Assert.Equal(off.ProteinQuantMatrix[group], on.ProteinQuantMatrix[group]);
        Assert.Equal(new Dictionary<string, double> { [Run1] = 1000, [Run2] = 1100 }, on.ProteinQuantMatrix[A]);
    }

    [Fact]
    public void TheParallaxExclusionActsFirst()
    {
        string path = Result();

        var including = OrionResultReader.Read(path, Options(0.01));
        var excluding = OrionResultReader.Read(path, Options(0.01, excludeAdded: true), keepFilter: true);

        Assert.Contains(Px, including.ProteinQuantMatrix.Keys);   // its added row at 0.001 counts
        Assert.DoesNotContain(Px, excluding.ProteinQuantMatrix.Keys);   // without it PX is at 0.02, a group never in the table
        Assert.DoesNotContain("PPQK", excluding.PeptidesPerFile[Run2]);   // and its other row goes with it
        Assert.Equal(1, excluding.ParallaxAddedPerFile[Run1]);   // the added row is counted either way
        var summary = excluding.ProteinFilter!.Summarize(new ProteinFilterValues(0.01, 1, 0), 0);
        Assert.Equal((3, 0, 3), (summary.TotalGroups, summary.RemovedByQ, summary.PrecursorsRemovedByQ));   // HIDDEN 2, PX 1
    }

    [Fact]
    public void WithEveryFilterOffTheResultReadsAsBefore()
    {
        foreach (string name in new[] { "standard.orn", "planted.orn" })
        {
            string path = Path.Combine(_scratch.Path, name);
            Write(path, name == "standard.orn" ? null : new Options { Rows = Planted });
            var before = OrionResultReader.Read(path, new ImportOptions { ProteinQuantity = ImportOptions.ProteinGroupQuantity });

            foreach (var options in new[] { Options(-1), new ImportOptions { ProteinQuantity = ImportOptions.ProteinGroupQuantity, MinimumFragments = 3 } })
            {
                var off = OrionResultReader.Read(path, options, keepFilter: true);
                Assert.Equal(before.ProteinQuantMatrix.Keys.Order(), off.ProteinQuantMatrix.Keys.Order());
                foreach (var (protein, cells) in before.ProteinQuantMatrix)
                    Assert.Equal(cells, off.ProteinQuantMatrix[protein]);
                Assert.Equal(before.ProteinCountPerFile, off.ProteinCountPerFile);
                Assert.Equal(before.PeptideCountPerFile, off.PeptideCountPerFile);
                Assert.Equal(before.TotalIonCurrentPerFile, off.TotalIonCurrentPerFile);
                Assert.Equal(before.ParallaxAddedPerFile, off.ParallaxAddedPerFile);
                Assert.Equal(before.IdentificationFilter, off.IdentificationFilter);
                Assert.NotNull(off.ProteinFilter);
            }
            Assert.Null(before.ProteinFilter);
        }
    }

    [Fact]
    public async Task TheImportPreviewOfAnOrionResultKeepsItsGroupRecord()
    {
        string path = Result();

        var preview = await new ParquetDataService().ReadImportPreviewAsync(path, SearchEngines.Orion, Options(0.01));

        Assert.Equal(4, preview.ProteinFilter!.TotalGroups);
        Assert.DoesNotContain("HHHK", preview.PeptidesPerFile[Run1]);
        Assert.Equal(2, preview.ProteinFilter.Summarize(ProteinFilterValues.NewImportDefaults, 0).PrecursorsRemovedByQ);   // no fragment counts yet
    }
}
