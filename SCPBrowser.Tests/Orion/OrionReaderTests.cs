using OrionMS.OrnReading;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.Views;

namespace SCPBrowser.Tests.Orion;

/// <summary>
/// An Orion result read into the data the rest of the program uses, through Orion's own matrix rules (OrionMS.OrnReader
/// 3.1.0): the rows the package lists for the matrices, counted in a run when their run q passes, a protein group when
/// its group q passes too, and the precursor cell the package gives, the first per precursor in a run. In the fixture
/// (limit 0.01) the package leaves out the decoy, the row not admitted, GLNDTFAVK in run 1 (group_q_cohort 0.02) and
/// QPESLWNIR in run 2 (q_cohort 0.02); WEDLYTPSK in run 1 is listed but its run q 0.03 fails; group B in run 3 has
/// group_q 0.02, so its two rows there count as peptides but not as B.
/// </summary>
public sealed class OrionReaderTests : IDisposable
{
    private readonly ScratchFolder _scratch = TestData.Scratch("orionreader");

    public void Dispose() => _scratch.Dispose();

    private string Fixture(string name, OrnFixture.Options? options = null)
    {
        string path = Path.Combine(_scratch.Path, name);
        OrnFixture.Write(path, options);
        return path;
    }

    private const string A = OrnFixture.GroupA, B = OrnFixture.GroupB, C = OrnFixture.GroupC, K = OrnFixture.GroupK;

    [Fact]
    public void TheFixturesRunsGetTheirProteinsPeptidesAndTotalsByOrionsRules()
    {
        var data = OrionResultReader.Read(Fixture("cells.orn"));

        Assert.Equal(OrnFixture.Runs, data.RawFileNames);
        Assert.Equal([A, B, K], data.ProteinsPerFile[OrnFixture.Run1].Order());
        Assert.Equal([A, B, C, K], data.ProteinsPerFile[OrnFixture.Run2].Order());
        Assert.Equal([A, K], data.ProteinsPerFile[OrnFixture.Run3].Order());
        Assert.Equal(["AEFVLTGHK", "LSDQWNPER", "SYGTEQLAK", "TDLAGNEVYK"], data.PeptidesPerFile[OrnFixture.Run1].Order());
        Assert.Equal(["AEFVLTGHK", "PLMNEGHTK", "SYGTEQLAK", "TDLAGNEVYK", "VTYEGSAIR"], data.PeptidesPerFile[OrnFixture.Run2].Order());
        Assert.Equal(["GLNDTFAVK", "LSDQWNPER", "QPESLWNIR", "SYGTEQLAK"], data.PeptidesPerFile[OrnFixture.Run3].Order());
        Assert.Equal((3, 4, 2), (data.ProteinCountPerFile[OrnFixture.Run1], data.ProteinCountPerFile[OrnFixture.Run2], data.ProteinCountPerFile[OrnFixture.Run3]));
        Assert.Equal((4, 5, 4), (data.PeptideCountPerFile[OrnFixture.Run1], data.PeptideCountPerFile[OrnFixture.Run2], data.PeptideCountPerFile[OrnFixture.Run3]));
        // The per-run total is the sum of the precursor cells: run 2's 700 is TDLAGNEVYK at charge 3, a precursor of its own;
        // run 3's QPESLWNIR has no quantity, a missing cell that adds nothing and still counts as an identification.
        Assert.Equal(1000.0 + 2000 + 3000 + 800, data.TotalIonCurrentPerFile[OrnFixture.Run1]);
        Assert.Equal(1100.0 + 900 + 2500 + 700 + 900 + 300, data.TotalIonCurrentPerFile[OrnFixture.Run2]);
        Assert.Equal(1200.0 + 3800 + 700, data.TotalIonCurrentPerFile[OrnFixture.Run3]);
        Assert.Equal(4, data.TotalProteinGroups);
        Assert.Equal(new Dictionary<string, string> { [A] = "FXGA", [B] = "FXGB", [C] = "FXGC", [K] = "KRT1" }, data.ProteinToGeneMap);
        Assert.DoesNotContain("", data.ProteinQuantMatrix.Keys);                  // the row with an empty group adds no protein
        Assert.Contains("PLMNEGHTK", data.PeptidesPerFile[OrnFixture.Run2]);      // but its peptide counts

        int rows = 0;
        OrionResultReader.ReadCountedRows(Fixture("again.orn"), null, _ => rows++);
        Assert.Equal(4 + 6 + 4, rows);
    }

