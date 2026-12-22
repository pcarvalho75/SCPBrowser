using System.Windows.Controls;
using SCPBrowser.Tests.Infrastructure;
using TransmutationLearning;
using Xunit.Abstractions;

namespace SCPBrowser.Tests.Transmutation;

/// <summary>
/// The cross-validation of a panel repeats the choice of the markers, and the distillation, on the training cells of each
/// fold, and compares the held-out cells with their original labels.
/// </summary>
public class CrossValidationTests(ITestOutputHelper output)
{
    private static readonly FeatureSelectionCriteria Loose = new() { MaxQValue = 1, MinSpecificityDelta = 0.4 };

    private static FilteredDataset All(TransmutationDataset dataset) => dataset.Filter(0, dataset.CellTypes);

    private static FeatureSelectionResult Select(TransmutationDataset dataset, FeatureSelectionCriteria criteria, DistilledDataset? labels = null)
    {
        var service = new FeatureSelectionService();
        var result = service.ComputeProteinStatistics(All(dataset), dataset, criteria, labels);
        service.SelectPassing(result, dataset.ProteinMatrix);
        return result;
    }

    [Fact]
    public void LabelsThatMeanNothingAreGuessedAtChance()
    {
        double heldOut = 0, leaking = 0;
        for (int seed = 1; seed <= 4; seed++)
        {
            var dataset = PlantedCells.Create(new[] { 20, 20 }, 2000, (_, _) => 0, (_, _) => 0.9, seed);
            var panel = Select(dataset, Loose);
            var labels = dataset.Classifications.ToDictionary(c => c.Run, c => c.Labels);
            var markers = panel.SelectedMarkers.Select(m => m.ProteinName).ToList();
            var service = new ValidationService();

            heldOut += service.RunCrossValidation(dataset.Classifications, dataset.ProteinMatrix, panel.Retrain).Accuracy / 4;
            leaking += service.RunCrossValidation(dataset.Classifications, dataset.ProteinMatrix, _ => new TrainedPanel(labels, markers)).Accuracy / 4;
        }

        output.WriteLine($"markers chosen in each fold {heldOut:P1}, markers chosen with all cells {leaking:P1}");
        Assert.InRange(heldOut, 0.35, 0.65);
        Assert.True(leaking > 0.8, "the made data no longer show what choosing the markers with all cells does");
    }

    [Theory]
    [InlineData(0.75)]
    [InlineData(0.8)]
    [InlineData(1.0)]
    public void APlantedSignalGivesTheSameAsAnIndependentNestedRun(double shift)
    {
        var dataset = PlantedCells.Create(new[] { 25, 15 }, 800, (p, t) => p < 40 && t == 0 ? shift : 0, (_, _) => 0.8, seed: 3);
        var criteria = new FeatureSelectionCriteria { MinSpecificityDelta = 0.25 };

        var result = new ValidationService().RunCrossValidation(dataset.Classifications, dataset.ProteinMatrix, Select(dataset, criteria).Retrain);

        // The same folds on files of their own: the held-out cells are not in the data the markers come from.
        int correct = 0;
        foreach (var held in ValidationService.BalancedFolds(dataset.Classifications, 5))
        {
            var runs = held.Select(c => c.Run).ToHashSet();
            var train = new TransmutationDataset
            {
                Classifications = dataset.Classifications.Where(c => !runs.Contains(c.Run)).ToList(),
                CellTypes = dataset.CellTypes,
                AllProteins = dataset.AllProteins,
                ProteinMatrix = dataset.ProteinMatrix.ToDictionary(p => p.Key, p => p.Value.Where(v => !runs.Contains(v.Key)).ToDictionary())
            };
            var markers = Select(train, criteria).SelectedMarkers.Select(m => m.ProteinName).ToList();
            correct += held.Count(cell => markers.Count > 0 && train.CellTypes.MaxBy(type => LogLikelihood(train, markers, type, cell.Run, dataset)) == cell.Labels);
        }

        output.WriteLine($"shift {shift}: {result.CorrectCells} of {result.TotalCells}, independent run {correct}");
        Assert.Equal(correct, result.CorrectCells);
        Assert.InRange(correct, 5, 40);
    }

