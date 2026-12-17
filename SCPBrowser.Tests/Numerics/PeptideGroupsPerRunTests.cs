using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.Views;

namespace SCPBrowser.Tests.Numerics;

/// <summary>
/// A run's peptides are judged by the protein groups that run identified them under. When a report identifies peptide
/// X under P1 in run A and under P2 in run B, removing P1 from A as background removes X from A's peptides even though
/// A keeps P2; B keeps X. A sequence identified under one group in the whole report costs nothing per run: every run
/// shares the report's map.
/// </summary>
public class PeptideGroupsPerRunTests
{
    private const string X = "XPEPTIDEK";

    private static ReportRow Row(string run, string protein, string peptide) => new(run, protein, peptide, 1000, Genes: "G" + protein);

    private static async Task<ProteomicsData> ParseAsync(string label, IReadOnlyList<ReportRow> rows)
    {
        string path = Path.Combine(TestData.NewScratchFolder(label), "report.parquet");
        await SyntheticReport.WriteAsync(path, rows);
        return await new ParquetDataService().LoadParquetFileAsync(path, SyntheticReport.Mapping);
    }

    private static string Groups(ProteomicsData data, string run, string peptide) =>
        data.PeptideProteinGroupsPerFile[run].TryGetValue(peptide, out var groups) ? string.Join("|", groups.Order(StringComparer.Ordinal)) : "none";

    [Fact]
    public async Task RemovingAGroupFromARunRemovesThePeptidesThatRunSawOnlyUnderIt()
    {
        var data = await ParseAsync("peptidegroups-removal", new[]
        {
            // P1 is in both blanks, so it is frequent background and leaves every cell.
            Row("blank1", "P1", "QPEPTIDEK"), Row("blank2", "P1", "QPEPTIDEK"),
            // Run A saw X under P1, and P2 through another peptide; run B saw X under P2.
            Row("A", "P1", X), Row("A", "P2", "YPEPTIDEK"), Row("A", "P3", "ZPEPTIDEK"),
            Row("B", "P2", X), Row("B", "P3", "WPEPTIDEK"),
        });
        foreach (string run in data.RawFileNames)
            data.BiologicalConditionPerFile[run] = run.StartsWith("blank", StringComparison.Ordinal) ? "Blank" : "Cells";
        var settings = new NegativeControlSettings
        {
            Conditions = ["Blank"], RemovalEnabled = true, UseFrequency = true, MinFraction = 0.5, UseIntensity = false,
            PerPlate = false,
        };

        var result = BackgroundRemovalService.Apply(data, BackgroundRemovalService.BuildPlan(data, settings, null, null));

        Assert.Contains("P1", result.RemovedProteinsPerRun["A"]);
        Assert.DoesNotContain(X, result.Cleaned!.PeptidesPerFile["A"]);
        Assert.Equal(2, result.Runs["A"].KeptPeptides);
        Assert.Equal(2, result.Cleaned.PeptideCountPerFile["A"]);
        Assert.Contains(X, result.Cleaned.PeptidesPerFile["B"]);
        Assert.Equal(2, result.Runs["B"].KeptPeptides);
    }

    [Fact]
    public async Task EachRunKeepsTheGroupsItSawASharedPeptideUnder()
    {
        var data = await ParseAsync("peptidegroups-parse", new[]
        {
            Row("A", "P1", X),
            Row("R", "P1", X),                      // R comes back at the end
            Row("B", "P2", X),                      // X now has a second group: A and R had it under P1 only
            Row("C", "P2", X), Row("C", "P1", X),
            Row("D", "P2", "YPEPTIDEK"),
            Row("R", "P2", X),
        });

        Assert.Equal("P1", Groups(data, "A", X));
        Assert.Equal("P2", Groups(data, "B", X));
        Assert.Equal("P1|P2", Groups(data, "C", X));
        Assert.Equal("P1|P2", Groups(data, "R", X));
        Assert.Equal("P2", Groups(data, "D", "YPEPTIDEK"));
        // The report's map holds every group; a run without a shared sequence keeps no record of its own.
        Assert.Equal("P1|P2", string.Join("|", data.PeptideProteinGroupsPerFile["D"].Report[X].Order(StringComparer.Ordinal)));
        Assert.Null(data.PeptideProteinGroupsPerFile["D"].Own);
        Assert.Same(data.PeptideProteinGroupsPerFile["A"].Report, data.PeptideProteinGroupsPerFile["D"].Report);
    }

    [Fact]
    public async Task ARunThatGivesASequenceItsSecondGroupKeepsTheFirstToo()
    {
        var data = await ParseAsync("peptidegroups-first", new[]
        {
            Row("F", "P1", X), Row("F", "P3", X),   // the second group comes in the run that had X under the first
            Row("G", "P1", X),
            Row("H", "P3", "YPEPTIDEK"),
        });

        Assert.Equal("P1|P3", Groups(data, "F", X));
        Assert.Equal("P1", Groups(data, "G", X));
        Assert.Equal("P3", Groups(data, "H", "YPEPTIDEK"));
    }

    [Fact]
    public async Task AReportWithoutSharedSequencesGivesEveryRunTheOneReportMap()
    {
        var data = await ParseAsync("peptidegroups-none", new[]
        {
            Row("A", "P1", X), Row("A", "P2", "YPEPTIDEK"),
            Row("B", "P1", X), Row("B", "P3", "ZPEPTIDEK"),
        });

        Assert.Same(data.PeptideProteinGroupsPerFile["A"], data.PeptideProteinGroupsPerFile["B"]);
        Assert.Null(data.PeptideProteinGroupsPerFile["A"].Own);
        Assert.Equal("P1", Groups(data, "B", X));
    }
}
