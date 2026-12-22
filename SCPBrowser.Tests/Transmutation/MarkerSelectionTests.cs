using System.Windows.Controls;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using TransmutationLearning;

namespace SCPBrowser.Tests.Transmutation;

/// <summary>
/// Which proteins become markers: the thresholds act and are the ones the file states, a protein found in one type only or
/// in a rare type can be one, and cells without proteomics or without a type take no part.
/// </summary>
public class MarkerSelectionTests
{
    private static FeatureSelectionResult Select(TransmutationDataset dataset, FeatureSelectionCriteria? criteria = null, DistilledDataset? labels = null)
    {
        var service = new FeatureSelectionService();
        var result = service.ComputeProteinStatistics(dataset.Filter(0, dataset.CellTypes), dataset, criteria ?? new FeatureSelectionCriteria(), labels);
        service.SelectPassing(result, dataset.ProteinMatrix);
        return result;
    }

    private static ProteomicsData SearchResult(TransmutationDataset planted) =>
        new() { RawFileNames = planted.AllRuns, TotalRawFiles = planted.AllRuns.Count, ProteinQuantMatrix = planted.ProteinMatrix };

    private static int Number(ProteinStatistics protein) => int.Parse(protein.ProteinName[1..]);

    [Fact]
    public void TheChosenQValueDecidesAndIsTheOneInTheFile()
    {
        var dataset = PlantedCells.Create(new[] { 20, 20 }, 400, (p, t) => p < 40 && t == 0 ? 0.7 : 0, (_, _) => 0.9);
        var counts = new List<int>();
        foreach (double q in new[] { 0.10, 0.01, 0.0001 })
        {
            var result = Select(dataset, new FeatureSelectionCriteria { MaxQValue = q });
            Assert.All(result.AllProteinStats.Where(p => p.PassesFilter), p => Assert.True(p.QValue <= q));
            Assert.Contains(FormattableString.Invariant($"##SelectionCriteria:q<={q};det>=30%;delta>=0.50;cells>=3"),
                ProteomicsReferenceExporter.Format(new ProteomicsReferenceExporter().BuildReference(result)).Split(Environment.NewLine));
            counts.Add(result.AllProteinStats.Count(p => p.PassesFilter));
        }

        Assert.True(counts[0] > counts[1] && counts[1] > counts[2], string.Join(", ", counts));
    }

    [Fact]
    public void ProteinsFoundInOneTypeOnlyOrMostlyAreMarkersOfIt()
    {
        // Five types of 20 cells. P0 to P49 in 95% of T0 and nowhere else; P50 to P99 in 90% of T1 and 10% of the others, at one level.
        var dataset = PlantedCells.Create(new[] { 20, 20, 20, 20, 20 }, 300, (_, _) => 0,
            (p, t) => p < 50 ? (t == 0 ? 0.95 : 0) : p < 100 ? (t == 1 ? 0.9 : 0.1) : 0.8, seed: 2);

        var passing = Select(dataset).AllProteinStats.Where(p => p.PassesFilter).ToList();

        // Those near the detection limit of the data do not pass: there, not found does not mean less.
        Assert.InRange(passing.Count(p => Number(p) < 50 && p.BestCellType == "T0"), 42, 50);
        Assert.InRange(passing.Count(p => Number(p) is >= 50 and < 100 && p.BestCellType == "T1"), 42, 50);
        Assert.InRange(passing.Count(p => Number(p) >= 100), 0, 3);
        Assert.All(passing, p => Assert.True(p.PValue < 0.001));
    }

    [Fact]
    public void ARareTypeCanHaveMarkers()
    {
        // T2 is 6 cells of 126, so its markers are found in about 5% of all cells.
        var dataset = PlantedCells.Create(new[] { 60, 60, 6 }, 200, (_, _) => 0, (p, t) => p < 20 ? (t == 2 ? 1 : 0.02) : 0.7, seed: 4);

        var markers = Select(dataset).SelectedMarkers;

        Assert.InRange(markers.Count(m => Number(m) < 20 && m.BestCellType == "T2"), 14, 20);
    }

    [Fact]
    public void WithNothingPlantedHardlyAnythingPasses()
    {
        int passing = Enumerable.Range(1, 5).Sum(seed => Select(
            PlantedCells.Create(new[] { 20, 20, 20 }, 1000, (_, _) => 0, (_, _) => 0.6, seed),
            new FeatureSelectionCriteria { MinSpecificityDelta = 0 }).AllProteinStats.Count(p => p.PassesFilter));

        Assert.InRange(passing, 0, 3);
    }

    [Fact]
    public void AMarkerNeedsThreeCellsOfItsBestTypeAndOfNoOther()
    {
        var dataset = PlantedCells.Create(new[] { 20, 20 }, 60, (p, t) => p < 30 && t == 0 ? 3 : 0, seed: 6);
        // P0: found once in the other type. P1: found in two cells of its best type only.
        foreach (string run in dataset.AllRuns.Where(r => r.StartsWith("r1") && r != "r1_0"))
            dataset.ProteinMatrix["P0"].Remove(run);
        foreach (string run in dataset.AllRuns.Where(r => r is not ("r0_0" or "r0_1")))
            dataset.ProteinMatrix["P1"].Remove(run);

        FeatureSelectionResult With(bool enough) => Select(dataset, new FeatureSelectionCriteria { MaxQValue = 1, MinDetectionRate = 0, RequireEnoughCells = enough });
        bool Passes(FeatureSelectionResult result, string name) => result.AllProteinStats.Single(p => p.ProteinName == name).PassesFilter;

        Assert.True(Passes(With(true), "P0"));
        Assert.False(Passes(With(true), "P1"));
        Assert.True(Passes(With(false), "P1"));
    }

