using System.Windows.Media;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Classification;

/// <summary>
/// "Unassigned", "Ambiguous" and "Undetermined" say that a cell was put in no class. They are never compared as cell types:
/// not as populations in BioTessera, and not as columns of the gene presence export.
/// </summary>
public class CellsInNoClassTests
{
    private static readonly string[] Labels = ["A", "Unassigned", "B", "Ambiguous", "Undetermined", "A", "unassigned", "B"];

    private static Dictionary<string, CellTypePredictionResult> Predictions(IReadOnlyList<string> runs) =>
        runs.Select((run, i) => (run, i)).ToDictionary(x => x.run, x => new CellTypePredictionResult
        {
            TopCellType = Labels[x.i % Labels.Length], Confidence = 1.0, Scores = new Dictionary<string, CellTypeScore>(),
        });

    [Fact]
    public void BioTesseraGetsNoPopulationForThem()
    {
        var runs = Enumerable.Range(0, Labels.Length).Select(i => $"run{i}").ToList();
        var populations = Sta.Run(() =>
        {
            var explorer = new PeptideTicControl();
            explorer.SetCellTypePredictions(Predictions(runs), new Dictionary<string, Color>());
            return explorer.GetBioTesseraPopulations();
        });

        Assert.Equal(new Dictionary<string, string> { ["run0"] = "A", ["run2"] = "B", ["run5"] = "A", ["run7"] = "B" }, populations);
    }

    [Fact]
    public async Task TheGenePresenceExportHasNoColumnForThem()
    {
        var genes = Enumerable.Range(0, 30).Select(TestProjects.Gene).ToList();
        string path = await TestProjects.CreateWithReferenceAsync(TestProjects.Reference(genes, ["A", "B"]));
        var data = TestProjects.GeneData(8, 30);
        await TestProjects.AddRunsAsync(path, data.RawFileNames, "Standard");
        var manager = new CellTypeClassificationManager();
        await manager.LoadDatabaseAsync(path);
        string file = Path.Combine(TestData.NewScratchFolder("genepresence"), "presence.tsv");
        await manager.ExportGenePresenceByCellTypeAsync(file, Predictions(data.RawFileNames), data, null, path);
        SqlitePools.Release(path);

        string header = File.ReadLines(file).First(l => l.StartsWith("Gene\t", StringComparison.Ordinal));
        Assert.Equal(new[] { "Prot_A", "Prot_B" }, header.Split('\t').Where(c => c.StartsWith("Prot_", StringComparison.Ordinal)));
        foreach (string outcome in new[] { "nassigned", "Ambiguous", "Undetermined" })
            Assert.DoesNotContain(outcome, header);
    }
}
