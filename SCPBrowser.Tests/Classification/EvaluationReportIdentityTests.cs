using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using Xunit.Abstractions;
using static SCPBrowser.Services.ClassifierEvaluationService;

namespace SCPBrowser.Tests.Classification;

/// <summary>
/// The whole evaluation report (summary, channel analyses and per-cell CSV) is frozen for the options the Evaluate
/// Classifier dialog uses, so speed work on the harness can prove it changes no number and no line.
/// </summary>
public class EvaluationReportIdentityTests(ITestOutputHelper output)
{
    private static Options DialogLike(bool quantitative, int repeats) => new()
    {
        Folds = 5,
        Repeats = repeats,
        RunLoocv = true,
        RunSubsetStability = true,
        UseQuantitativeScorer = quantitative,
        AlsoWithLearnedWeights = quantitative,         // as the dialog runs QScore
        LearningCurveSizes = [2, 3, 5, 10],
    };

    private static string Fingerprint(Report report)
    {
        var text = new StringBuilder();
        text.Append(FormatSummary(report)).Append(AnalyzeChannels(report)).Append(AnalyzeChannelCombinations(report));
        using var scratch = TestData.Scratch("report");
        string csv = Path.Combine(scratch.Path, "cells.csv");
        WritePerCellCsv(report, csv);
        text.Append(File.ReadAllText(csv));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())));
    }

    [Theory]
    [InlineData(true, "D064E37D1E72C5A1F52835DB89910F4D33B980F0513033A852F21AB05BF9DBDC")]
    [InlineData(false, "C3025B0CFDB63BC5A4BBCD46E4F25B122013A122939716B4BF607BA402AEE354")]
    public void TheReportOnASyntheticSetIsUnchanged(bool quantitative, string expected)
    {
        var data = TestProjects.ClassData(classes: 3, cellsPerClass: 12, genes: 150, seed: 10);
        var options = DialogLike(quantitative, repeats: 2);
        options.SubsetRepeats = 10;

        string actual = Fingerprint(Run(data, options));

        output.WriteLine(actual);
        Assert.Equal(expected, actual);
    }

    [BenchmarkFact]
    [Trait(TestCategory.Name, TestCategory.Slow)]
    public void TheDialogReportOnGroundTruth2IsUnchangedForQScore() =>
        DialogReportOnGroundTruth2(quantitative: true, "B78EF393C4E8B54B1C7EEB7C80C635785FEF6CC2E1FB06814EAEF6E7A0061AC4");

    [BenchmarkFact]
    [Trait(TestCategory.Name, TestCategory.Slow)]
    public void TheDialogReportOnGroundTruth2IsUnchangedForStandard() =>
        DialogReportOnGroundTruth2(quantitative: false, "B151C5F6C727D56EA1FA3C041391FC7DF8F42A8BAC70E17BB3F4B21DABA77CF4");

    private void DialogReportOnGroundTruth2(bool quantitative, string expected)
    {
        var options = DialogLike(quantitative, repeats: 10);
        options.IncludeConditions = new HashSet<string>(GroundTruth2.Classes, StringComparer.OrdinalIgnoreCase);
        var watch = Stopwatch.StartNew();
        var report = Run(GroundTruth2.Data, options);
        watch.Stop();
        string actual = Fingerprint(report);
        output.WriteLine($"{(quantitative ? "QScore" : "Standard")}: {watch.Elapsed.TotalSeconds:F1} s, fingerprint {actual}");
        Assert.Equal(expected, actual);
    }
}