    [Fact]
    public void TwoMarkersOfOneTypeAreKeptAndACopyIsNot()
    {
        var dataset = PlantedCells.Create(new[] { 30, 30 }, 100, (p, t) => p < 40 && p % 2 == t ? 3 : 0, (_, _) => 0.9);
        dataset.AllProteins.Add("P100");
        dataset.ProteinMatrix["P100"] = dataset.ProteinMatrix["P0"].ToDictionary(v => v.Key, v => v.Value * 1.5);

        var markers = Select(dataset).SelectedMarkers.Select(m => m.ProteinName).ToList();

        Assert.Empty(Enumerable.Range(1, 39).Select(i => "P" + i).Except(markers));
        Assert.Single(markers, m => m is "P0" or "P100");
    }

    [Fact]
    public void ClassifiedCellsWithoutProteomicsAreLeftOutAndCounted()
    {
        var planted = PlantedCells.TwoTypes();
        var cells = planted.Classifications.Concat(Enumerable.Range(0, 40)
            .Select(i => new CellClassification { Run = "absent" + i, Labels = i < 39 ? "T1" : "T9", DeltaNext = 0.3 })).ToList();

        var dataset = TransmutationDataset.Join("cells.parquet", "singler.tsv", SearchResult(planted), cells);

        Assert.Equal((20, 40), (dataset.TotalMatchedRuns, dataset.UnmatchedClassifications));
        Assert.Equal(new[] { "T0", "T1" }, dataset.CellTypes);
        Assert.Equal(20, dataset.Filter(0, dataset.CellTypes).TotalRetained);
        Assert.Equal(1, Select(dataset).AllProteinStats.Single(p => p.ProteinName == "P10").BestCellTypeDetection);
    }

    [Fact]
    public void FilesThatShareNoRunAreRefusedWithExamples()
    {
        var planted = PlantedCells.TwoTypes("plate1_");

        var ex = Assert.Throws<InvalidDataException>(() => TransmutationDataset.Join("cells.parquet", "singler.tsv",
            SearchResult(planted), PlantedCells.TwoTypes("other_").Classifications));

        Assert.Contains("\"plate1_0_0\"", ex.Message);
        Assert.Contains("\"other_0_0\"", ex.Message);
    }

    [Fact]
    public void UnassignedCellsAreNoTypeAnywhere()
    {
        var dataset = PlantedCells.TwoTypes();
        var labels = new DistilledDataset { DistillationApplied = true };
        foreach (var cell in dataset.Classifications)
            labels.DistilledLabels[cell.Run] = cell.Run is "r0_0" or "r0_1" or "r1_0" or "r1_1" ? KnnDistillationService.Unassigned : cell.Labels;

        var result = Select(dataset, labels: labels);
        string file = ProteomicsReferenceExporter.Format(new ProteomicsReferenceExporter().BuildReference(result));
        var check = new ValidationService().RunSelfConsistencyCheck(dataset.Classifications, dataset.ProteinMatrix, result.SelectedMarkers, labels.DistilledLabels);

        Assert.Equal(new[] { "T0", "T1" }, result.Source.CellTypes);
        Assert.Equal((16, 4), (result.Source.CellCount, result.Source.CellsUnassigned));
        Assert.All(result.AllProteinStats, p => Assert.Equal(16, p.CellTypeMetrics.Values.Sum(m => m.CellCount)));
        Assert.Contains("Protein\tT0\tT1" + Environment.NewLine, file);
        Assert.Contains("##CellsUnassigned:4", file);
        Assert.Equal((16, 2), (check.TotalCells, check.CellTypes.Count));
    }

    [Fact]
    public void APanelOfProteinsFoundInOneTypeOnlyClassifies()
    {
        var dataset = PlantedCells.Create(new[] { 20, 20, 20 }, 60, (_, _) => 0, (p, t) => p % 3 == t ? 0.8 : 0, seed: 9);

        var result = new ValidationService().RunCrossValidation(dataset.Classifications, dataset.ProteinMatrix, Select(dataset).Retrain);

        Assert.Equal((60, 0), (result.CorrectCells, result.CellsNotScored));
    }

    [Fact]
    public Task TheScreenSaysHowManyPassingProteinsAreLeftOutAsRedundant() => Sta.RunAsync(async () =>
    {
        var dataset = PlantedCells.TwoTypes();
        dataset.AllProteins.Add("P40");
        dataset.ProteinMatrix["P40"] = dataset.ProteinMatrix["P0"].ToDictionary(v => v.Key, v => v.Value * 1.5);
        var window = new TransmutationControl();
        window.ShowDataset(dataset);
        ((Slider)window.FindName("ThresholdSlider")).Value = 0;
        await window.RunFeatureSelectionAsync();

        LogicalButtons.Press(window, "Select Passing");

        string text = ((TextBlock)window.FindName("ProteinStatsCountText")).Text;
        int passing = window.PassingProteins, selected = int.Parse(((TextBlock)window.FindName("SelectedMarkersCountText")).Text);
        Assert.True(selected < passing);
        Assert.Contains($"{passing} pass filter, {passing - selected} of them left out as redundant", text);
    });
}
