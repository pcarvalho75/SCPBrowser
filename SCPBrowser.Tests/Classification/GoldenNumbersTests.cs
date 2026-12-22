using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using Xunit.Abstractions;

namespace SCPBrowser.Tests.Classification;

/// <summary>
/// Golden numbers for classification on GroundTruth2 (90 cells, 5 classes), computed by the app's own evaluation
/// harness, so a change that moves any of them is seen at once. Each scorer is checked twice: the leave-one-out count,
/// and a fingerprint of every cell's call and top assignment share in one stratified five-fold pass (seed 42), which catches
/// a change that moves scores without moving the count (the folds are drawn from the runs in name order since 2026-12-21,
/// which changed both fingerprints and no score of a given fold). Nothing is persisted: the harness builds every reference in
/// memory. When a fingerprint differs, the test output lists every cell so the change can be inspected.
/// </summary>
public class GoldenNumbersTests(ITestOutputHelper output)
{
    [DataFact]
    public void GroundTruth2HasEighteenCellsInEachOfTheFiveClasses()
    {
        var data = GroundTruth2.Data;
        foreach (string cls in GroundTruth2.Classes)
        {
            int cells = data.BiologicalConditionPerFile.Values.Count(v => string.Equals(v, cls, StringComparison.Ordinal));
            output.WriteLine($"{cls}: {cells} cells");
            Assert.Equal(GroundTruth2.CellsPerClass, cells);
        }
    }

    [DataFact]
    public void QScoreAtEqualWeights()
    {
        var report = ClassifierEvaluationService.Run(GroundTruth2.Data, GroundTruth2.LeaveOneOutOptions(quantitative: true));
        output.WriteLine($"QScore (equal weights) leave-one-out: {report.LoocvCorrect} of {report.LoocvTotal}");
        output.WriteLine($"QScore (equal weights) five-fold pass: {report.SinglePassCorrect} of {report.SinglePassTotal}");

        Assert.Equal(90, report.TotalCells);
        Assert.Equal(90, report.LoocvTotal);
        Assert.Equal(90, report.LoocvCorrect);
        AssertFingerprint(report, "043595A5CA58CB329C84E622C5B1315E5987B77A445365E0258EB9103859389E");
    }

    [DataFact]
    public void Standard()
    {
        var report = ClassifierEvaluationService.Run(GroundTruth2.Data, GroundTruth2.LeaveOneOutOptions(quantitative: false));
        output.WriteLine($"Standard leave-one-out: {report.LoocvCorrect} of {report.LoocvTotal}");
        output.WriteLine($"Standard five-fold pass: {report.SinglePassCorrect} of {report.SinglePassTotal}");

        Assert.Equal(90, report.TotalCells);
        Assert.Equal(90, report.LoocvTotal);
        Assert.Equal(87, report.LoocvCorrect); // frozen from the first run on 2026-12-05
        AssertFingerprint(report, "AEF4078382BB6B5743B606FB991CA491F0755D426232A55A7A7701F8C57D3445");
    }

    private void AssertFingerprint(ClassifierEvaluationService.Report report, string expected)
    {
        var lines = report.PerCell
            .OrderBy(p => p.RunName, StringComparer.Ordinal)
            .Select(p => string.Join('\t',
                p.RunName, p.TrueLabel, p.PredictedLabel,
                p.Confidence.ToString("F9", CultureInfo.InvariantCulture)))
            .ToList();
        Assert.Equal(90, lines.Count);

        string actual = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', lines))));
        output.WriteLine($"Five-fold fingerprint: {actual}");
        if (actual != expected)
        {
            output.WriteLine("run\ttrue\tpredicted\ttop assignment share");
            foreach (string line in lines) output.WriteLine(line);
        }
        Assert.Equal(expected, actual);
    }
}
