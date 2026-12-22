using SCPBrowser.Services;
using static SCPBrowser.Services.ClassifierEvaluationService;

namespace SCPBrowser.Tests.Classification;

/// <summary>The evaluation report's HTML gives each channel that decides nothing with its own count of cells.</summary>
public class EvaluationReportChannelTests
{
    [Fact]
    public void ChannelsThatDecideNothingAreNamedWithTheirOwnCounts()
    {
        // Two classes, four cells. Specificity is the same for both classes in every cell, coverage in three of the four
        // and nearly so in the last.
        var report = new Report { Labels = ["A", "B"], IsQuantitativeScorer = false, Confusion = new[,] { { 2, 0 }, { 0, 2 } } };
        for (int i = 0; i < 4; i++)
        {
            string label = i % 2 == 0 ? "A" : "B", other = label == "A" ? "B" : "A";
            report.PerCell.Add(new CellPrediction
            {
                RunName = $"cell{i}", TrueLabel = label, PredictedLabel = label,
                RawMetrics = new Dictionary<string, double[]>
                {
                    [label] = [0.9, 5.0, 6.0, i == 3 ? 0.504 : 0.5],
                    [other] = [0.5, 5.0, 0.3, 0.5],
                },
            });
        }
        var stats = ChannelStats(report);
        var flat = stats.Where(s => s.MeanSpread < 0.01).ToList();
        Assert.Equal([4, 3], flat.Select(s => s.FlatCells));

        string html = EvaluationReportBuilder.Build(report);

        Assert.Contains($"{flat[0].Name} is uniform in 4 of 4 cells; {flat[1].Name} is uniform in 3 of 4 cells", html);
    }
}
