using Microsoft.Data.Sqlite;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using Xunit.Abstractions;

namespace SCPBrowser.Tests.Classification;

/// <summary>
/// A Profile classification against a reference built from the project's runs is read on the reference's own scale:
/// each confidence is the percentile of the call's raw decision margin among the margins its reference cells reach, and
/// a cell that ranks below the reference cells of the class it resembles most is called Unassigned. The raw margin and
/// the raw correlations stay as computed; a reference given as profiles keeps the raw margin; a project classified
/// before keeps what it stored until it is classified again.
/// </summary>
public class ReferenceScaleClassificationTests(ITestOutputHelper output)
{
    /// <summary>
    /// A project of <paramref name="data"/>'s runs, with a reference built from the runs of <paramref name="referenceRuns"/>
    /// (written as the import from runs writes it, with its source runs) and the Profile method set.
    /// </summary>
    private static async Task<string> ProjectAsync(ProteomicsData data, Dictionary<string, string> referenceRuns)
    {
        string path = Path.Combine(TestData.NewScratchFolder("reference-scale"), "project.db");
        await new ProjectDatabaseService(path).CreateProjectAsync("test project", "");
        await new ReferenceDataService().WriteTranscriptomicDataAsync(path, new ReferenceDataService().BuildProteomicReference(data, referenceRuns));
        await TestProjects.AddRunsAsync(path, data.RawFileNames, ClassifierMethods.Profile);
        return path;
    }

    private static async Task<(CellTypeClassificationManager manager, Dictionary<string, CellTypePredictionResult> predictions)> ClassifyAsync(
        ProteomicsData data, string path)
    {
        var manager = new CellTypeClassificationManager();
        await manager.LoadDatabaseAsync(path);
        var predictions = await manager.GetOrComputePredictionsAsync(data, path, importId: 1, forceRecompute: true);
        return (manager, predictions);
    }

    /// <summary>
    /// Every result against what the scale and the Profile classifier give on their own: the percentile of the raw
    /// margin as the confidence, Unassigned where the rank says so, and the raw margin and correlations untouched.
    /// Returns the runs called Unassigned.
    /// </summary>
    private static List<string> AssertOnTheScale(ProteomicsData data, Dictionary<string, string> referenceRuns,
        Dictionary<string, CellTypePredictionResult> predictions)
    {
        var reference = TranscriptomicDatabase.FromParsed(new ReferenceDataService().BuildProteomicReference(data, referenceRuns));
        var scale = ReferenceScale.FromRuns(data, referenceRuns, MarkerEvidenceOptions.Default);
        var classifier = new ProfileMethodClassifier(reference);
        var unassigned = new List<string>();
        foreach (var (run, result) in predictions)
        {
            var raw = classifier.PredictCellType(CellTypeClassificationManager.ExtractProteinAbundances(data, run), null, null, null);
            Assert.Equal(raw.DecisionMargin, result.DecisionMargin);
            Assert.Equal(raw.Scores.Keys, result.Scores.Keys);
            foreach (var (cls, score) in raw.Scores)
                Assert.Equal(score.SpearmanCorrelation, result.Scores[cls].SpearmanCorrelation);

            double percentile = scale.MarginPercentile(raw.TopCellType, raw.DecisionMargin);
            Assert.InRange(percentile, 0.0, 1.0);
            Assert.Equal(percentile, result.Confidence);
            bool outside = scale.IsNotInReference(raw.TopCellType, raw.TopScore.SpearmanCorrelation);
            Assert.Equal(outside ? CellTypePredictionResult.Unassigned : raw.TopCellType, result.TopCellType);
            if (outside) unassigned.Add(run);
        }
        return unassigned;
    }

    [Fact]
    public async Task AProfilePassReadsEveryCallOnTheReferencesOwnScaleAndKeepsItOnAReopen()
    {
        // The reference holds C0 and C1 only, so cells of C2 are of a class it does not hold.
        var data = TestProjects.ClassData(classes: 3, cellsPerClass: 8, genes: 150, seed: 61);
        var referenceRuns = data.BiologicalConditionPerFile.Where(kv => kv.Value != "C2").ToDictionary(kv => kv.Key, kv => kv.Value);
        string path = await ProjectAsync(data, referenceRuns);

        var (_, predictions) = await ClassifyAsync(data, path);

        var unassigned = AssertOnTheScale(data, referenceRuns, predictions);
        output.WriteLine($"Unassigned: {string.Join(", ", unassigned)}");
        Assert.Contains(unassigned, run => run.StartsWith("C2", StringComparison.Ordinal));

        // Reopened: the same calls and confidences, and an Unassigned cell keeps the class it resembles most first.
        SqlitePools.Release(path);
        var reopened = new CellTypeClassificationManager();
        await reopened.LoadDatabaseAsync(path);
        var loaded = await reopened.GetOrComputePredictionsAsync(data, path, importId: 1);
        foreach (var (run, result) in predictions)
        {
            Assert.Equal(result.TopCellType, loaded[run].TopCellType);
            Assert.Equal(result.Confidence, loaded[run].Confidence);
            Assert.Equal(result.DecisionMargin, loaded[run].DecisionMargin);
            Assert.Equal(result.Scores.Keys, loaded[run].Scores.Keys);
        }
    }

