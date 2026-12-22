using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using TransmutationLearning;
using Xunit.Abstractions;

namespace SCPBrowser.Tests.Classification;

/// <summary>A marker panel exported by TransmutationLearning is imported by SCPBrowser and classifies there, with every method.</summary>
public class MarkerPanelTests(ITestOutputHelper output)
{
    [Fact]
    public async Task APanelExportedByTransmutationLearningClassifiesNewCellsWithEveryMethod()
    {
        // Three classes of 40 cells and 600 genes, in protein groups P0000, P0001, ...; the first 20 cells of each class make the panel.
        var all = TestProjects.ClassData(3, 40, 600, seed: 21);
        // No cell of C1 holds GENE0000, a gene of C0: the file gives C1 a detection of 0 and no expression.
        foreach (string run in all.RawFileNames.Where(run => all.BiologicalConditionPerFile[run] == "C1"))
            all.ProteinQuantMatrix["P0000"].Remove(run);
        static bool IsForThePanel(string run) => int.Parse(run[^2..]) < 20;
        var labels = all.RawFileNames.Where(IsForThePanel)
            .Select(run => new CellClassification { Run = run, Labels = all.BiologicalConditionPerFile[run], DeltaNext = 0.2 }).ToList();
        var dataset = TransmutationDataset.Join("cells.parquet", "singler.tsv", all, labels);
        var service = new FeatureSelectionService();
        var panel = service.ComputeProteinStatistics(dataset.Filter(0, dataset.CellTypes), dataset, new FeatureSelectionCriteria());
        service.SelectPassing(panel, dataset.ProteinMatrix);
        foreach (var type in panel.AllProteinStats.Where(p => p.IsSelected).GroupBy(p => p.BestCellType))
            foreach (var protein in type.Skip(20).Where(p => p.ProteinName != "GENE0000"))
                protein.IsSelected = false;
        service.UpdateSelectedMarkers(panel);
        Assert.Contains(panel.SelectedMarkers, m => m.ProteinName == "GENE0000");
        string pref = Path.Combine(TestData.NewScratchFolder("panel"), "panel.pref");
        var exporter = new ProteomicsReferenceExporter();
        exporter.Export(exporter.BuildReference(panel), pref);

        string project = await TestProjects.CreateWithReferenceAsync(TestProjects.Reference(["G1", "G2"]));
        await TestProjects.AddRunsAsync(project, all.RawFileNames, ClassifierMethods.Profile);
        await new ReferenceDataService().WriteProteomicsReferenceAsync(project, pref);
        var reference = await new ReferenceDataService().LoadTranscriptomicDataAsync(project);
        Assert.True(reference.IsMarkerPanel);
        Assert.False(reference.CellTypeProfiles["C1"].MedianExpression.ContainsKey("GENE0000"));

        var cells = new ProteomicsData
        {
            RawFileNames = all.RawFileNames.Where(run => !IsForThePanel(run)).ToList(),
            TotalRawFiles = 60,
            ProteinToGeneMap = all.ProteinToGeneMap,
            ProteinQuantMatrix = all.ProteinQuantMatrix
        };
        foreach (string method in ClassifierMethods.All)
        {
            await new ProjectDatabaseService(project).SetSettingAsync("classification_method", method);
            var manager = new CellTypeClassificationManager();
            await manager.LoadDatabaseAsync(project);

            var calls = await manager.GetOrComputePredictionsAsync(cells, project, importId: 1, forceRecompute: true);   // as Reclassify does

            int right = calls.Count(c => c.Value.TopCellType == all.BiologicalConditionPerFile[c.Key]);
            output.WriteLine($"{method}: {right} of {calls.Count} new cells right with {panel.TotalMarkersSelected} markers");
            Assert.True(right >= 54, $"{method}: {right} of {calls.Count} right");
            Assert.All(calls.Values, call => Assert.Equal((method, panel.TotalMarkersSelected), (call.ScorerMethod, call.PanelSize)));
        }
        SqlitePools.Release(project);
    }
}
