using SCPBrowser.Services;
using static SCPBrowser.Services.ClassifierEvaluationService;

namespace SCPBrowser.Tests.Classification;

/// <summary>
/// Every attempted cell has an outcome in the evaluation: a cell that gets no call is recorded, and coverage, the
/// accuracy among classified cells and the accuracy over every eligible cell are reported apart.
/// </summary>
public sealed class EvaluationCoverageTests
{
    /// <summary>Four classes of 25 well separated cells; 5 cells of each class have no measured protein.</summary>
    private static (ProteomicsData Data, HashSet<string> Empty) Data()
    {
        var data = TestProjects.ClassData(classes: 4, cellsPerClass: 25, genes: 80, seed: 31);
        var empty = new HashSet<string>(data.RawFileNames.Where(r => int.Parse(r[^2..]) >= 20));
        foreach (var perRun in data.ProteinQuantMatrix.Values)
            foreach (string run in empty) perRun.Remove(run);
        return (data, empty);
    }

    private static Report Evaluate(ProteomicsData data) => Run(data, new Options
    {
        Folds = 5, Repeats = 1, RunLoocv = true, LearningCurveSizes = [], RunSubsetStability = false,
    });

    [Fact]
    public void EightyRightAndTwentyUnclassifiedGiveEightyPercentOverEligibleAndCoverage()
    {
        var (data, empty) = Data();
        var report = Evaluate(data);

        // Leave-one-out: 80 calls, all right, and the 20 cells with no protein recorded with no call.
        Assert.Equal(80, report.LoocvTotal);
        Assert.Equal(80, report.LoocvCorrect);
        Assert.Equal(1.0, report.LoocvAccuracy);
        Assert.Equal(empty.OrderBy(r => r), report.LoocvUnclassified.Select(p => p.RunName).OrderBy(r => r));
        Assert.All(report.LoocvUnclassified, p => Assert.True(string.IsNullOrEmpty(p.PredictedLabel) && p.Unclassified));
        Assert.Equal(0.8, report.LoocvAccuracyOverEligible);

        // The cross-validation pass: the same split of the same 100 cells.
        Assert.Equal(80, report.PredictionsTotal);
        Assert.Equal(20, report.UnclassifiedTotal);
        Assert.Equal(1.0, report.Accuracy);
        Assert.Equal(0.8, report.Coverage);
        Assert.Equal(0.8, report.AccuracyOverEligible);
        Assert.Equal(20, report.SinglePassUnclassified);
        Assert.Equal(0.8, report.SinglePassAccuracyOverEligible);
    }

    [Fact]
    public void TheReportsNameTheCellsWithNoCall()
    {
        var (data, _) = Data();
        var report = Evaluate(data);

        string text = FormatSummary(report);
        Assert.Contains("Coverage", text);
        Assert.Contains("20 got none", text);
        Assert.Contains("Accuracy over every eligible prediction", text);
        Assert.Contains("Accuracy among classified", text);
        Assert.Contains("80/100; 20 got no call", text);

        string html = EvaluationReportBuilder.Build(report);
        Assert.DoesNotContain("every cell was assigned to its true condition", html);
        Assert.Contains("20 attempted prediction(s) got no call", html);
        Assert.Contains("Accuracy over eligible", html);
        Assert.Contains("20 of 100 cells got none", html);
        Assert.Contains("Leave-one-out over eligible", html);
        Assert.Contains("80/100 · 20 cells got no call", html);
    }

    [Fact]
    public void ThePerCellFileHasARowForEveryAttemptedCell()
    {
        var (data, empty) = Data();
        var report = Evaluate(data);
        string path = Path.Combine(Path.GetTempPath(), $"coverage-{Guid.NewGuid():N}.csv");
        try
        {
            WritePerCellCsv(report, path);
            var rows = File.ReadAllLines(path).Skip(1).Select(l => l.Split(',')).ToList();
            Assert.Equal(100, rows.Count);
            var noCall = rows.Where(c => c[2].Trim('"').Length == 0).ToList();
            Assert.Equal(empty.OrderBy(r => r), noCall.Select(c => c[0].Trim('"')).OrderBy(r => r));
            Assert.All(noCall, c => Assert.Equal("0", c[3]));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void TheReportsAreUnchangedWhenEveryCellGetsACall()
    {
        var data = TestProjects.ClassData(classes: 4, cellsPerClass: 25, genes: 80, seed: 31);
        var report = Evaluate(data);

        Assert.Equal(0, report.UnclassifiedTotal);
        Assert.Equal(1.0, report.Coverage);
        Assert.Equal(report.Accuracy, report.AccuracyOverEligible);
        Assert.DoesNotContain("Coverage", FormatSummary(report));
        Assert.DoesNotContain("got no call", EvaluationReportBuilder.Build(report));
    }

    [Fact]
    public void TheBenchmarkTableGivesBothAccuracies()
    {
        var row = new ClassifierBenchmark.Row
        {
            Scorer = ClassifierBenchmark.Scorer.Standard, Regime = ClassifierBenchmark.AllRegimes[0],
            Predictions = 80, Correct = 80, Unclassified = 20,
        };
        Assert.Equal(100.0, row.AccuracyPercent);
        Assert.Equal(80.0, row.AccuracyOverEligiblePercent);

        string path = Path.Combine(Path.GetTempPath(), $"benchmark-{Guid.NewGuid():N}.csv");
        try
        {
            ClassifierBenchmark.WriteCsv([row], path);
            var lines = File.ReadAllLines(path);
            var header = lines[0].Split(',').ToList();
            var cells = lines[1][(lines[1].LastIndexOf('"') + 2)..].Split(',');
            int offset = header.Count - cells.Length;
            Assert.Equal("20", cells[header.IndexOf("unclassified") - offset]);
            Assert.Equal("100.0", cells[header.IndexOf("accuracy_percent") - offset]);
            Assert.Equal("80.0", cells[header.IndexOf("accuracy_over_eligible_percent") - offset]);
        }
        finally { File.Delete(path); }
    }
}
