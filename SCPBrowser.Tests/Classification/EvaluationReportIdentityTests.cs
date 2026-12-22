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
    [InlineData(true, "5FF1872643C51F1A2C75200D95A2A113231E19423D349B1E66DEFA10E01736A9")]
    [InlineData(false, "65E16A5144C47A45ACC2E95BE32DF8D850A550E928813AAC6B447802C732124A")]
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
        DialogReportOnGroundTruth2(quantitative: true, "3A5F2E4D2CC036A9D1D0E6983843D88E2FA538DC89AA7FE570E10E02685F80B3");

    [BenchmarkFact]
    [Trait(TestCategory.Name, TestCategory.Slow)]
    public void TheDialogReportOnGroundTruth2IsUnchangedForStandard() =>
        DialogReportOnGroundTruth2(quantitative: false, "0DB4202101B54A603ACE9F575574BA3F3FD71FD2A6EE043BAC198A7DC25E64AF");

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
