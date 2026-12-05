using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using static SCPBrowser.Services.ClassifierEvaluationService;

namespace SCPBrowser.Tests.Classification;

/// <summary>
/// The benchmark table: the per-protein log score, each channel alone read from the scorer's own predictions, the
/// leave-one-out predictions kept per cell, and the CSV and HTML outputs.
/// </summary>
public class BenchmarkTableTests
{
    [Fact]
    public void ThePerProteinLogScoreIsPearsonOnLog2WithTheAcrossClassMeanRemoved()
    {
        // Three genes held by both classes, one held by A only (left out of the shared set).
        var db = new TranscriptomicDatabase { ExpressionScale = ExpressionScale.Log2 };
        db.CellTypeProfiles["A"] = new CellTypeProfile { CellType = "A", MedianExpression = { ["g1"] = 10, ["g2"] = 12, ["g3"] = 8, ["g4"] = 9 } };
        db.CellTypeProfiles["B"] = new CellTypeProfile { CellType = "B", MedianExpression = { ["g1"] = 11, ["g2"] = 9, ["g3"] = 10 } };
        var cell = new Dictionary<string, double> { ["g1"] = 1023, ["g2"] = 4095, ["g3"] = 255, ["g4"] = 511 };

        var scores = ProfileScores.PerProteinLog(db, cell);

        // Backbone = mean of the two medians; cell log2(x + 1) = 10, 12, 8.
        double[] backbone = [10.5, 10.5, 9.0];
        double[] x = [10 - backbone[0], 12 - backbone[1], 8 - backbone[2]];
        double[] a = [10 - backbone[0], 12 - backbone[1], 8 - backbone[2]];
        double[] b = [11 - backbone[0], 9 - backbone[1], 10 - backbone[2]];
        Assert.Equal(Pearson(x, a), scores["A"], 12);
        Assert.Equal(Pearson(x, b), scores["B"], 12);
        Assert.True(scores["A"] > scores["B"]);
    }

    [Fact]
    public void ALinearReferenceIsTakenToLog2AndAClassWithFewerThanThreeGenesScoresZero()
    {
        var db = new TranscriptomicDatabase { ExpressionScale = ExpressionScale.Linear };
        db.CellTypeProfiles["A"] = new CellTypeProfile { CellType = "A", MedianExpression = { ["g1"] = 1023, ["g2"] = 4095, ["g3"] = 255 } };
        db.CellTypeProfiles["B"] = new CellTypeProfile { CellType = "B", MedianExpression = { ["g1"] = 2047, ["g2"] = 511 } };
        var cell = new Dictionary<string, double> { ["g1"] = 1023, ["g2"] = 4095, ["g3"] = 255 };

        var scores = ProfileScores.PerProteinLog(db, cell);

        Assert.Equal(0.0, scores["B"]);                   // B holds only 2 of the cell's genes
        Assert.Equal(1.0, scores["A"], 12);               // shared genes g1, g2: centred values agree in sign and size
    }

    [Fact]
    public void TheHarnessScoresWithTheCandidateAndKeepsEveryLeaveOneOutPrediction()
    {
        var data = TestProjects.ClassData(3, 6, 120, seed: 7);
        var options = new Options
        {
            Folds = 3, Repeats = 1, RunLoocv = true, LearningCurveSizes = [], RunSubsetStability = false,
            Candidate = CandidateScorer.PerProteinLog,
        };

        var report = Run(data, options);

        Assert.Contains("Per-protein log score", report.ScorerName);
        Assert.Equal(18, report.LoocvPerCell.Count);
        Assert.Equal(report.LoocvCorrect, report.LoocvPerCell.Count(p => p.Correct));
        Assert.All(report.LoocvPerCell, p => Assert.Equal(3, p.ClassScores.Count));
    }

    [Fact]
    public void AChannelAloneTakesTheBestValueAndEnrichmentTheSmallestPValue()
    {
        var p = new CellPrediction
        {
            TrueLabel = "B",
            RawMetrics =
            {
                ["A"] = [0.5, 3.0, 1e-3, 0.2],
                ["B"] = [0.7, 1.0, 1e-9, 0.2],
            }
        };
        Assert.Equal("B", ClassifierBenchmark.ChannelWinner(p, 0, ClassifierBenchmark.Scorer.QScore));
        Assert.Equal("A", ClassifierBenchmark.ChannelWinner(p, 1, ClassifierBenchmark.Scorer.Standard));
        Assert.Equal("B", ClassifierBenchmark.ChannelWinner(p, 2, ClassifierBenchmark.Scorer.Standard));  // smallest p-value
        Assert.Equal("A", ClassifierBenchmark.ChannelWinner(p, 2, ClassifierBenchmark.Scorer.QScore));    // QScore AUROC: largest
        Assert.Equal("A", ClassifierBenchmark.ChannelWinner(p, 3, ClassifierBenchmark.Scorer.Standard));  // tie: first name
    }

