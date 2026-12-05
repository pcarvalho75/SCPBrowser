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

    /// <summary>
    /// The full table: Standard, QScore, each of their channels alone (QScore's Spearman channel alone is the profile
    /// correlation), and the per-protein log score, under every regime, with 200 draws in each k-cell regime; plus each
    /// class left out of the reference. The profile-correlation row must agree with the review's port within 2 points.
    /// </summary>
    [BenchmarkFact]
    [Trait(TestCategory.Name, TestCategory.Slow)]
    public void TheFullBenchmarkTableAgreesWithThePortOnTheProfileCorrelation()
    {
        var watch = Stopwatch.StartNew();
        ClassifierBenchmark.Scorer[] scorers = [ClassifierBenchmark.Scorer.Standard, ClassifierBenchmark.Scorer.QScore, ClassifierBenchmark.Scorer.PerProteinLog];
        var rows = ClassifierBenchmark.Run(GroundTruth2.Data, GroundTruth2.Classes, ClassifierBenchmark.AllRegimes, scorers,
            draws: 200, channelsAlone: true);
        var openSet = ClassifierBenchmark.RunOpenSet(GroundTruth2.Data, GroundTruth2.Classes, scorers);
        watch.Stop();

        string folder = TestData.NewScratchFolder("benchmark-table");
        string csv = Path.Combine(folder, "benchmark-table.csv"), html = Path.Combine(folder, "benchmark-table.html");
        ClassifierBenchmark.WriteCsv(rows, csv);
        ClassifierBenchmark.WriteHtml(rows, openSet, html,
            $"GroundTruth2: 90 cells, 5 classes (A549, H1975, Hela, HepG2, R67); QScore at equal weights; 200 draws in each k-cell regime; {DateTime.Now:yyyy-MM-dd}.");
        string? keep = Environment.GetEnvironmentVariable("SCPBROWSER_BENCH_OUT");
        if (!string.IsNullOrWhiteSpace(keep) && Directory.Exists(keep))
        {
            File.Copy(csv, Path.Combine(keep, "benchmark-table.csv"), overwrite: true);
            File.Copy(html, Path.Combine(keep, "benchmark-table.html"), overwrite: true);
        }

        output.WriteLine($"{rows.Count} rows and {openSet.Count} open-set rows in {watch.Elapsed.TotalSeconds:F0} s; {csv}");
        foreach (var r in rows)
            output.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"{r.ScorerName,-55} {r.Regime.Name,-48} {r.AccuracyPercent,6:F1}%  review {(r.ReviewPercent.HasValue ? r.ReviewPercent.Value.ToString("F1", CultureInfo.InvariantCulture) : "-")}"));

        foreach (var r in rows.Where(r => r.Scorer == ClassifierBenchmark.Scorer.QScore && r.Channel == 0 && r.ReviewPercent.HasValue))
            Assert.InRange(r.AccuracyPercent, r.ReviewPercent!.Value - 2, r.ReviewPercent.Value + 2);
        Assert.Equal(15, openSet.Count);
    }

    /// <summary>
    /// The two candidate profile scores against the profile correlation in one regime of the table (200 draws in a
    /// k-cell regime), with the adoption rule applied to it: a candidate is adopted only if it is not worse than the
    /// profile correlation in any regime. One case per regime, so each run stays short; each writes its own CSV.
    /// </summary>
    [BenchmarkTheory]
    [Trait(TestCategory.Name, TestCategory.Slow)]
    [MemberData(nameof(RegimeIndexes))]
    public void TheCandidateProfileScoresAreJudgedAgainstTheProfileCorrelation(int regime)
    {
        var watch = Stopwatch.StartNew();
        ClassifierBenchmark.Scorer[] scorers = [ClassifierBenchmark.Scorer.ProfileCorrelation, ClassifierBenchmark.Scorer.PerProteinLog,
                                                ClassifierBenchmark.Scorer.ProfileCorrelationAndPerProteinLog];
        var rows = ClassifierBenchmark.Run(GroundTruth2.Data, GroundTruth2.Classes, [ClassifierBenchmark.AllRegimes[regime]], scorers, draws: 200);
        watch.Stop();

        string name = $"candidate-scores-regime-{regime:D2}.csv";
        string csv = Path.Combine(TestData.NewScratchFolder("candidates"), name);
        ClassifierBenchmark.WriteCsv(rows, csv);
        string? keep = Environment.GetEnvironmentVariable("SCPBROWSER_BENCH_OUT");
        if (!string.IsNullOrWhiteSpace(keep) && Directory.Exists(keep))
            File.Copy(csv, Path.Combine(keep, name), overwrite: true);

        output.WriteLine($"{ClassifierBenchmark.AllRegimes[regime].Name}: {rows.Count} rows in {watch.Elapsed.TotalSeconds:F0} s");
        foreach (var r in rows)
            output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{r.ScorerName,-62} {r.AccuracyPercent,6:F1} +- {r.StandardErrorPoints:F2}"));
        foreach (var candidate in new[] { ClassifierBenchmark.Scorer.PerProteinLog, ClassifierBenchmark.Scorer.ProfileCorrelationAndPerProteinLog })
            output.WriteLine(ClassifierBenchmark.WorseThanProfileCorrelation(rows, candidate).Count == 0
                ? $"NOT WORSE {candidate}"
                : $"WORSE {candidate}");

        Assert.Equal(3, rows.Count);
    }

    public static TheoryData<int> RegimeIndexes()
    {
        var data = new TheoryData<int>();
        for (int i = 0; i < ClassifierBenchmark.AllRegimes.Count; i++) data.Add(i);
        return data;
    }
}
