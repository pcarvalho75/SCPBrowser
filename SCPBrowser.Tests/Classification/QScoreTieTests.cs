using SCPBrowser.Services;
using Xunit.Abstractions;

namespace SCPBrowser.Tests.Classification;

/// <summary>
/// When QScore's pooled score is equal for the two best classes, the class whose profile correlates better with the
/// cell wins, instead of whichever class comes first in alphabetical order (or wins on rounding noise).
/// </summary>
public class QScoreTieTests(ITestOutputHelper output)
{
    // The cell ranks genes g0 > g1 > ... > g9. Profile B ranks them in the same order (correlation 1); profile A is
    // higher than B only on g0 and g1 (its signature, the cell's two most abundant genes) and shuffled below. Genes h0
    // and h1 are equal in both profiles (no signature) but detected in 85% of A's cells and 7% of B's, and absent from
    // the cell. So correlation and detection favour B, signature rank and AUROC favour A: two channels against two.
    // With two classes every standardised channel value is plus or minus the same amount, so the pooled scores are
    // equal; in this layout they are equal to the last bit.
    private static (TranscriptomicDatabase db, Dictionary<string, double> cell) TwoAgainstTwo()
    {
        double[] a = [40, 38, 8, 5, 1, 7, 3, 2, 9, 6];
        double[] b = [20, 19, 18, 17, 16, 15, 14, 13, 12, 11];
        var profileA = new CellTypeProfile { CellType = "A", CellCount = 10 };
        var profileB = new CellTypeProfile { CellType = "B", CellCount = 10 };
        for (int i = 0; i < 10; i++)
        {
            profileA.MedianExpression[$"g{i}"] = a[i]; profileA.PercentExpressing[$"g{i}"] = 100;
            profileB.MedianExpression[$"g{i}"] = b[i]; profileB.PercentExpressing[$"g{i}"] = 100;
        }
        foreach (string h in new[] { "h0", "h1" })
        {
            profileA.MedianExpression[h] = 10; profileA.PercentExpressing[h] = 85;
            profileB.MedianExpression[h] = 10; profileB.PercentExpressing[h] = 7;
        }
        var db = new TranscriptomicDatabase { ExpressionScale = ExpressionScale.Log2, DetectionScale = DetectionScale.Percent };
        db.CellTypeProfiles["A"] = profileA;
        db.CellTypeProfiles["B"] = profileB;

        var cell = Enumerable.Range(0, 10).ToDictionary(i => $"g{i}", i => 1000.0 * (10 - i));
        return (db, cell);
    }

    [Fact]
    public void OnAnEqualPooledScoreTheHigherCorrelationWins()
    {
        var (db, cell) = TwoAgainstTwo();

        var result = new QuantitativeCellTypeScorer(db).Score(cell);

        // The scenario is what it claims: Spearman and detection favour B, signature rank and AUROC favour A, and the
        // pooled probabilities are equal.
        for (int m = 0; m < 4; m++)
            output.WriteLine($"channel {m}: A {result.Channels["A"][m]:R}  B {result.Channels["B"][m]:R}");
        output.WriteLine($"pooled: A {result.Probabilities["A"]:R}  B {result.Probabilities["B"]:R}");
        Assert.True(result.Channels["B"][0] > result.Channels["A"][0]);
        Assert.True(result.Channels["A"][1] > result.Channels["B"][1]);
        Assert.True(result.Channels["A"][2] > result.Channels["B"][2]);
        Assert.True(result.Channels["B"][3] > result.Channels["A"][3]);
        Assert.Equal(result.Probabilities["A"], result.Probabilities["B"], 12);

        Assert.Equal("B", result.TopClass);
    }

    [Fact]
    public void TheAppsClassifierReportsTheSameWinner()
    {
        var (db, cell) = TwoAgainstTwo();

        var prediction = new QuantitativeClassifier(db).PredictCellType(cell, null!, null!, null!);

        Assert.Equal("B", prediction.TopCellType);
        Assert.Equal("B", prediction.Scores.First().Key);   // the threshold slider reads the first entry as the winner
    }
}
