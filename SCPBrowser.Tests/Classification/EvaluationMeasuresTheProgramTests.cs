using System.Globalization;
using System.Text.RegularExpressions;
using System.Windows.Controls;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using Xunit.Abstractions;
using static SCPBrowser.Services.ClassifierEvaluationService;

namespace SCPBrowser.Tests.Classification;

/// <summary>
/// Evaluate Classifier measures what the program does with the user's cells: every held-out call and its confidence are
/// those of the app's own classifier, in every method; channel weights learned from labels are a line of their own. The
/// report does not depend on the order of the runs or on the machine's number format, names its settings, and does not count
/// a cell whose condition nothing is left of.
/// </summary>
public sealed class EvaluationMeasuresTheProgramTests(ITestOutputHelper output)
{
    /// <summary>
    /// The options of the dialog as it opens, with fewer repeats; a set small enough that no class has more than a few cells.
    /// </summary>
    private static Options DialogLike(string method, int folds = 5, int repeats = 2) => new()
    {
        Folds = folds,
        Repeats = repeats,
        UseProfileMethod = method == ClassifierMethods.Profile,
        UseQuantitativeScorer = method == ClassifierMethods.QScore,
        LearningCurveSizes = [2],
        SubsetRepeats = 4,
    };

    /// <summary>Hard to tell apart, so that a change of weights changes calls.</summary>
    private static ProteomicsData Hard(int cells = 8, int seed = 7) => TestProjects.ClassData(classes: 3, cellsPerClass: cells, genes: 60, seed: seed);

    /// <summary>
    /// The held-out calls that differ, in label or confidence, from the app's classifier over the same training cells. The
    /// training cells are listed here in the order of the import, not of the evaluation, so sums differ in their last digits.
    /// </summary>
    private static List<string> Differences(ProteomicsData data, Dictionary<string, string> labels, string method, IEnumerable<CellPrediction> calls)
    {
        var all = calls.ToList();
        var differ = new List<string>();
        foreach (var fold in all.GroupBy(c => (c.Repeat, c.Fold, Alone: c.Repeat == -1 ? c.RunName : "")))
        {
            var held = fold.Select(c => c.RunName).ToHashSet();
            var classifier = ClassifierMethods.Create(method, TranscriptomicDatabase.FromParsed(new ReferenceDataService().BuildProteomicReference(
                data, labels.Where(kv => !held.Contains(kv.Key)).ToDictionary(kv => kv.Key, kv => kv.Value))));
            foreach (var cell in fold)
            {
                var call = classifier.PredictCellType(CellTypeClassificationManager.ExtractProteinAbundances(data, cell.RunName), null, null, null);
                double confidence = method == ClassifierMethods.Profile ? call.DecisionMargin : call.Confidence;
                if (call.TopCellType != cell.PredictedLabel || !(Math.Abs(confidence - cell.Confidence) <= 1e-12))
                    differ.Add($"{cell.RunName}: app {call.TopCellType} {confidence:R}, evaluation {cell.PredictedLabel} {cell.Confidence:R}");
            }
        }
        return differ;
    }

    [Theory]
    [InlineData("Profile")]
    [InlineData("Quantitative")]
    [InlineData("Standard")]
    public void EveryHeldOutCallIsTheOneTheAppMakes(string method)
    {
        var data = Hard();
        var labels = data.BiologicalConditionPerFile.ToDictionary(kv => kv.Key, kv => kv.Value);

        var report = Run(data, DialogLike(method));

        Assert.Equal(48, report.PerCell.Count);
        Assert.Equal(24, report.LoocvPerCell.Count);
        Assert.Empty(Differences(data, labels, method, report.PerCell.Concat(report.LoocvPerCell)));
    }

