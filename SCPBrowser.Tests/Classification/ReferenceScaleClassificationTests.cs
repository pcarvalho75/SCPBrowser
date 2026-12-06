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
        await new ReferenceDataService().WriteTranscriptomicDataAsync(path, new ReferenceDataService().BuildProteomicReferenceWithScale(data, referenceRuns));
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
    public async Task NewValuesUnderTheSameRunNamesLeaveTheScaleKeptWithTheReference()
    {
        // The reference is built from C0 and C1; then the values of those runs change under the same names (as a new
        // background-removal setting or a second quantification would do). The C2 cells keep their values.
        var data = TestProjects.ClassData(classes: 3, cellsPerClass: 8, genes: 150, seed: 61);
        var referenceRuns = data.BiologicalConditionPerFile.Where(kv => kv.Value != "C2").ToDictionary(kv => kv.Key, kv => kv.Value);
        string path = await ProjectAsync(data, referenceRuns);
        var (_, before) = await ClassifyAsync(data, path);

        var changed = TestProjects.ClassData(classes: 3, cellsPerClass: 8, genes: 150, seed: 61);
        var rng = new Random(7);
        foreach (var perRun in changed.ProteinQuantMatrix.Values)
            foreach (string run in perRun.Keys.Where(referenceRuns.ContainsKey).ToList())
                perRun[run] *= 0.2 + 3.0 * rng.NextDouble();
        var manager = new CellTypeClassificationManager();
        await manager.LoadDatabaseAsync(path);
        var after = await manager.GetOrComputePredictionsAsync(changed, path, importId: 1, forceRecompute: true);

        // Every percentile is read on the kept scale, made from the values the profiles came from.
        var kept = ReferenceScale.FromRuns(data, referenceRuns, MarkerEvidenceOptions.Default);
        foreach (var result in after.Values)
            Assert.Equal(kept.MarginPercentile(ClassifierMethods.BestClass(result).Class, result.DecisionMargin), result.MarginPercentile);
        // The cells whose values did not change keep their percentiles and their Unassigned calls.
        foreach (var (run, result) in before.Where(kv => !referenceRuns.ContainsKey(kv.Key)))
        {
            Assert.Equal(result.MarginPercentile, after[run].MarginPercentile);
            Assert.Equal(result.TopCellType, after[run].TopCellType);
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

    /// <summary>The 90 cells of the five GroundTruth2 classes, as a data set of their own.</summary>
    private static ProteomicsData GroundTruth2Cells()
    {
        var all = GroundTruth2.Data;
        var cells = all.RawFileNames.Where(run => GroundTruth2.Classes.Contains(all.BiologicalConditionPerFile[run])).ToList();
        var data = new ProteomicsData { TotalRawFiles = cells.Count };
        data.RawFileNames.AddRange(cells);
        foreach (string run in cells) data.BiologicalConditionPerFile[run] = all.BiologicalConditionPerFile[run];
        foreach (var (protein, perRun) in all.ProteinQuantMatrix)
            data.ProteinQuantMatrix[protein] = perRun.Where(kv => data.BiologicalConditionPerFile.ContainsKey(kv.Key)).ToDictionary(kv => kv.Key, kv => kv.Value);
        foreach (var (protein, gene) in all.ProteinToGeneMap) data.ProteinToGeneMap[protein] = gene;
        return data;
    }

    [DataFact]
    public async Task OnGroundTruth2EveryProfileResultCarriesThePercentileOfItsRawMargin()
    {
        // A wiring check: the reference holds every scored cell, so it says nothing about how often known cells are
        // flagged (see the held-out test below).
        var data = GroundTruth2Cells();
        var referenceRuns = new Dictionary<string, string>(data.BiologicalConditionPerFile);
        string path = await ProjectAsync(data, referenceRuns);

        var (_, predictions) = await ClassifyAsync(data, path);

        Assert.Equal(90, predictions.Count);
        AssertOnTheScale(data, referenceRuns, predictions);
        output.WriteLine($"confidences {predictions.Values.Min(p => p.Confidence):F3} to {predictions.Values.Max(p => p.Confidence):F3}");
    }

    [DataFact]
    public async Task OnGroundTruth2ANewProfileClassificationShowsNoUndeterminedAtTheDefaultThresholds()
    {
        // A new project's classification against the reference built from the 90 cells. At the default thresholds (a
        // share threshold of 0.1 for the other methods, the Profile one off) every cell keeps its call, and it is right.
        var data = GroundTruth2Cells();
        var referenceRuns = new Dictionary<string, string>(data.BiologicalConditionPerFile);
        string path = await ProjectAsync(data, referenceRuns);

        var (_, predictions) = await ClassifyAsync(data, path);

        var atDefault = ConfidenceThresholdView.Apply(predictions, ConfidenceThresholds.WithShare(0.1))!;
        Assert.Equal(90, atDefault.Count);
        Assert.All(atDefault, kv => Assert.Equal(data.BiologicalConditionPerFile[kv.Key], kv.Value.TopCellType));

        // The Profile threshold raised to 0.1. These cells are in the reference that scores them, so their margins sit
        // above the held-out margins the scale is made of, and fewer than one in ten fall below it (see the next test
        // for cells the reference does not hold).
        var atTenth = ConfidenceThresholdView.Apply(predictions, new ConfidenceThresholds(0.1, 0.1))!;
        int undetermined = atTenth.Values.Count(p => p.TopCellType == ConfidenceThresholdView.Undetermined);
        output.WriteLine($"{undetermined} of 90 reference cells Undetermined at a margin-percentile threshold of 0.1");
        Assert.InRange(undetermined, 0, 9);
    }

    [DataFact]
    public async Task OnGroundTruth2AMarginPercentileThresholdOfOneTenthMarksAboutOneCellInTenOfThoseOutsideTheReference()
    {
        // Two references, each from half the cells of every class; each scores the other half, which it does not hold.
        // A known cell outside its reference is shown Undetermined at 0.1 when its margin ranks in the lowest tenth of
        // its class's held-out margins: about one cell in ten (binomial range over the cells that keep a call).
        var data = GroundTruth2Cells();
        int undetermined = 0, called = 0;
        foreach (int half in new[] { 0, 1 })
        {
            var byClass = data.BiologicalConditionPerFile.GroupBy(kv => kv.Value)
                .SelectMany(g => g.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select((kv, i) => (kv.Key, kv.Value, i)));
            var referenceRuns = byClass.Where(c => c.i % 2 == half).ToDictionary(c => c.Key, c => c.Value);
            string path = await ProjectAsync(data, referenceRuns);

            var (_, predictions) = await ClassifyAsync(data, path);

            var outside = predictions.Where(kv => !referenceRuns.ContainsKey(kv.Key)).ToDictionary(kv => kv.Key, kv => kv.Value);
            var atDefault = ConfidenceThresholdView.Apply(outside, ConfidenceThresholds.WithShare(0.1))!;
            Assert.DoesNotContain(atDefault.Values, p => p.TopCellType == ConfidenceThresholdView.Undetermined);
            var atTenth = ConfidenceThresholdView.Apply(outside, new ConfidenceThresholds(0.1, 0.1))!;
            called += outside.Values.Count(p => p.TopCellType != CellTypePredictionResult.Unassigned);
            undetermined += atTenth.Values.Count(p => p.TopCellType == ConfidenceThresholdView.Undetermined);
        }

        double expected = called * 0.1, sd = Math.Sqrt(called * 0.1 * 0.9);
        output.WriteLine($"{undetermined} of {called} cells outside the reference (and not Unassigned) Undetermined at 0.1; expected {expected:F1} (sd {sd:F2})");
        Assert.InRange(undetermined, Math.Max(0, expected - 3.29 * sd), expected + 3.29 * sd);
    }

    [DataFact]
    public async Task OnGroundTruth2KnownCellsLeftOutOfTheReferenceAreUnassignedAtTheStatedRate()
    {
        // Two references, each from half the cells of every class (9 of 18); each scores the other half, which it does
        // not hold. With 9 held-out correlations per class the stated rate is 1/(9 + 1); over the 90 held-out known
        // cells the count stays within 3.29 binomial standard deviations of 9.
        var data = GroundTruth2Cells();
        int unassigned = 0, scored = 0;
        double rate = double.NaN;
        foreach (int half in new[] { 0, 1 })
        {
            var byClass = data.BiologicalConditionPerFile.GroupBy(kv => kv.Value)
                .SelectMany(g => g.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select((kv, i) => (kv.Key, kv.Value, i)));
            var referenceRuns = byClass.Where(c => c.i % 2 == half).ToDictionary(c => c.Key, c => c.Value);
            string path = await ProjectAsync(data, referenceRuns);

            var (_, predictions) = await ClassifyAsync(data, path);

            var scale = ReferenceScale.FromRuns(data, referenceRuns, MarkerEvidenceOptions.Default);
            rate = scale.NotInReferenceAlpha(GroundTruth2.Classes[0]);
            AssertOnTheScale(data, referenceRuns, predictions);
            var heldOut = predictions.Where(kv => !referenceRuns.ContainsKey(kv.Key)).ToList();
            scored += heldOut.Count;
            unassigned += heldOut.Count(kv => kv.Value.TopCellType == CellTypePredictionResult.Unassigned);
        }

        Assert.Equal(90, scored);
        Assert.Equal(0.1, rate, 12);
        double expected = scored * rate, sd = Math.Sqrt(scored * rate * (1 - rate));
        output.WriteLine($"{unassigned} of {scored} held-out known cells Unassigned; stated rate {rate:F3}, expected {expected:F1} (sd {sd:F2})");
        Assert.InRange(unassigned, Math.Max(0, expected - 3.29 * sd), expected + 3.29 * sd);
    }

    [Fact]
    public async Task AnUnassignedCellIsShownWithItsPercentileAndTheTwoClassesItWasComparedWith()
    {
        var data = TestProjects.ClassData(classes: 3, cellsPerClass: 8, genes: 150, seed: 61);
        var referenceRuns = data.BiologicalConditionPerFile.Where(kv => kv.Value != "C2").ToDictionary(kv => kv.Key, kv => kv.Value);
        string path = await ProjectAsync(data, referenceRuns);
        var (manager, predictions) = await ClassifyAsync(data, path);
        var (run, cell) = predictions.First(kv => kv.Value.TopCellType == CellTypePredictionResult.Unassigned);
        var (best, bestScore) = ClassifierMethods.BestClass(cell);
        var (second, secondScore) = ClassifierMethods.RunnerUp(cell);
        var inv = System.Globalization.CultureInfo.InvariantCulture;

        // The hover: the percentile, said to be one, then the raw margin and the two classes compared, never the label.
        string hover = ClassifierMethods.DescribeConfidence(cell);
        Assert.Equal($"margin percentile {cell.MarginPercentile.ToString("F3", inv)} among the reference cells of {best}; " +
                     $"decision margin {cell.DecisionMargin.ToString("F3", inv)} ({bestScore.SpearmanCorrelation.ToString("F3", inv)} {best} " +
                     $"against {secondScore.SpearmanCorrelation.ToString("F3", inv)} {second})", hover);
        Assert.Equal(cell.Confidence, cell.MarginPercentile);

        // Shown as Undetermined under the threshold, it keeps both margins and the same comparison.
        var relabelled = ConfidenceThresholdView.Relabelled(cell, ConfidenceThresholdView.Undetermined);
        Assert.Equal(cell.DecisionMargin, relabelled.DecisionMargin);
        Assert.Equal(cell.MarginPercentile, relabelled.MarginPercentile);
        Assert.Equal(hover, ClassifierMethods.DescribeConfidence(relabelled));

        // The diagnostics export names the outcome, the class it resembles most and the runner-up apart.
        string file = Path.Combine(TestData.NewScratchFolder("scale-export"), "diagnostics.tsv");
        await manager.ExportClassificationDiagnosticsAsync(file, predictions, data);
        var lines = File.ReadAllLines(file);
        var header = lines[0].Split('\t').ToList();
        var row = lines.Skip(1).Select(l => l.Split('\t')).Single(r => r[0] == run);
        Assert.Equal(CellTypePredictionResult.Unassigned, row[header.IndexOf("PredictedCellType")]);
        Assert.Equal(best, row[header.IndexOf("BestClass")]);
        Assert.Equal(second, row[header.IndexOf("RunnerUp")]);
        Assert.Equal(cell.MarginPercentile.ToString("F4", inv), row[header.IndexOf("MarginPercentile")]);
        Assert.Equal(cell.DecisionMargin.ToString("F4", inv), row[header.IndexOf("DecisionMargin")]);
    }

    [Fact]
    public async Task WithoutTheScaleTheHoverAndTheExportSayDecisionMarginOnly()
    {
        var data = TestProjects.ClassData(classes: 3, cellsPerClass: 8, genes: 150, seed: 61);
        string path = await TestProjects.CreateWithReferenceAsync(
            TestProjects.Reference(Enumerable.Range(0, 150).Select(TestProjects.Gene).ToList(), ["C0", "C1", "C2"]));
        await TestProjects.AddRunsAsync(path, data.RawFileNames, ClassifierMethods.Profile);
        var (manager, predictions) = await ClassifyAsync(data, path);

        Assert.All(predictions.Values, p =>
        {
            Assert.True(double.IsNaN(p.MarginPercentile));
            Assert.StartsWith("decision margin ", ClassifierMethods.DescribeConfidence(p));
            Assert.DoesNotContain("percentile", ClassifierMethods.DescribeConfidence(p));
        });
        string file = Path.Combine(TestData.NewScratchFolder("scale-export"), "diagnostics.tsv");
        await manager.ExportClassificationDiagnosticsAsync(file, predictions, data);
        var lines = File.ReadAllLines(file);
        int column = lines[0].Split('\t').ToList().IndexOf("MarginPercentile");
        Assert.All(lines.Skip(1), l => Assert.Equal("", l.Split('\t')[column]));
    }
}
