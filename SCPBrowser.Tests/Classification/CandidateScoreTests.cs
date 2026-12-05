using SCPBrowser.Services;
using static SCPBrowser.Services.ClassifierBenchmark;

namespace SCPBrowser.Tests.Classification;

/// <summary>
/// The candidate profile scores judged against the profile correlation: the profile correlation is computed in one
/// place (QScore's first channel uses it), the second candidate is the mean of the profile correlation and the
/// per-protein log score, and a candidate is adopted only if it is not worse in any regime.
/// </summary>
public class CandidateScoreTests
{
    private static (TranscriptomicDatabase reference, ProteomicsData data) Synthetic()
    {
        var data = TestProjects.ClassData(classes: 3, cellsPerClass: 8, genes: 200, seed: 14);
        var labels = data.BiologicalConditionPerFile.ToDictionary(kv => kv.Key, kv => kv.Value);
        return (TranscriptomicDatabase.FromParsed(new ReferenceDataService().BuildProteomicReference(data, labels)), data);
    }

    [Fact]
    public void TheProfileCorrelationIsQScoresFirstChannel()
    {
        var (reference, data) = Synthetic();
        var scorer = new QuantitativeCellTypeScorer(reference);
        foreach (var run in data.RawFileNames)
        {
            var cell = CellTypeClassificationManager.ExtractProteinAbundances(data, run);
            var channels = scorer.Score(cell).Channels;
            foreach (var (cls, value) in ClassifierEvaluationService.ProfileCorrelation(reference, cell))
                Assert.Equal(channels[cls][0], value);
        }
    }

    [Fact]
    public void TheSecondCandidateIsTheMeanOfTheTwoScores()
    {
        var (reference, data) = Synthetic();
        var cell = CellTypeClassificationManager.ExtractProteinAbundances(data, data.RawFileNames[0]);
        var spearman = ClassifierEvaluationService.ProfileCorrelation(reference, cell);
        var perProtein = ProfileScores.PerProteinLog(reference, cell);
        foreach (var (cls, value) in ClassifierEvaluationService.ProfileCorrelationAndPerProteinLog(reference, cell))
            Assert.Equal((spearman[cls] + perProtein[cls]) / 2, value, 15);
    }

    [Fact]
    public void ACandidateWorseInOneRegimeIsNotAdopted()
    {
        var a = new Regime("A");
        var b = new Regime("B");
        Row R(Scorer s, int? channel, Regime regime, int correct) => new() { Scorer = s, Channel = channel, Regime = regime, Predictions = 100, Correct = correct };
        var rows = new List<Row>
        {
            R(Scorer.QScore, 0, a, 95), R(Scorer.QScore, 0, b, 90),
            R(Scorer.PerProteinLog, null, a, 96), R(Scorer.PerProteinLog, null, b, 89),
            R(Scorer.ProfileCorrelationAndPerProteinLog, null, a, 95), R(Scorer.ProfileCorrelationAndPerProteinLog, null, b, 91),
        };

        var worse = WorseThanProfileCorrelation(rows, Scorer.PerProteinLog);

        Assert.Equal([new Shortfall("B", 89, 90)], worse);
        Assert.Empty(WorseThanProfileCorrelation(rows, Scorer.ProfileCorrelationAndPerProteinLog));   // equal counts as not worse

        // The profile-correlation scorer's own rows serve as the baseline as well.
        var direct = rows.Where(r => r.Scorer != Scorer.QScore)
                         .Append(R(Scorer.ProfileCorrelation, null, a, 95)).Append(R(Scorer.ProfileCorrelation, null, b, 90)).ToList();
        Assert.Equal(worse, WorseThanProfileCorrelation(direct, Scorer.PerProteinLog));
    }

    [Fact]
    public void TheProfileCorrelationScorerAgreesWithQScoresFirstChannelInTheBenchmark()
    {
        var data = TestProjects.ClassData(classes: 3, cellsPerClass: 6, genes: 120, seed: 15);
        var regimes = new[] { new Regime("Leave-one-out"), new Regime("Two cells", ReferenceCellsPerClass: 2, Draws: 3) };

        var rows = ClassifierBenchmark.Run(data, ["C0", "C1", "C2"], regimes, [Scorer.QScore, Scorer.ProfileCorrelation], channelsAlone: true);

        foreach (var regime in regimes)
            Assert.Equal(rows.Single(r => r.Scorer == Scorer.QScore && r.Channel == 0 && r.Regime.Name == regime.Name).Correct,
                         rows.Single(r => r.Scorer == Scorer.ProfileCorrelation && r.Regime.Name == regime.Name).Correct);
    }

    [Fact]
    public void TheHarnessScoresWithTheMeanCandidate()
    {
        var (_, data) = Synthetic();
        var report = ClassifierEvaluationService.Run(data, new ClassifierEvaluationService.Options
        {
            Folds = 3, Repeats = 1, RunLoocv = true, LearningCurveSizes = [], RunSubsetStability = false,
            Candidate = ClassifierEvaluationService.CandidateScorer.ProfileCorrelationAndPerProteinLog,
        });
        Assert.Contains("Mean of the profile correlation", report.ScorerName);
        Assert.Equal(24, report.LoocvPerCell.Count);
    }
}
