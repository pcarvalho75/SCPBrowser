using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using Xunit.Abstractions;

namespace SCPBrowser.Tests.Classification;

/// <summary>
/// Classification stops with a message, and labels no cell, when the reference shares too few genes with the data:
/// in the typical cell fewer than 50 genes, or fewer than 30% of the cell's genes, are in the reference.
/// </summary>
public class GeneOverlapGuardTests(ITestOutputHelper output)
{
    private static async Task<(CellTypeClassificationManager manager, string path)> ManagerWithReferenceAsync(IReadOnlyList<string> features)
    {
        string path = await TestProjects.CreateWithReferenceAsync(TestProjects.Reference(features));
        var manager = new CellTypeClassificationManager();
        await manager.LoadDatabaseAsync(path);
        Assert.True(manager.IsReady);
        return (manager, path);
    }

    [Fact]
    public async Task ReferenceKeyedByAccessionsAgainstGeneKeyedDataStopsWithAMessageAndNoLabels()
    {
        var data = TestProjects.GeneData(runs: 10, genes: 200);
        var accessions = Enumerable.Range(0, 200).Select(i => $"Q{i + 10000:D5}").ToList();
        var (manager, path) = await ManagerWithReferenceAsync(accessions);

        var ex = await Assert.ThrowsAnyAsync<InvalidOperationException>(() =>
            manager.GetOrComputePredictionsAsync(data, path, importId: 1, forceRecompute: true));

        output.WriteLine(ex.Message);
        Assert.IsType<GeneOverlapException>(ex);
        Assert.Contains("no cell was labelled", ex.Message);
        Assert.Contains("0 of 200", ex.Message);
        Assert.Contains("GENE0000", ex.Message);   // an example name from each side helps the user see the mismatch
        Assert.Contains("Q10000", ex.Message);
        Assert.False(manager.HasPredictions);
        Assert.Empty(await new SCPBrowser.Services.CellTypeClassificationService(path).LoadCellTypeClassificationsAsync(1));
    }

    [Fact]
    public async Task AGeneKeyedReferenceClassifiesEveryRun()
    {
        var data = TestProjects.GeneData(runs: 10, genes: 200);
        var (manager, path) = await ManagerWithReferenceAsync(Enumerable.Range(0, 200).Select(TestProjects.Gene).ToList());

        var predictions = await manager.GetOrComputePredictionsAsync(data, path, importId: 1, forceRecompute: true);

        Assert.Equal(10, predictions.Count);
        Assert.All(predictions.Values, p => Assert.False(string.IsNullOrEmpty(p.TopCellType)));
    }

    [Fact]
    public async Task TheMessageQuotesOneRealCellWhoseNumbersAgree()
    {
        // Three cells with (genes, genes in the reference) = (100, 0), (200, 100), (300, 50). Two of them have too
        // few, so classification stops. The cell with the median share (50 of 300, 17%) is the one quoted: its counts
        // and its percentage describe the same cell.
        static string Gene(string set, int i) => $"{set}{i:D3}";
        var inReference = Enumerable.Range(0, 50).Select(i => Gene("R", i)).Concat(Enumerable.Range(0, 50).Select(i => Gene("S", i))).ToList();
        var cells = new Dictionary<string, List<string>>
        {
            ["run0"] = Enumerable.Range(0, 100).Select(i => Gene("N", i)).ToList(),
            ["run1"] = inReference.Concat(Enumerable.Range(0, 100).Select(i => Gene("N", i))).ToList(),
            ["run2"] = Enumerable.Range(0, 50).Select(i => Gene("R", i)).Concat(Enumerable.Range(0, 250).Select(i => Gene("N", i))).ToList(),
        };
        var data = new ProteomicsData();
        foreach (var (run, genes) in cells)
        {
            data.RawFileNames.Add(run);
            for (int i = 0; i < genes.Count; i++)
            {
                if (!data.ProteinQuantMatrix.TryGetValue(genes[i], out var perRun))
                    data.ProteinQuantMatrix[genes[i]] = perRun = new Dictionary<string, double>();
                perRun[run] = 1000.0 + i;
                data.ProteinToGeneMap[genes[i]] = genes[i];
            }
        }
        data.TotalRawFiles = cells.Count;
        var (manager, path) = await ManagerWithReferenceAsync(inReference);

        var ex = await Assert.ThrowsAsync<GeneOverlapException>(() =>
            manager.GetOrComputePredictionsAsync(data, path, importId: 1, forceRecompute: true));

        output.WriteLine(ex.Message);
        Assert.Contains("50 of 300 detected genes (17%)", ex.Message);
    }

