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
        UseQuantitativeScorer = quantitative,          // QScore with its weights calibrated by inner CV, as the dialog runs it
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
    [InlineData(true, "A42CA44F40E4A7C61C30D11E4F7DA20AC97D02CFBA98D9E43BBC4613D022C943")]
    [InlineData(false, "A2C659F8926DCE9797D3B59CC146E167285076DDD11BFD8B3FF3B6914283D4D7")]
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
    public void TheDialogReportOnGroundTruth2IsUnchangedForCalibratedQScore() =>
        DialogReportOnGroundTruth2(quantitative: true, "BF2EDE84205C987A81F7CB4C83E2F1EB7B942C1CF4B21EFB297996C35184DD45");

    [BenchmarkFact]
    [Trait(TestCategory.Name, TestCategory.Slow)]
    public void TheDialogReportOnGroundTruth2IsUnchangedForStandard() =>
        DialogReportOnGroundTruth2(quantitative: false, "942594AD857EF2AFF069E0E66BDE3BB2A8B193F0265060022B02450E6B6708BC");

    private void DialogReportOnGroundTruth2(bool quantitative, string expected)
    {
        var options = DialogLike(quantitative, repeats: 10);
        options.IncludeConditions = new HashSet<string>(GroundTruth2.Classes, StringComparer.OrdinalIgnoreCase);
        var watch = Stopwatch.StartNew();
        var report = Run(GroundTruth2.Data, options);
        watch.Stop();
        string actual = Fingerprint(report);
        output.WriteLine($"{(quantitative ? "QScore calibrated" : "Standard")}: {watch.Elapsed.TotalSeconds:F1} s, fingerprint {actual}");
        Assert.Equal(expected, actual);
    }
}