    [Fact]
    public void TheTableHasARowPerScorerAndChannelAndIsWrittenAsCsvAndHtml()
    {
        var data = TestProjects.ClassData(3, 6, 120, seed: 8);
        var regimes = new[]
        {
            new ClassifierBenchmark.Regime("Leave-one-out", ReviewQScorePercent: 100, ReviewProfilePercent: 100),
            new ClassifierBenchmark.Regime("Reference of 2 cells per class", ReferenceCellsPerClass: 2, Draws: 3),
        };
        var scorers = new[] { ClassifierBenchmark.Scorer.QScore, ClassifierBenchmark.Scorer.Standard, ClassifierBenchmark.Scorer.PerProteinLog };

        var rows = ClassifierBenchmark.Run(data, ["C0", "C1", "C2"], regimes, scorers, channelsAlone: true);
        var openSet = ClassifierBenchmark.RunOpenSet(data, ["C0", "C1", "C2"], [ClassifierBenchmark.Scorer.QScore]);

        Assert.Equal(2 * (5 + 5 + 1), rows.Count);
        Assert.Equal(rows, ClassifierBenchmark.Run(data, ["C0", "C1", "C2"], regimes, scorers, channelsAlone: true),
            new RowComparer());                                                  // same rows in the same order
        Assert.Equal(18, rows.First(r => r.Regime.Name == "Leave-one-out").Predictions);
        Assert.Equal(3 * 12, rows.First(r => r.Regime.Name.StartsWith("Reference")).Predictions);
        Assert.Equal(100, rows.Single(r => r.Scorer == ClassifierBenchmark.Scorer.QScore && r.Channel == 0 && r.Regime.Name == "Leave-one-out").ReviewPercent);
        foreach (var r in rows)
        {
            // Leave-one-out: binomial over the 18 cells; k-cell: spread of the 3 draw accuracies over the square root of 3.
            double p = r.AccuracyPercent / 100;
            if (r.Regime.ReferenceCellsPerClass == null)
                Assert.Equal(100 * Math.Sqrt(p * (1 - p) / 18), r.StandardErrorPoints, 9);
            else
                Assert.False(double.IsNaN(r.StandardErrorPoints));
        }
        Assert.Equal(3, openSet.Count);

        string folder = TestData.NewScratchFolder("benchmark-table");
        ClassifierBenchmark.WriteCsv(rows, Path.Combine(folder, "benchmark.csv"));
        ClassifierBenchmark.WriteHtml(rows, openSet, Path.Combine(folder, "benchmark.html"), "Synthetic test data");
        Assert.Equal(1 + rows.Count, File.ReadAllLines(Path.Combine(folder, "benchmark.csv")).Length);
        string html = File.ReadAllText(Path.Combine(folder, "benchmark.html"));
        foreach (var name in rows.Select(r => r.ScorerName).Distinct())
            Assert.Contains(System.Net.WebUtility.HtmlEncode(name), html);
        Assert.Contains("Each class left out of the reference", html);
    }

    private sealed class RowComparer : IEqualityComparer<ClassifierBenchmark.Row>
    {
        public bool Equals(ClassifierBenchmark.Row? a, ClassifierBenchmark.Row? b) =>
            a!.ScorerName == b!.ScorerName && a.Regime.Name == b.Regime.Name && a.Correct == b.Correct && a.Predictions == b.Predictions;
        public int GetHashCode(ClassifierBenchmark.Row r) => r.ScorerName.GetHashCode();
    }

    private static double Pearson(double[] a, double[] b)
    {
        double ma = a.Average(), mb = b.Average();
        double sab = a.Zip(b).Sum(t => (t.First - ma) * (t.Second - mb));
        return sab / Math.Sqrt(a.Sum(v => (v - ma) * (v - ma)) * b.Sum(v => (v - mb) * (v - mb)));
    }
}