    /// <summary>The rule of the classifier, written out for one type and one cell.</summary>
    private static double LogLikelihood(TransmutationDataset train, List<string> markers, string type, string run, TransmutationDataset all)
    {
        double sum = 0;
        foreach (string marker in markers)
        {
            var row = train.ProteinMatrix[marker];
            var byType = train.CellTypes.ToDictionary(t => t, t => train.Classifications.Where(c => c.Labels == t && row.ContainsKey(c.Run)).Select(c => Math.Log2(row[c.Run])).ToList());
            double overall = byType.Values.Where(v => v.Count > 0).Average(v => v.Average());
            var means = byType.ToDictionary(t => t.Key, t => t.Value.Append(overall).Average());
            double spread = (0.25 + byType.Sum(t => t.Value.Sum(v => Math.Pow(v - means[t.Key], 2)))) / (byType.Values.Sum(v => v.Count) - byType.Count + 1);
            double rate = (byType[type].Count + 1.0) / (train.Classifications.Count(c => c.Labels == type) + 2);
            sum += all.ProteinMatrix[marker].TryGetValue(run, out double value)
                ? Math.Log(rate) - Math.Pow(Math.Log2(value) - means[type], 2) / (2 * spread)
                : Math.Log(1 - rate);
        }
        return sum;
    }

    [Fact]
    public void EveryRunGivesTheSameNumberAndEveryFoldTheSameMixOfTypes()
    {
        var dataset = PlantedCells.Create(new[] { 23, 11, 6 }, 100, (p, t) => p < 30 && p % 3 == t ? 1 : 0, (_, _) => 0.6, seed: 5);
        var service = new ValidationService();
        var panel = Select(dataset, Loose);

        var results = Enumerable.Range(0, 3).Select(_ => service.RunCrossValidation(dataset.Classifications, dataset.ProteinMatrix, panel.Retrain)).ToList();
        Assert.Single(results.Select(r => string.Join(" ", r.FoldAccuracies)).Distinct());

        var folds = ValidationService.BalancedFolds(dataset.Classifications, 5);
        Assert.All(folds, fold => Assert.Equal(8, fold.Count));
        foreach (var (type, count) in new[] { ("T0", 23), ("T1", 11), ("T2", 6) })
            Assert.All(folds, fold => Assert.InRange(fold.Count(c => c.Labels == type), count / 5, count / 5 + 1));
    }

    [Fact]
    public void ACellThatCannotBeScoredIsCountedAndIsNotCorrect()
    {
        var dataset = PlantedCells.TwoTypes();
        foreach (var row in dataset.ProteinMatrix.Values)
        {
            row.Remove("r0_0");
            row.Remove("r1_0");
        }

        var result = new ValidationService().RunCrossValidation(dataset.Classifications, dataset.ProteinMatrix, Select(dataset, new FeatureSelectionCriteria()).Retrain);

        Assert.Equal((2, 18, 20, 0.9), (result.CellsNotScored, result.CorrectCells, result.TotalCells, result.Accuracy));
        Assert.Equal(0.5, result.LargestTypeShare);
    }

    [Fact]
    public void WithoutAMarkerInAnyFoldThereIsNoNumber()
    {
        var dataset = PlantedCells.TwoTypes();
        var criteria = new FeatureSelectionCriteria { MinSpecificityDelta = 50 };

        var result = new ValidationService().RunCrossValidation(dataset.Classifications, dataset.ProteinMatrix, Select(dataset, criteria).Retrain);

        Assert.False(result.IsValid);
        Assert.Contains("In none of the 5 folds", result.ErrorMessage);
    }

