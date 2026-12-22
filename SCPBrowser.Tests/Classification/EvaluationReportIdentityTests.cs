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
    [InlineData(true, "07E3C5385836155EF847B0D41DC58FBC379D4275A1DB63BFFE3F9DC7E6339958")]
    [InlineData(false, "E8223882FE57CED3EA1691578A1D99A2B4A5FC284CD102C6C718CB3C95FF50FA")]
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
        DialogReportOnGroundTruth2(quantitative: true, "986A95C5B690CAE7C3B2D9FC74F93CCB533D993C638E2D5B50187C566140C7CA");

    [BenchmarkFact]
    [Trait(TestCategory.Name, TestCategory.Slow)]
    public void TheDialogReportOnGroundTruth2IsUnchangedForStandard() =>
        DialogReportOnGroundTruth2(quantitative: false, "11958809285C5984001B4649C418A1CECFD39B90BCB7ADCA6B6F4E7C46436A3B");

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
