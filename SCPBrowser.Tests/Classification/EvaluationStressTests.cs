using SCPBrowser.Services;
using static SCPBrowser.Services.ClassifierEvaluationService;

namespace SCPBrowser.Tests.Classification;

/// <summary>
/// Stress options of the evaluation harness: a query cut to its top, bottom or a random fraction of genes, a reference
/// of k cells per class, and each class left out of the reference in turn. The defaults change nothing (the golden
/// GroundTruth2 tests hold the default report).
/// </summary>
public class EvaluationStressTests
{
    private static Options Quick(bool quantitative = true) => new()
    {
        Folds = 3,
        Repeats = 1,
        RunLoocv = false,
        LearningCurveSizes = [],
        RunSubsetStability = false,
        UseQuantitativeScorer = quantitative,
        CalibrateQuantWeights = false,
    };

    private static Dictionary<string, double> Cell(int genes) =>
        Enumerable.Range(0, genes).ToDictionary(i => $"g{i:D2}", i => (double)(i + 1));

    [Fact]
    public void TheTopCutKeepsTheMostAbundantGenes()
    {
        var cut = CutQuery(Cell(20), QueryCutMode.Top, 0.25);
        Assert.Equal(Enumerable.Range(15, 5).Select(i => $"g{i:D2}").ToHashSet(), cut.Keys.ToHashSet());
    }

    [Fact]
    public void TheBottomCutKeepsTheLeastAbundantGenes()
    {
        var cut = CutQuery(Cell(20), QueryCutMode.Bottom, 0.25);
        Assert.Equal(Enumerable.Range(0, 5).Select(i => $"g{i:D2}").ToHashSet(), cut.Keys.ToHashSet());
    }

    [Fact]
    public void TheRandomCutKeepsTheFractionAndDependsOnlyOnItsGenerator()
    {
        var first = CutQuery(Cell(40), QueryCutMode.Random, 0.5, new Random(11));
        var again = CutQuery(Cell(40), QueryCutMode.Random, 0.5, new Random(11));
        var other = CutQuery(Cell(40), QueryCutMode.Random, 0.5, new Random(12));
        Assert.Equal(20, first.Count);
        Assert.Equal(first.Keys.OrderBy(k => k), again.Keys.OrderBy(k => k));
        Assert.NotEqual(first.Keys.OrderBy(k => k), other.Keys.OrderBy(k => k));
    }

    [Fact]
    public void ACutKeepsAtLeastThreeGenesAndNoCutKeepsTheCell()
    {
        Assert.Equal(3, CutQuery(Cell(10), QueryCutMode.Top, 0.05).Count);
        Assert.Equal(10, CutQuery(Cell(10), QueryCutMode.None, 0.05).Count);
    }

    [Fact]
    public void DefaultOptionsAreNotAStressTest()
    {
        var options = new Options();
        Assert.False(options.IsStressed);
        var report = Run(TestProjects.ClassData(3, 6, 120, seed: 1), Quick());
        Assert.Null(report.StressDescription);
        Assert.DoesNotContain("Stress test", FormatSummary(report));
    }

    [Fact]
    public void EveryScoredCellIsCutToTheTopHalfInFoldsAndLeaveOneOut()
    {
        var data = TestProjects.ClassData(3, 6, 120, seed: 2);
        var options = Quick();
        options.RunLoocv = true;
        options.QueryCut = QueryCutMode.Top;
        options.QueryFraction = 0.5;

        var report = Run(data, options);

        Assert.Equal(18, report.PerCell.Count);
        foreach (var p in report.PerCell)
        {
            int full = CellTypeClassificationManager.ExtractProteinAbundances(data, p.RunName).Count;
            Assert.Equal((int)Math.Round(full * 0.5, MidpointRounding.ToEven), p.DetectedGenes);
        }
        Assert.Equal(18, report.LoocvTotal);
        Assert.Contains("Stress test", FormatSummary(report));
    }

    [Fact]
    public void TheRandomCutGivesTheSameReportTwice()
    {
        var data = TestProjects.ClassData(3, 6, 120, seed: 3);
        var options = Quick();
        options.QueryCut = QueryCutMode.Random;
        options.QueryFraction = 0.3;

        string Calls(Report r) => string.Join(";", r.PerCell.OrderBy(p => p.RunName).Select(p => $"{p.RunName}={p.PredictedLabel}:{p.TopProbability:R}:{p.DetectedGenes}"));
        Assert.Equal(Calls(Run(data, options)), Calls(Run(data, options)));
    }

    [Fact]
    public void AReferenceOfTwoCellsPerClassScoresEveryOtherCellAndMatchesTheLearningCurve()
    {
        var data = TestProjects.ClassData(3, 6, 120, seed: 4);
        var options = Quick(quantitative: false);
        options.Repeats = 3;
        options.ReferenceCellsPerClass = 2;
        options.RunLoocv = true;                 // not run under a reduced reference
        options.LearningCurveSizes = [2];
        options.LearningCurveRepeats = 3;

        var report = Run(data, options);

        for (int rep = 0; rep < 3; rep++)
        {
            var scored = report.PerCell.Where(p => p.Repeat == rep).ToList();
            Assert.Equal(18 - 3 * 2, scored.Count);
            Assert.All(scored.GroupBy(p => p.TrueLabel), g => Assert.Equal(6 - 2, g.Count()));
        }
        Assert.Null(report.LoocvAccuracy);
        var curve = report.LearningCurve.Single();
        Assert.Equal(curve.Evaluated, report.PredictionsTotal);
        Assert.Equal(curve.Accuracy, report.Accuracy, 12);
    }

    [Fact]
    public void LeavingEachClassOutScoresItsCellsAgainstTheOthers()
    {
        var data = TestProjects.ClassData(3, 6, 120, seed: 5);
        var options = Quick();
        options.LeaveOneClassOut = true;

        var report = Run(data, options);

        var unknown = report.PerCell.Where(p => !p.TrueClassInReference).ToList();
        Assert.Equal(18, unknown.Count);
        Assert.All(unknown, p => Assert.Equal(p.TrueLabel, p.LeftOutClass));
        Assert.All(unknown, p => Assert.NotEqual(p.TrueLabel, p.PredictedLabel));
        Assert.Equal(3 * 12, report.PerCell.Count(p => p.TrueClassInReference));
        Assert.Equal(36, report.PredictionsTotal);              // accuracy counts only the known cells
        Assert.Equal(["C0", "C1", "C2"], report.OpenSet.Select(o => o.LeftOut));
        Assert.All(report.OpenSet, o => Assert.Equal(6, o.Cells));
        Assert.All(report.OpenSet, o => Assert.InRange(o.AurocByBestCorrelation, 0.0, 1.0));
        Assert.Contains("left out of the reference", FormatSummary(report));
    }

    [Fact]
    public void LeavingAClassOutNeedsThreeClasses()
    {
        var options = Quick();
        options.LeaveOneClassOut = true;
        Assert.Throws<InvalidOperationException>(() => Run(TestProjects.ClassData(2, 6, 120, seed: 6), options));
    }

    [Fact]
    public void TheAurocCountsTiesAsHalf()
    {
        Assert.Equal(1.0, Auroc([0.9, 0.8], [0.1, 0.2]));
        Assert.Equal(0.5, Auroc([0.5], [0.5]));
        Assert.Equal(0.75, Auroc([0.6, 0.4], [0.4]));
    }
}
