using System.Diagnostics;
using System.Globalization;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using Xunit.Abstractions;

namespace SCPBrowser.Tests.Classification;

/// <summary>
/// The headless benchmark on GroundTruth2 with the app's own evaluation code, written as one CSV. Its QScore rows must
/// agree with the values the review measured with a Python port of the scorer (within 2 points); if they do not, the
/// port is wrong and its numbers cannot be used. It takes about four minutes, so it runs only with
/// SCPBROWSER_BENCHMARK=1. Set SCPBROWSER_BENCH_OUT to a folder to keep a copy of the CSV there.
/// </summary>
public class ClassifierBenchmarkTests(ITestOutputHelper output)
{
    [BenchmarkFact]
    [Trait(TestCategory.Name, TestCategory.Slow)]
    public void TheBenchmarkFromTheAppAgreesWithTheReviewsPortWithinTwoPoints()
    {
        var watch = Stopwatch.StartNew();
        var rows = ClassifierBenchmark.Run(GroundTruth2.Data, GroundTruth2.Classes, ClassifierBenchmark.ReviewRegimes,
            [ClassifierBenchmark.Scorer.QScore, ClassifierBenchmark.Scorer.Standard]);
        watch.Stop();

        string csv = Path.Combine(TestData.NewScratchFolder("benchmark"), "benchmark.csv");
        ClassifierBenchmark.WriteCsv(rows, csv);
        string? keep = Environment.GetEnvironmentVariable("SCPBROWSER_BENCH_OUT");
        if (!string.IsNullOrWhiteSpace(keep) && Directory.Exists(keep))
            File.Copy(csv, Path.Combine(keep, "benchmark.csv"), overwrite: true);

        output.WriteLine($"{rows.Count} rows in {watch.Elapsed.TotalSeconds:F0} s, CSV {csv}");
        foreach (var r in rows)
            output.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"{r.Scorer,-9} {r.Regime.Name,-48} {r.Correct,5}/{r.Predictions,-5} {r.AccuracyPercent,6:F1}%  review {(r.ReviewPercent.HasValue ? r.ReviewPercent.Value.ToString("F1", CultureInfo.InvariantCulture) + "%" : "-")}  skipped {r.Skipped}"));

        double Accuracy(string regime) => rows.Single(r => r.Scorer == ClassifierBenchmark.Scorer.QScore && r.Regime.Name == regime).AccuracyPercent;
        Assert.InRange(Accuracy("Reference of 2 cells per class"), 88.0 - 2, 88.0 + 2);
        Assert.InRange(Accuracy("Reference of 5 cells per class"), 93.4 - 2, 93.4 + 2);
        Assert.InRange(Accuracy("Query keeps its top 50% most abundant proteins"), 86.7 - 2, 86.7 + 2);
        Assert.InRange(Accuracy("Query keeps its top 25%"), 78.9 - 2, 78.9 + 2);
        Assert.Equal(1 + 2 * ClassifierBenchmark.ReviewRegimes.Count, File.ReadAllLines(csv).Length);   // header + one row per scorer and regime
    }
}
