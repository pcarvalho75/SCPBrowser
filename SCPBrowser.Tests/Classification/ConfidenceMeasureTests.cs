using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using static SCPBrowser.Services.ClassifierEvaluationService;

namespace SCPBrowser.Tests.Classification;

/// <summary>
/// The benchmark names each scorer's confidence as what it is: a probability for QScore and Standard, the Profile
/// method's decision margin (with the called class's correlation beside it), a candidate's top assignment score. A
/// margin or a score is never exported or reported as a probability.
/// </summary>
public sealed class ConfidenceMeasureTests
{
    private static ProteomicsData Data => TestProjects.ClassData(classes: 3, cellsPerClass: 8, genes: 150, seed: 43);

    private static Options Quick(Action<Options> set)
    {
        var options = new Options { Folds = 2, Repeats = 1, RunLoocv = false, LearningCurveSizes = [], RunSubsetStability = false };
        set(options);
        return options;
    }

    private static string[] CsvHeader(Report report)
    {
        string csv = Path.Combine(TestData.NewScratchFolder("measure"), "cells.csv");
        WritePerCellCsv(report, csv);
        return File.ReadLines(csv).First().Split(',');
    }

    [Fact]
    public void TheProfileBenchmarkExportsItsDecisionMarginAndTheCalledClassScoreNeverAProbability()
    {
        var report = Run(Data, Quick(o => o.UseProfileMethod = true));
        var header = CsvHeader(report);

        Assert.Equal(ConfidenceMeasure.DecisionMargin, report.Measure);
        Assert.DoesNotContain("top_probability", header);
        Assert.Equal(["decision_margin", "top_assignment_score"], header[6..8]);
        Assert.NotEmpty(report.PerCell);
        foreach (var cell in report.PerCell)
        {
            // The margin is how far the called class's correlation leads the runner-up's; the score is that correlation.
            double runnerUp = cell.ClassScores.Where(kv => kv.Key != cell.PredictedLabel).Max(kv => kv.Value);
            Assert.Equal(cell.ClassScores[cell.PredictedLabel], cell.TopScore, 12);
            Assert.Equal(cell.TopScore - runnerUp, cell.Confidence, 12);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void QScoreAndStandardKeepTheirTopProbability(bool quantitative)
    {
        var report = Run(Data, Quick(o => o.UseQuantitativeScorer = quantitative));
        var header = CsvHeader(report);

        Assert.Equal(ConfidenceMeasure.Probability, report.Measure);
        Assert.Equal("top_probability", header[6]);
        Assert.DoesNotContain("decision_margin", header);
        Assert.All(report.PerCell, cell => Assert.InRange(cell.Confidence, 0.0, 1.0));
    }

    [Fact]
    public void ACandidateScoreIsExportedAsAnAssignmentScore()
    {
        var report = Run(Data, Quick(o => o.Candidate = CandidateScorer.ProfileCorrelation));

        Assert.Equal(ConfidenceMeasure.AssignmentScore, report.Measure);
        Assert.Equal("top_assignment_score", CsvHeader(report)[6]);
    }

    [Fact]
    public void TheOpenSetSummaryOfTheProfileMethodNamesTheMarginAndGivesNoShareAboveAProbabilityCut()
    {
        var report = Run(Data, Quick(o => { o.UseProfileMethod = true; o.LeaveOneClassOut = true; }));
        string text = FormatSummary(report);

        Assert.NotEmpty(report.OpenSet);
        Assert.All(report.OpenSet, o =>
        {
            Assert.Equal(ConfidenceMeasure.DecisionMargin, o.Measure);
            Assert.True(double.IsNaN(o.ShareAbove09));
        });
        Assert.Contains("median decision margin", text);
        Assert.Contains("AUROC by decision margin", text);
        Assert.DoesNotContain("top probability", text);
        Assert.DoesNotContain("above 0.9", text);
    }

    [Fact]
    public void AProfileCallWithNoRunnerUpExportsTheScoreAndLeavesTheMarginBlank()
    {
        var data = Data;
        for (int gene = 0; gene < 150; gene++)
        {
            var quantities = data.ProteinQuantMatrix[$"P{gene:D4}"];
            foreach (string run in data.RawFileNames)
                if (data.BiologicalConditionPerFile[run] != $"C{gene % 3}")
                    quantities.Remove(run);
        }
        var report = Run(data, Quick(o => o.UseProfileMethod = true));
        Assert.NotEmpty(report.PerCell);
        Assert.All(report.PerCell, cell =>
        {
            Assert.Single(cell.ClassScores);
            Assert.True(double.IsFinite(cell.TopScore));
            Assert.True(double.IsNaN(cell.Confidence));
        });

        string csv = Path.Combine(TestData.NewScratchFolder("single-profile-score"), "cells.csv");
        WritePerCellCsv(report, csv);
        foreach (var line in File.ReadLines(csv).Skip(1))
        {
            var fields = line.Split(',');
            Assert.Equal("", fields[6]);
            Assert.NotEmpty(fields[7]);
        }
        Assert.Contains("Decision margin is the gap", FormatSummary(report));
    }

    [Fact]
    public void TheCombinedCandidateHasNoSeparateRawCorrelationInItsOpenSetReport()
    {
        var report = Run(Data, Quick(o =>
        {
            o.Candidate = CandidateScorer.ProfileCorrelationAndPerProteinLog;
            o.LeaveOneClassOut = true;
        }));

        Assert.NotEmpty(report.OpenSet);
        Assert.All(report.OpenSet, row => Assert.True(double.IsNaN(row.AurocByBestCorrelation)));
        Assert.DoesNotContain("by best raw correlation", FormatSummary(report));
    }

    [Theory]
    [InlineData(ClassifierBenchmark.Scorer.QScore)]
    [InlineData(ClassifierBenchmark.Scorer.Standard)]
    public void TheProbabilityOnlyBenchmarkHtmlKeepsItsOpenSetTable(ClassifierBenchmark.Scorer scorer)
    {
        var row = new ClassifierBenchmark.OpenSetRow
        {
            Scorer = scorer,
            Result = new OpenSetClass
            {
                LeftOut = "C0", Cells = 2, CalledAs = new() { ["C1"] = 2 },
                Measure = ConfidenceMeasure.Probability, MedianConfidence = 0.8,
                ShareAbove09 = 0.5, AurocByConfidence = 0.75, AurocByBestCorrelation = 0.6
            }
        };
        string path = Path.Combine(TestData.NewScratchFolder("probability-benchmark"), "benchmark.html");
        ClassifierBenchmark.WriteHtml([], [row], path, "Synthetic");
        string html = File.ReadAllText(path);

        Assert.Contains("<th>Called as</th><th>Median top value</th><th>Above 0.9</th><th>AUROC by top value</th>", html);
        Assert.Contains($"<td class=\"s\">{scorer}</td><td>C0</td><td class=\"n\">2</td><td>C1 2</td>" +
            "<td class=\"n\">0.80</td><td class=\"n\">50%</td><td class=\"n\">0.75</td><td class=\"n\">0.60</td>", html);
    }
    /// <summary>
    /// The app's own diagnostics export leaves the decision margin blank for a Profile call with no runner-up (cells
    /// that share genes with one reference class only), as the benchmark does; the call and its correlation stay.
    /// </summary>
    [Fact]
    public async Task TheDiagnosticsExportLeavesTheMarginOfACallWithNoRunnerUpBlank()
    {
        const int genes = 300;
        var data = TestProjects.ClassData(classes: 3, cellsPerClass: 4, genes: genes, seed: 7);
        // Each cell keeps only the genes of its own class, and each class profile holds only its own genes.
        for (int g = 0; g < genes; g++)
            foreach (string run in data.RawFileNames)
                if (data.BiologicalConditionPerFile[run] != $"C{g % 3}")
                    data.ProteinQuantMatrix[$"P{g:D4}"].Remove(run);
        var reference = TestProjects.Reference(Enumerable.Range(0, genes).Select(TestProjects.Gene).ToList(), ["C0", "C1", "C2"]);
        foreach (var (name, profile) in reference.CellTypeProfiles)
            foreach (int g in Enumerable.Range(0, genes).Where(g => $"C{g % 3}" != name))
            {
                profile.MedianExpression.Remove(TestProjects.Gene(g));
                profile.MeanExpression.Remove(TestProjects.Gene(g));
                profile.PercentExpressing.Remove(TestProjects.Gene(g));
            }
        string path = await TestProjects.CreateWithReferenceAsync(reference);
        await TestProjects.AddRunsAsync(path, data.RawFileNames, ClassifierMethods.Profile);
        var manager = new CellTypeClassificationManager();
        await manager.LoadDatabaseAsync(path);
        var predictions = await manager.GetOrComputePredictionsAsync(data, path, importId: 1, forceRecompute: true);
        Assert.All(predictions.Values, p => Assert.Single(p.Scores));

        string file = Path.Combine(TestData.NewScratchFolder("single-class-diagnostics"), "diagnostics.tsv");
        await manager.ExportClassificationDiagnosticsAsync(file, predictions, data, null, path);
        SqlitePools.Release(path);

        var lines = File.ReadAllLines(file);
        int margin = Array.IndexOf(lines[0].Split('\t'), "DecisionMargin");
        Assert.True(margin >= 0);
        Assert.All(lines.Skip(1).Where(l => l.Length > 0), line => Assert.Equal("", line.Split('\t')[margin]));
    }
}