    [Theory]
    [InlineData(100, 50, true)]    // 50 genes and 50%: enough
    [InlineData(100, 49, false)]   // 49 genes: too few, although 49%
    [InlineData(200, 60, true)]    // exactly 30%
    [InlineData(200, 59, false)]   // 29.5%: too small a share, although 59 genes
    [InlineData(1000, 300, true)]
    public void TheRuleNeedsFiftyGenesAndThirtyPercent(int genes, int inReference, bool enough)
    {
        Assert.Equal(enough, CellTypeClassificationManager.GeneOverlap.IsEnough(genes, inReference));
    }

    [Fact]
    public async Task TheTypicalCellDecidesNotTheWorstOne()
    {
        // Six of ten runs see all 200 genes; four see only 20 (a blank or failed well). The median cell has 200 genes,
        // all in the reference, so classification goes ahead and labels all ten runs.
        var data = TestProjects.GeneData(runs: 10, genes: 200);
        foreach (var (protein, perRun) in data.ProteinQuantMatrix)
            if (int.Parse(protein[1..]) >= 20)
                foreach (string run in new[] { "run00", "run01", "run02", "run03" })
                    perRun.Remove(run);
        var (manager, path) = await ManagerWithReferenceAsync(Enumerable.Range(0, 200).Select(TestProjects.Gene).ToList());

        var predictions = await manager.GetOrComputePredictionsAsync(data, path, importId: 1, forceRecompute: true);

        Assert.Equal(10, predictions.Count);
    }

    [DataFact]
    public async Task AReferenceBuiltFromGroundTruth2LetsAllItsRunsBeClassified()
    {
        var data = GroundTruth2.Data;
        var labels = data.BiologicalConditionPerFile
            .Where(kv => GroundTruth2.Classes.Contains(kv.Value))
            .ToDictionary(kv => kv.Key, kv => kv.Value);
        var parsed = new ReferenceDataService().BuildProteomicReference(data, labels);
        var reference = new TranscriptomicDatabase
        {
            CellTypeProfiles = parsed.CellTypeProfiles.ToDictionary(p => p.CellType),
            CellTypeMetadata = parsed.CellTypeMetadata.ToDictionary(m => m.CellType),
        };
        string path = await TestProjects.CreateWithReferenceAsync(reference);
        var manager = new CellTypeClassificationManager();
        await manager.LoadDatabaseAsync(path);

        var predictions = manager.PredictCellTypesForAllRuns(data);

        Assert.Equal(data.RawFileNames.Count, predictions.Count);
        output.WriteLine($"{predictions.Count} runs classified against a {reference.TotalGenes}-gene reference");
    }

    [Fact]
    public async Task TheDiagnosticsExportCarriesEachCellsOverlap()
    {
        // 150 of the 200 genes of each cell are in the reference: 75%.
        var data = TestProjects.GeneData(runs: 4, genes: 200);
        var (manager, path) = await ManagerWithReferenceAsync(Enumerable.Range(0, 150).Select(TestProjects.Gene).ToList());
        var predictions = await manager.GetOrComputePredictionsAsync(data, path, importId: 1, forceRecompute: true);
        string export = Path.Combine(TestData.NewScratchFolder("diagnostics"), "diagnostics.tsv");

        await manager.ExportClassificationDiagnosticsAsync(export, predictions, data);

        var lines = File.ReadAllLines(export);
        var header = lines[0].Split('\t').ToList();
        int matched = header.IndexOf("GenesMatched"), overlap = header.IndexOf("GeneOverlap");
        Assert.True(overlap > 0, "the export has a GeneOverlap column");
        foreach (var row in lines.Skip(1).Select(l => l.Split('\t')))
        {
            Assert.Equal("150", row[matched]);
            Assert.Equal("0.7500", row[overlap]);
        }
    }
}