    [Fact]
    public async Task AReferenceGivenAsProfilesKeepsTheRawMarginAndGivesNoUnassigned()
    {
        var data = TestProjects.ClassData(classes: 3, cellsPerClass: 8, genes: 150, seed: 61);
        string path = await TestProjects.CreateWithReferenceAsync(
            TestProjects.Reference(Enumerable.Range(0, 150).Select(TestProjects.Gene).ToList(), ["C0", "C1", "C2"]));
        await TestProjects.AddRunsAsync(path, data.RawFileNames, ClassifierMethods.Profile);

        var (_, predictions) = await ClassifyAsync(data, path);

        Assert.All(predictions.Values, p =>
        {
            Assert.Equal(p.DecisionMargin, p.Confidence);
            Assert.NotEqual(CellTypePredictionResult.Unassigned, p.TopCellType);
        });
    }

    [Fact]
    public async Task AProjectClassifiedBeforeKeepsItsStoredLabelsAndConfidencesUntilClassifiedAgain()
    {
        var data = TestProjects.ClassData(classes: 3, cellsPerClass: 8, genes: 150, seed: 61);
        var referenceRuns = data.BiologicalConditionPerFile.ToDictionary(kv => kv.Key, kv => kv.Value);
        string path = await ProjectAsync(data, referenceRuns);
        var (_, predictions) = await ClassifyAsync(data, path);

        // As a project classified before held them: the raw margin as the confidence, no Unassigned.
        using (var connection = new SqliteConnection($"Data Source={path}"))
        {
            await connection.OpenAsync();
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE raw_file_cell_type_classifications SET confidence = decision_margin";
            await command.ExecuteNonQueryAsync();
        }
        SqlitePools.Release(path);

        var reopened = new CellTypeClassificationManager();
        await reopened.LoadDatabaseAsync(path);
        var loaded = await reopened.GetOrComputePredictionsAsync(data, path, importId: 1);

        Assert.All(loaded.Values, p => Assert.Equal(p.DecisionMargin, p.Confidence));
        Assert.Equal(predictions.Keys.Order(), loaded.Keys.Order());
    }

    [DataFact]
    public async Task OnGroundTruth2EveryProfileResultCarriesThePercentileOfItsRawMargin()
    {
        var all = GroundTruth2.Data;
        var cells = all.RawFileNames.Where(run => GroundTruth2.Classes.Contains(all.BiologicalConditionPerFile[run])).ToList();
        var data = new ProteomicsData { TotalRawFiles = cells.Count };
        data.RawFileNames.AddRange(cells);
        foreach (string run in cells) data.BiologicalConditionPerFile[run] = all.BiologicalConditionPerFile[run];
        foreach (var (protein, perRun) in all.ProteinQuantMatrix)
            data.ProteinQuantMatrix[protein] = perRun.Where(kv => data.BiologicalConditionPerFile.ContainsKey(kv.Key)).ToDictionary(kv => kv.Key, kv => kv.Value);
        foreach (var (protein, gene) in all.ProteinToGeneMap) data.ProteinToGeneMap[protein] = gene;
        var referenceRuns = new Dictionary<string, string>(data.BiologicalConditionPerFile);
        string path = await ProjectAsync(data, referenceRuns);

        var (_, predictions) = await ClassifyAsync(data, path);

        Assert.Equal(90, predictions.Count);
        var unassigned = AssertOnTheScale(data, referenceRuns, predictions);
        // Every cell is of a class the reference holds: the share flagged stays within the binomial range of the
        // stated rate, 1/(n + 1) = 1/19 for 18 held-out cells per class (99% upper limit 11 of 90).
        output.WriteLine($"{unassigned.Count} of 90 known cells Unassigned; confidences {predictions.Values.Min(p => p.Confidence):F3} to {predictions.Values.Max(p => p.Confidence):F3}");
        Assert.InRange(unassigned.Count, 0, 11);
    }
}