    [Fact]
    public void TheDistillationIsRepeatedOnTheTrainingCellsAlone()
    {
        var dataset = PlantedCells.Create(new[] { 20, 20 }, 200, (p, t) => p < 60 && p % 2 == t ? 2 : 0, seed: 7);
        var expected = new ExpectedDistribution { RankedCellTypes = { "T0", "T1" }, Proportions = new() { ["T0"] = 0.5, ["T1"] = 0.5 } };
        var smart = new IterativeDistillationService().RunIterativeDistillation(dataset.Classifications, dataset.ProteinMatrix, expected,
            new IterativeDistillationSettings { ProtectionRank = 0 });
        Assert.NotEmpty(smart.AutoSelectedMarkers);

        var panel = Select(dataset, new FeatureSelectionCriteria(), smart.FinalLabels);
        var training = dataset.Classifications.Where((_, i) => i % 4 != 0).ToList();
        var trained = panel.Retrain(training);

        Assert.Equal(training.Select(c => c.Run).Order(), trained.Labels.Keys.Order());
        Assert.NotEmpty(trained.Markers);

        // Whatever the held-out cells hold, the training cells give the same labels and markers.
        foreach (var row in dataset.ProteinMatrix.Values)
            foreach (var cell in dataset.Classifications.Except(training))
                row[cell.Run] = 1;
        var again = panel.Retrain(training);
        Assert.Equal(trained.Markers, again.Markers);
        Assert.Equal(trained.Labels, again.Labels);
    }

    [Fact]
    public void WhenARoundLosesTheOriginalLabelsTheRoundBeforeIsKept()
    {
        var dataset = PlantedCells.Create(new[] { 20, 20 }, 300, (p, t) => p < 160 && p % 2 == t ? 2 : 0, (_, _) => 0.8, seed: 11, noise: 1);
        for (int i = 0; i < 6; i++)
            dataset.Classifications[i * 6].Labels = dataset.Classifications[i * 6].Labels == "T0" ? "T1" : "T0";
        var expected = new ExpectedDistribution { RankedCellTypes = { "T0", "T1" }, Proportions = new() { ["T0"] = 0.5, ["T1"] = 0.5 } };
        IterativeDistillationResult Run(int rounds) => new IterativeDistillationService().RunIterativeDistillation(
            dataset.Classifications, dataset.ProteinMatrix, expected,
            // Every second round counts as a drop, and no round as converged.
            new IterativeDistillationSettings { ProtectionRank = 0, MaxIterations = rounds, ConvergenceThreshold = -1, MinCVAccuracyDrop = -2 });

        var one = Run(1);
        var stopped = Run(5);
        foreach (var round in stopped.History)
            output.WriteLine($"{round.Iteration}: {round.MarkersSelected} markers, {round.CVAccuracy:P0}, {round.Notes}");

        Assert.Equal(2, stopped.IterationsRun);
        Assert.Contains("the labels and markers of round 1 are kept", stopped.History.Last().Notes);
        Assert.Equal(one.FinalLabels.DistilledLabels, stopped.FinalLabels.DistilledLabels);
        Assert.Equal(one.AutoSelectedMarkers.Select(m => m.ProteinName), stopped.AutoSelectedMarkers.Select(m => m.ProteinName));
        Assert.NotEmpty(stopped.AutoSelectedMarkers);
    }

    [Fact]
    public Task TheScreenShowsTheNumberWithWhatItHasToBeat() => Sta.RunAsync(async () =>
    {
        var window = new TransmutationControl();
        window.ShowDataset(PlantedCells.TwoTypes());
        ((Slider)window.FindName("ThresholdSlider")).Value = 0;
        await window.RunFeatureSelectionAsync();
        LogicalButtons.Press(window, "Select Passing");

        await window.RunCrossValidationAsync();

        string Shown(string name) => ((TextBlock)window.FindName(name)).Text;
        Assert.Equal(20.ToString("N0") + "/" + 20.ToString("N0"), Shown("CVAccuracyText").Split('(', ')')[1]);
        Assert.Equal(0.5.ToString("P1"), Shown("CVLargestTypeText"));
        Assert.Equal("0", Shown("CVNotScoredText"));
    });
}
