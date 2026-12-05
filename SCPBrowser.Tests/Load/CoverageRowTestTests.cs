using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.Views;

namespace SCPBrowser.Tests.Load;

/// <summary>
/// The protein coverage reads the rows the report reader keeps (its q-value test) and counts, for each peptide, the
/// distinct runs that detect it, so its peptides are the reader's and its "Cells" never exceed the runs read.
/// </summary>
public sealed class CoverageRowTestTests
{
    private const string Protein = "P1", Accession = "ACC1";

    /// <summary>
    /// Protein P1 in three runs: PEPAK detected twice in r1 (two precursors), PEPBK in r1 and r2, PEPCK only in a row of
    /// r3 that fails the precursor q-value, PEPDK only in a row of r2 that fails the protein-group q-value; P2 elsewhere.
    /// </summary>
    private static async Task<string> WriteReportAsync(string folder)
    {
        var rows = new List<ReportRow>
        {
            new("r1", Protein, "PEPAK", 100),
            new("r1", Protein, "PEPAK", 40),
            new("r1", Protein, "PEPBK", 200),
            new("r2", Protein, "PEPBK", 210),
            new("r2", Protein, "PEPDK", 90, ProteinQValue: 0.5f),
            new("r2", "P2", "PEPZK", 300),
            new("r3", Protein, "PEPCK", 80, QValue: 0.5f),
        };
        string path = Path.Combine(folder, "report.parquet");
        await SyntheticReport.WriteAsync(path, rows);
        return path;
    }

    [Fact]
    public async Task CoverageShowsTheReadersPeptidesAndCountsEachRunOnce()
    {
        string folder = TestData.NewScratchFolder("coverage");
        string report = await WriteReportAsync(folder);
        string fasta = Path.Combine(folder, "proteins.fasta");
        File.WriteAllLines(fasta, [$">sp|{Accession}|P1_TEST test protein", "MSPEPAKLLPEPBKGGPEPCKRRPEPDKW"]);

        // The reader's peptides of P1, over every run it read.
        ProteomicsData loaded = await new ParquetDataService().LoadParquetFileAsync(report, SyntheticReport.Mapping);
        var readerPeptides = loaded.RawFileNames
            .SelectMany(run => loaded.PeptidesPerFile[run])
            .Where(peptide => loaded.PeptideProteinGroupsPerFile.Values.First().TryGetValue(peptide, out var groups)
                              && groups.Contains(Protein))
            .Distinct().Order(StringComparer.Ordinal).ToArray();

        ProteinCoverageResult? coverage = await new ProteinCoverageService()
            .ComputeCoverageAsync(fasta, [report], Protein, Accession, selectedRuns: null);

        Assert.NotNull(coverage);
        Assert.Equal(["PEPAK", "PEPBK"], readerPeptides);
        Assert.Equal(readerPeptides, coverage!.MappedPeptides.Select(p => p.Sequence).Distinct().Order(StringComparer.Ordinal));
        var cells = coverage.MappedPeptides.ToDictionary(p => p.Sequence, p => p.CellCount);
        Assert.Equal(1, cells["PEPAK"]);
        Assert.Equal(2, cells["PEPBK"]);
        Assert.All(cells.Values, count => Assert.InRange(count, 1, loaded.RawFileNames.Count));
        Assert.Equal(140.0, coverage.MappedPeptides.Single(p => p.Sequence == "PEPAK").SummedIntensity);
    }
}
