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
    [InlineData(true, "64EE3F8144602B8C60A804A5A0AF0D5C1EFCB6E64FB63BB7A9283DCA61FCA874")]
    [InlineData(false, "7ABDB2234EAEE17DE234F3AE828FF1264A59037081E5A1584743D6C17EFA0EB9")]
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
        DialogReportOnGroundTruth2(quantitative: true, "64E7E9CE4A2845D24454042E2860CD39A3967F7A421126F3661AFD8E23EFA8E2");

    [BenchmarkFact]
    [Trait(TestCategory.Name, TestCategory.Slow)]
    public void TheDialogReportOnGroundTruth2IsUnchangedForStandard() =>
        DialogReportOnGroundTruth2(quantitative: false, "8769C9B422060E5DA5BA25EC84696D80EE983D7D87482D85AA705419E4391643");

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