    [Fact]
    public void APrecursorAddsItsFirstEligibleAmountOnceInARun()
    {
        string path = Fixture("repeated.orn", new OrnFixture.Options
        {
            Provenance = false, EmbedFasta = false,
            Rows =
            [
                new(OrnFixture.Run1, "AEFVLTGHK", 2, A, "FXGA", 0.001, float.NaN, 0.001, 0.001, 1500f),   // no amount: not eligible
                new(OrnFixture.Run1, "AEFVLTGHK", 2, A, "FXGA", 0.002, 100f, 0.001, 0.001, 1500f),
                new(OrnFixture.Run1, "AEFVLTGHK", 2, A, "FXGA", 0.003, 200f, 0.001, 0.001, 1500f),
                new(OrnFixture.Run1, "AEFVLTGHK", 3, A, "FXGA", 0.003, 50f, 0.001, 0.001, 1500f),
                new(OrnFixture.Run2, "AEFVLTGHK", 2, A, "FXGA", 0.001, 400f, 0.001, 0.001, 1600f),
            ],
        });

        var data = OrionResultReader.Read(path);

        Assert.Equal(100.0 + 50, data.TotalIonCurrentPerFile[OrnFixture.Run1]);   // charge 2 once, charge 3 its own
        Assert.Equal(400.0, data.TotalIonCurrentPerFile[OrnFixture.Run2]);        // a new run starts again
    }

    [Fact]
    public void TheOrionVersionAndTheLimitComeFromThePackage()
    {
        string path = Fixture("version.orn", new OrnFixture.Options { OrionVersion = "1.0.0.12", IdentificationQ = 0.05 });

        var description = OrionResultReader.Describe(path);
        using var orn = OrnFile.Open(path);

        Assert.Equal(("1.0.0.12", 0.05), (description.OrionVersion, description.IdentificationQ));
        Assert.Equal(orn.OrionVersion, description.OrionVersion);
        // At the file's limit of 0.05 the rows the 0.01 limit leaves out are in: WEDLYTPSK in run 1 (q 0.03), GLNDTFAVK in
        // run 1 (group_q_cohort 0.02), QPESLWNIR in run 2 (q_cohort 0.02), and group B in run 3 (group_q 0.02).
        var data = OrionResultReader.Read(path);
        Assert.Contains("WEDLYTPSK", data.PeptidesPerFile[OrnFixture.Run1]);
        Assert.Contains("GLNDTFAVK", data.PeptidesPerFile[OrnFixture.Run1]);
        Assert.Contains("QPESLWNIR", data.PeptidesPerFile[OrnFixture.Run2]);
        Assert.Contains(B, data.ProteinsPerFile[OrnFixture.Run3]);
    }

    /// <summary>
    /// Parity: the rows the Orion reader counts, written as a DIA-NN report (each row's run, the group it counts toward,
    /// its peptide, its precursor amount, q-values that pass), give the same runs, proteins, peptides and run totals
    /// through the DIA-NN reader.
    /// </summary>
    [Fact]
    public async Task TheSameRowsAsADiannReportGiveTheSameCountsThroughTheDiannReader()
    {
        string orn = Fixture("cells.orn");
        var rows = new List<ReportRow>();
        // A DIA-NN report has no missing quantity (its reader would add a NaN to the run total): a missing amount is
        // written as 0, which adds nothing, as the missing cell adds nothing on the Orion side.
        OrionResultReader.ReadCountedRows(orn, null, row =>
            rows.Add(new ReportRow(row.Run, row.ProteinGroup, row.Peptide, double.IsFinite(row.PrecursorAmount) ? row.PrecursorAmount : 0,
                Genes: row.ProteinGroup.Length > 0 ? row.Genes : "")));
        string report = Path.Combine(_scratch.Path, "report.parquet");
        await SyntheticReport.WriteAsync(report, rows);

        var orion = OrionResultReader.Read(orn);
        var diann = await new ParquetDataService().LoadParquetFileAsync(report, ColumnMapping.CreateDiannDefault());

        Assert.Equal(orion.RawFileNames, diann.RawFileNames);
        foreach (string run in orion.RawFileNames)
        {
            Assert.Equal(orion.ProteinsPerFile[run].Order(), diann.ProteinsPerFile[run].Order());
            Assert.Equal(orion.PeptidesPerFile[run].Order(), diann.PeptidesPerFile[run].Order());
            Assert.Equal(orion.TotalIonCurrentPerFile[run], diann.TotalIonCurrentPerFile[run]);
        }
        Assert.Equal(orion.TotalProteinGroups, diann.TotalProteinGroups);
        Assert.Equal(orion.TotalPeptides, diann.TotalPeptides);
        Assert.Equal(orion.ProteinToGeneMap, diann.ProteinToGeneMap);
    }
}