    [BenchmarkTheory]
    [InlineData("Profile")]
    [InlineData("Quantitative")]
    [InlineData("Standard")]
    [Trait(TestCategory.Name, TestCategory.Slow)]
    public void OnGroundTruth2EveryHeldOutCallIsTheOneTheAppMakes(string method)
    {
        var data = GroundTruth2.Data;
        var labels = data.BiologicalConditionPerFile.Where(kv => GroundTruth2.Classes.Contains(kv.Value)).ToDictionary(kv => kv.Key, kv => kv.Value);
        var options = DialogLike(method);
        options.IncludeConditions = [.. GroundTruth2.Classes];
        options.LearningCurveSizes = [2, 3, 5, 10];
        options.SubsetRepeats = 10;
        options.AlsoWithLearnedWeights = true;

        var report = Run(data, options);

        output.WriteLine(FormatSummary(report));
        Assert.Equal(180, report.PerCell.Count);
        Assert.Equal(90, report.LoocvPerCell.Count);
        Assert.Empty(Differences(data, labels, method, report.PerCell.Concat(report.LoocvPerCell)));
    }

    [Fact]
    public async Task TheDialogJudgesQScoreAtEqualWeightsAndGivesTheLearnedWeightsALineOfTheirOwn()
    {
        var data = Hard();
        async Task<string> ReportOf(string method) => await Sta.RunAsync(async () =>
        {
            var dialog = new ClassifierEvaluationDialog(data, "weights");   // never shown
            dialog.PreselectScorer(method);
            ((TextBox)dialog.FindName("RepeatsBox")).Text = "2";
            ((CheckBox)dialog.FindName("StabilityCheck")).IsChecked = false;
            await dialog.RunBenchmarkAsync();
            string result = ((TextBox)dialog.FindName("ResultsBox")).Text;
            dialog.Close();
            return result;
        });

        string text = await ReportOf("Quantitative");
        var expected = Run(data, DialogLike("Quantitative"));
        Assert.Contains($"Accuracy (pooled over 2 repeats) : {(expected.Accuracy * 100).ToString("F2", CultureInfo.InvariantCulture)}%", text);
        Assert.Contains("Channel weights : equal, as the program uses for your cells", text);
        Assert.Matches(@"with learned channel weights : \d+\.\d\d%  \(\d+/24\)  \[the first pass again, .* not used for your cells\]", text);

        Assert.DoesNotContain("learned", await ReportOf("Standard"));
        Assert.DoesNotContain("learned", await ReportOf("Profile"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TheFullSetOfTheChannelSweepIsTheScorerItself(bool quantitative)
    {
        var report = Run(Hard(), DialogLike(quantitative ? "Quantitative" : "Standard"));
        var full = ChannelCombinations(report).Single(c => c.IsFullSet);
        Assert.Equal((report.PerCell.Count(p => p.Correct), report.PredictionsTotal), (full.Correct, full.Total));
    }

    private static string AllText(Report report) =>
        FormatSummary(report) + AnalyzeChannels(report) + AnalyzeChannelCombinations(report) + EvaluationReportBuilder.Build(report, "data") + Csv(report);

    private static string Csv(Report report)
    {
        string path = Path.Combine(TestData.NewScratchFolder("evaluation"), "cells.csv");
        WritePerCellCsv(report, path);
        return File.ReadAllText(path);
    }

    [Theory]
    [InlineData("Quantitative")]
    [InlineData("Standard")]
    public void TheReportsDoNotDependOnTheMachinesNumberFormat(string method)
    {
        var data = Hard();
        string english = AllText(Run(data, DialogLike(method)));

        var before = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("pt-BR");
            Assert.Equal(english, AllText(Run(data, DialogLike(method))));
        }
        finally { CultureInfo.CurrentCulture = before; }
        Assert.DoesNotMatch(@"\d,\d+%", english);
    }

    [Theory]
    [InlineData("Quantitative")]
    [InlineData("Standard")]
    public void TheSameRunsInAnotherOrderGiveTheSameReport(string method)
    {
        var data = Hard();
        var reversed = Hard();
        reversed.RawFileNames = data.RawFileNames.AsEnumerable().Reverse().ToList();
        reversed.BiologicalConditionPerFile = data.BiologicalConditionPerFile.Reverse().ToDictionary(kv => kv.Key, kv => kv.Value);

        Assert.Equal(AllText(Run(data, DialogLike(method))), AllText(Run(reversed, DialogLike(method))));
    }

    [Fact]
    public void EveryExportNamesFoldsRepeatsSeedAndWeights()
    {
        var options = DialogLike("Quantitative", folds: 4, repeats: 3);
        options.Seed = 17;
        var report = Run(Hard(), options);

        string text = FormatSummary(report), html = EvaluationReportBuilder.Build(report);
        Assert.Contains("Cross-validation: 4 folds x 3 repeats, stratified by condition, seed 17", text);
        Assert.Contains("4 folds x 3 repeats, stratified by condition, seed 17", html);
        Assert.Contains("equal weight", html);
        var rows = Csv(report).TrimEnd().Split(Environment.NewLine).Select(l => l.Split(',')).ToList();
        Assert.Equal(["true_class_in_reference", "folds", "repeats", "seed", "channel_weights"], rows[0][^5..]);
        Assert.All(rows.Skip(1), r => Assert.Equal(["1", "4", "3", "17", "equal"], r[^5..]));

        // Profile has one channel, so it has no weights to name.
        var profile = Run(Hard(), DialogLike("Profile"));
        Assert.DoesNotContain("Channel weights", FormatSummary(profile));
        Assert.EndsWith(",1,5,2,42,", Csv(profile).TrimEnd());
    }

    /// <summary>Two classes of eight cells and a third class of one.</summary>
    private static ProteomicsData WithASingleton()
    {
        var data = Hard();
        foreach (string run in data.RawFileNames.Where(r => data.BiologicalConditionPerFile[r] == "C2").Skip(1).ToList())
            data.BiologicalConditionPerFile.Remove(run);
        return data;
    }

    [Theory]
    [InlineData("Profile")]
    [InlineData("Quantitative")]
    [InlineData("Standard")]
    public void TheOnlyCellOfItsConditionIsLeftOutOfTheAccuraciesAndNamed(string method)
    {
        var report = Run(WithASingleton(), DialogLike(method));

        Assert.Equal((17, 16), (report.TotalCells, report.EvaluatedCells));
        Assert.Equal((32, 16, 16), (report.PredictionsTotal, report.SinglePassTotal, report.LoocvTotal));
        Assert.Equal(["C2_cell00"], report.CellsWithoutTheirClass);
        Assert.All(report.PerCell.Concat(report.LoocvPerCell), p => Assert.Equal(p.TrueLabel != "C2", p.TrueClassInReference));
        Assert.DoesNotContain("C2_cell00", report.SubsetAccuracy.Keys);
        // The mean of the recalls is over the conditions that were judged.
        Assert.Equal(report.PerClass.Where(c => c.Support > 0).Average(c => c.Recall), report.BalancedAccuracy, 12);
        Assert.Equal(0, report.PerClass.Single(c => c.Label == "C2").Support);

        const string Line = "1 cell is the only one of its condition (C2): with that cell held out the reference has no such condition, so no call could be right. It is in none of the accuracies.";
        string text = FormatSummary(report);
        Assert.Contains(Line, text);
        Assert.DoesNotContain("produced no prediction", text);
        Assert.Contains(Line, EvaluationReportBuilder.Build(report));
        var rows = Csv(report).TrimEnd().Split(Environment.NewLine).Select(l => l.Split(',')).ToList();
        Assert.All(rows.Skip(1), r => Assert.Equal(r[1] == "C2" ? "0" : "1", r[^5]));
    }

    /// <summary>With two conditions, one of them a single cell, holding that cell out leaves nothing to tell apart.</summary>
    [Theory]
    [InlineData("Profile")]
    [InlineData("Quantitative")]
    [InlineData("Standard")]
    public void AFoldLeftWithOneConditionIsSkippedInEveryMethod(string method)
    {
        var data = TestProjects.ClassData(classes: 2, cellsPerClass: 6, genes: 60, seed: 9);
        foreach (string run in data.RawFileNames.Where(r => data.BiologicalConditionPerFile[r] == "C1").Skip(1).ToList())
            data.BiologicalConditionPerFile.Remove(run);

        var report = Run(data, DialogLike(method, folds: 3, repeats: 1));

        Assert.Contains(report.Warnings, w => w.Contains("fewer than two conditions in its reference and was skipped"));
        Assert.All(report.PerCell, p => Assert.Equal("C0", p.TrueLabel));
        Assert.Equal(6, report.LoocvTotal);
    }

    [Fact]
    public void TheHtmlDescribesEachScorersFusionAsItIs()
    {
        var data = Hard();
        string qscore = EvaluationReportBuilder.Build(Run(data, DialogLike("Quantitative")));
        Assert.DoesNotContain("down-weighted", qscore);
        Assert.DoesNotContain("reliability-weighted", qscore);
        Assert.DoesNotContain("spread near zero", qscore);
        Assert.DoesNotMatch(@">spread \d", qscore);
        Assert.Contains("each channel is scaled to the same spread over the classes and all four are added with equal weight", qscore);

        string standard = EvaluationReportBuilder.Build(Run(data, DialogLike("Standard")));
        Assert.Matches(@">spread \d", standard);
        Assert.Contains("unweighted mean", standard);
        foreach (string html in new[] { qscore, standard })
        {
            Assert.DoesNotContain("shipped", html);
            Assert.DoesNotMatch("[–—]", html);
        }
    }

    /// <summary>Each channel that cannot tell the classes apart is named with its own count of cells.</summary>
    [Fact]
    public void EveryInertChannelHasItsOwnCount()
    {
        var report = new Report { Labels = ["A", "B"], Confusion = new int[2, 2] };
        void Cell(string run, double specificity) => report.PerCell.Add(new CellPrediction
        {
            RunName = run, TrueLabel = "A", PredictedLabel = "A",
            RawMetrics = new() { ["A"] = [0.9, 1 + specificity, 3, 0.5], ["B"] = [0.5, 1, 1, 0.5] },
        });
        for (int i = 0; i < 100; i++) Cell($"r{i}", i == 0 ? 0.5 : 0);   // the second channel differs in one cell, the last in none

        string html = EvaluationReportBuilder.Build(report);

        Assert.Contains("Specificity is uniform in 99 of 100 cells; Coverage is uniform in 100 of 100 cells", Regex.Replace(html, @"\s+", " "));
    }

    [Fact]
    public void TheHeldOutCallsOfTheMapAreTheBenchmarksWithTheUsersSettings()
    {
        var data = Hard();
        var plain = HeldOutCalls(data, DialogLike("Quantitative"));
        var benchmark = Run(data, DialogLike("Quantitative")).LoocvPerCell;
        Assert.Equal(benchmark.Select(p => (p.RunName, p.PredictedLabel, p.Confidence)), plain.Select(p => (p.RunName, p.PredictedLabel, p.Confidence)));

        var options = DialogLike("Quantitative");
        options.ExcludedCellTypes = ["C0"];
        Assert.DoesNotContain(HeldOutCalls(data, options), p => p.PredictedLabel == "C0");

        // Above the leave-one-out limit it is the first cross-validation pass of the benchmark.
        var many = Hard(cells: 51, seed: 12);
        options = DialogLike("Profile", repeats: 1);
        options.RunLoocv = options.RunSubsetStability = false;
        options.LearningCurveSizes = [];
        Assert.Equal(Run(many, options).PerCell.Select(p => (p.RunName, p.Fold, p.PredictedLabel)),
            HeldOutCalls(many, options).Select(p => (p.RunName, p.Fold, p.PredictedLabel)));
    }
}
