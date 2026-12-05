using System.Globalization;
using SCPBrowser.Services;
using SCPBrowser.Tests.Classification;
using SCPBrowser.Tests.Infrastructure;
using Xunit.Abstractions;
using static SCPBrowser.Tests.Model.MarkerEvidenceTests;

namespace SCPBrowser.Tests.Model;

/// <summary>
/// The Profile method's confidence is its raw decision margin, kept in its own field beside the two raw correlations it
/// separates (the call's and the runner-up's): set by the classifier, stored with the result and restored at reopen,
/// written to the diagnostics export and shown on hover. It takes as many values as there are cells, where a two-class
/// reference gave the QScore confidence only two.
/// </summary>
public class DecisionMarginTests(ITestOutputHelper output)
{
    [Fact]
    public void TheProfileMethodKeepsItsRawDecisionMarginBesideBothCorrelations()
    {
        var reference = ToyReference();
        var cell = Cell(mk: 5000, lo: 4000);
        var result = new ProfileMethodClassifier(reference).PredictCellType(cell, null, null, null);

        var (runnerUp, runnerUpScore) = ClassifierMethods.RunnerUp(result);
        Assert.Equal("Alpha", result.TopCellType);
        Assert.Equal("Beta", runnerUp);
        Assert.Equal(result.TopScore.SpearmanCorrelation - runnerUpScore.SpearmanCorrelation, result.DecisionMargin, 12);
        Assert.Equal(result.DecisionMargin, result.Confidence);

        // A key marker that turns the call: the margin is the decision's, and the runner-up is the other leading class.
        var loud = new MarkerEvidenceOptions { NormalFraction = 25 / 14.0 };
        var turned = new ProfileMethodClassifier(reference, loud).PredictCellType(
            cell, new Dictionary<string, HashSet<string>> { ["Beta"] = new(["LO"]) }, null, null);
        var profile = new ProfileClassifier(reference);
        var look = MarkerEvidence.Evaluate(profile, profile.Score(cell), cell, [new MarkerDeclaration("LO", "Beta")], loud)!;
        Assert.Equal("Beta", turned.TopCellType);
        Assert.Equal("Alpha", ClassifierMethods.RunnerUp(turned).Class);
        Assert.Equal(Math.Abs(look.DecisionValue), turned.DecisionMargin, 12);
    }

    [Fact]
    public void OnlyTheProfileMethodHasADecisionMargin()
    {
        var reference = ToyReference();
        var cell = Cell(mk: 5000, lo: 4000);
        Assert.True(double.IsNaN(ClassifierMethods.Create("Quantitative", reference).PredictCellType(cell, null, null, null).DecisionMargin));
        Assert.True(double.IsNaN(ClassifierMethods.Create("Standard", reference).PredictCellType(cell, null, null, null).DecisionMargin));
    }

    [Fact]
    public void TheHoverShowsTheMarginAndBothRawCorrelations()
    {
        var result = new CellTypePredictionResult { ScorerMethod = "Profile", TopCellType = "H1975", DecisionMargin = 0.0131, Confidence = 0.0131 };
        result.Scores["H1975"] = new CellTypeScore { SpearmanCorrelation = 0.9121 };
        result.Scores["R67"] = new CellTypeScore { SpearmanCorrelation = 0.8990 };
        result.TopScore = result.Scores["H1975"];
        Assert.Equal("decision margin 0.013 (0.912 H1975 against 0.899 R67)", ClassifierMethods.DescribeConfidence(result));

        result.Scores.Remove("R67");
        Assert.Equal("decision margin 0.013 (0.912 H1975; runner-up not available)", ClassifierMethods.DescribeConfidence(result));

        // A Profile result stored before the margin had its own field: its confidence held the margin.
        var old = new CellTypePredictionResult { ScorerMethod = "Profile", Confidence = 0.02 };
        Assert.Equal("decision margin 0.020", ClassifierMethods.DescribeConfidence(old));

        var qscore = new CellTypePredictionResult { ScorerMethod = "Quantitative", Confidence = 0.912 };
        Assert.Equal($"{0.912:P1} confidence", ClassifierMethods.DescribeConfidence(qscore));
    }

    /// <summary>
    /// A result shown as Undetermined under the confidence threshold keeps its stored order, so its runner-up is still the
    /// second class, never the classifier's own call.
    /// </summary>
    [Fact]
    public void TheRunnerUpIsTheSecondStoredClassWhateverLabelIsShown()
    {
        var stored = new CellTypePredictionResult { ScorerMethod = "Standard", TopCellType = "A", Confidence = 0.55 };
        stored.Scores["A"] = new CellTypeScore { CompositeScore = 0.55 };
        stored.Scores["B"] = new CellTypeScore { CompositeScore = 0.45 };
        stored.TopScore = stored.Scores["A"];

        var shown = ConfidenceThresholdView.Apply(new Dictionary<string, CellTypePredictionResult> { ["run"] = stored }, 0.60)!["run"];

        Assert.Equal("Undetermined", shown.TopCellType);
        Assert.Equal("B", ClassifierMethods.RunnerUp(shown).Class);
        Assert.Equal(0.45, ClassifierMethods.RunnerUp(shown).Score.CompositeScore);
        Assert.Null(ClassifierMethods.RunnerUp(new CellTypePredictionResult()).Class);
    }

    /// <summary>
    /// The real export path: the diagnostics are written from the labels as shown, here a QScore classification under a
    /// threshold above every confidence, so every cell is shown as Undetermined; the runner-up columns still name the
    /// second stored class and its score, and the decision margin column stays blank for a method that has none.
    /// </summary>
    [Fact]
    public async Task TheExportUnderAThresholdNamesTheStoredRunnerUp()
    {
        var data = TestProjects.ClassData(classes: 3, cellsPerClass: 5, genes: 100, seed: 91);
        var labels = data.BiologicalConditionPerFile.ToDictionary(kv => kv.Key, kv => kv.Value);
        var reference = TranscriptomicDatabase.FromParsed(new ReferenceDataService().BuildProteomicReference(data, labels));
        string path = await TestProjects.CreateWithReferenceAsync(reference);
        await TestProjects.AddRunsAsync(path, data.RawFileNames, "Quantitative");
        string export = Path.Combine(Path.GetDirectoryName(path)!, "diagnostics.tsv");

        var stored = await Task.Run(async () =>
        {
            var manager = new CellTypeClassificationManager();
            await manager.LoadDatabaseAsync(path);
            var predictions = await manager.GetOrComputePredictionsAsync(data, path, importId: 1, forceRecompute: true);
            var shown = ConfidenceThresholdView.Apply(predictions, 1.01)!;
            await manager.ExportClassificationDiagnosticsAsync(export, shown, data);
            return predictions;
        });
        SqlitePools.Release(path);

        var lines = File.ReadAllLines(export);
        var header = lines[0].Split('\t');
        int predicted = Array.IndexOf(header, "PredictedCellType"), runnerUp = Array.IndexOf(header, "RunnerUp"),
            runnerUpScore = Array.IndexOf(header, "RunnerUpScore"), margin = Array.IndexOf(header, "DecisionMargin");
        foreach (var row in lines.Skip(1).Select(l => l.Split('\t')))
        {
            var result = stored[row[0]];
            var second = result.Scores.Skip(1).First();
            Assert.Equal("Undetermined", row[predicted]);
            Assert.NotEqual(result.TopCellType, row[runnerUp]);
            Assert.Equal(second.Key, row[runnerUp]);
            Assert.Equal(second.Value.CompositeScore.ToString("F4", CultureInfo.InvariantCulture), row[runnerUpScore]);
            Assert.Equal("", row[margin]);
        }
    }

    /// <summary>
    /// A two-class reference (the case where QScore's standardised channels leave two possible confidences): the Profile
    /// confidence takes a different value for each cell.
    /// </summary>
    [Fact]
    public void ATwoClassReferenceGivesMoreThanTenDistinctConfidences()
    {
        var data = TestProjects.ClassData(classes: 2, cellsPerClass: 15, genes: 120, seed: 83);
        var labels = data.BiologicalConditionPerFile.ToDictionary(kv => kv.Key, kv => kv.Value);
        var reference = TranscriptomicDatabase.FromParsed(new ReferenceDataService().BuildProteomicReference(data, labels));

        int Distinct(string method)
        {
            var clf = ClassifierMethods.Create(method, reference);
            return data.RawFileNames.Select(r => Math.Round(clf.PredictCellType(CellTypeClassificationManager.ExtractProteinAbundances(data, r), null, null, null).Confidence, 12))
                                    .Distinct().Count();
        }
        int profile = Distinct("Profile"), qscore = Distinct("Quantitative");
        output.WriteLine($"distinct confidences over 30 cells: Profile {profile}, QScore {qscore}");
        Assert.True(profile > 10, $"{profile} distinct Profile confidences");
    }

    /// <summary>
    /// A Profile classification stored and reopened (no recomputation: one stored margin is changed by hand) gives back
    /// each run's raw decision margin, its runner-up and both raw correlations; the diagnostics export carries them.
    /// </summary>
    [Fact]
    public async Task TheMarginAndBothCorrelationsAreStoredRestoredAndExported()
    {
        var data = TestProjects.ClassData(classes: 3, cellsPerClass: 6, genes: 100, seed: 89);
        var labels = data.BiologicalConditionPerFile.ToDictionary(kv => kv.Key, kv => kv.Value);
        var reference = TranscriptomicDatabase.FromParsed(new ReferenceDataService().BuildProteomicReference(data, labels));
        string path = await TestProjects.CreateWithReferenceAsync(reference);
        await TestProjects.AddRunsAsync(path, data.RawFileNames, "Profile");

        var classified = await Task.Run(async () =>
        {
            var manager = new CellTypeClassificationManager();
            await manager.LoadDatabaseAsync(path);
            return await manager.GetOrComputePredictionsAsync(data, path, importId: 1, forceRecompute: true);
        });
        Assert.All(classified.Values, p => Assert.False(double.IsNaN(p.DecisionMargin)));

        const string changedRun = "C0_cell00";
        using (var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={path}"))
        {
            await connection.OpenAsync();
            using var command = connection.CreateCommand();
            command.CommandText = $"UPDATE raw_file_cell_type_classifications SET decision_margin = 0.5 WHERE raw_file_id = (SELECT raw_file_id FROM raw_files WHERE raw_file_name = '{changedRun}')";
            Assert.Equal(1, await command.ExecuteNonQueryAsync());
        }
        SqlitePools.Release(path);

        string export = Path.Combine(Path.GetDirectoryName(path)!, "diagnostics.tsv");
        var reopened = await Task.Run(async () =>
        {
            var manager = new CellTypeClassificationManager();
            await manager.LoadDatabaseAsync(path);
            var predictions = await manager.GetOrComputePredictionsAsync(data, path, importId: 1);
            await manager.ExportClassificationDiagnosticsAsync(export, predictions, data);
            return predictions;
        });

        Assert.Equal(0.5, reopened[changedRun].DecisionMargin);   // read from the project, not computed again
        foreach (var (run, before) in classified.Where(kv => kv.Key != changedRun))
        {
            var after = reopened[run];
            Assert.Equal(before.DecisionMargin, after.DecisionMargin);
            Assert.Equal(before.TopCellType, after.TopCellType);
            Assert.Equal(before.TopScore.SpearmanCorrelation, after.TopScore.SpearmanCorrelation);
            Assert.Equal(ClassifierMethods.RunnerUp(before).Class, ClassifierMethods.RunnerUp(after).Class);
            Assert.Equal(ClassifierMethods.RunnerUp(before).Score.SpearmanCorrelation, ClassifierMethods.RunnerUp(after).Score.SpearmanCorrelation);
        }

        var lines = File.ReadAllLines(export);
        var header = lines[0].Split('\t');
        int margin = Array.IndexOf(header, "DecisionMargin"), runnerUp = Array.IndexOf(header, "RunnerUp"), runnerUpScore = Array.IndexOf(header, "RunnerUpScore");
        Assert.Equal(Array.IndexOf(header, "Method") + 1, margin);
        foreach (var row in lines.Skip(1).Select(l => l.Split('\t')))
        {
            var result = reopened[row[0]];
            Assert.Equal(result.DecisionMargin.ToString("F4", CultureInfo.InvariantCulture), row[margin]);
            Assert.Equal(ClassifierMethods.RunnerUp(result).Class, row[runnerUp]);
            Assert.Equal(ClassifierMethods.RunnerUp(result).Score.CompositeScore.ToString("F4", CultureInfo.InvariantCulture), row[runnerUpScore]);
        }
    }

    /// <summary>
    /// A project whose classifications were stored before the decision margin had a column (here a Profile row written
    /// straight into the table a new project has) loads, with the margin unknown (NaN) and its confidence as stored.
    /// </summary>
    [Fact]
    public async Task AProjectStoredBeforeTheMarginColumnStillLoads()
    {
        var data = TestProjects.ClassData(classes: 2, cellsPerClass: 2, genes: 40, seed: 97);
        var labels = data.BiologicalConditionPerFile.ToDictionary(kv => kv.Key, kv => kv.Value);
        string path = await TestProjects.CreateWithReferenceAsync(
            TranscriptomicDatabase.FromParsed(new ReferenceDataService().BuildProteomicReference(data, labels)));
        await TestProjects.AddRunsAsync(path, data.RawFileNames, "Profile");
        using (var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={path}"))
        {
            await connection.OpenAsync();
            using var command = connection.CreateCommand();
            command.CommandText = @"INSERT INTO raw_file_cell_type_classifications
                (raw_file_id, predicted_cell_type, composite_score, spearman_correlation, specificity_score, hypergeometric_pvalue, confidence, scorer_method, classified_at)
                SELECT raw_file_id, 'C0', 0.9, 0.9, 0, 1, 0.02, 'Profile', '2026-12-01' FROM raw_files";
            await command.ExecuteNonQueryAsync();
            command.CommandText = "SELECT COUNT(*) FROM pragma_table_info('raw_file_cell_type_classifications') WHERE name = 'decision_margin'";
            Assert.Equal(0L, (long)(await command.ExecuteScalarAsync())!);
        }
        SqlitePools.Release(path);

        var loaded = await new CellTypeClassificationService(path).LoadCellTypeClassificationsAsync();
        SqlitePools.Release(path);

        Assert.Equal(4, loaded.Count);
        Assert.All(loaded.Values, p =>
        {
            Assert.True(double.IsNaN(p.DecisionMargin));
            Assert.Equal(0.02, p.Confidence);
            Assert.Equal("decision margin 0.020 (0.900 C0; runner-up not available)", ClassifierMethods.DescribeConfidence(p));
        });
    }

    /// <summary>
    /// GroundTruth2 with 1 reference cell per class (the benchmark's 200 draws, seed 42): the Profile confidence separates
    /// right from wrong calls with an AUROC of at least 0.95; and a two-class reference (R67 and H1975) gives more than 10
    /// distinct confidences.
    /// </summary>
    [BenchmarkFact]
    [Trait(TestCategory.Name, TestCategory.Slow)]
    public void OnGroundTruth2TheMarginSeparatesRightFromWrongCalls()
    {
        var data = GroundTruth2.Data;
        var labels = data.BiologicalConditionPerFile.Where(kv => GroundTruth2.Classes.Contains(kv.Value))
                                                     .Select(kv => new KeyValuePair<string, string>(kv.Key, kv.Value)).ToList();
        const int draws = 200;
        var calls = new List<(double confidence, bool right)>[draws];
        Parallel.For(0, draws, rep =>
        {
            var rng = new Random(42 * 31 + 1 * 7 + rep);   // the harness's draw of one cell per class
            var train = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var cls in labels.GroupBy(kv => kv.Value, StringComparer.OrdinalIgnoreCase))
                foreach (string run in cls.Select(kv => kv.Key).OrderBy(_ => rng.Next()).ToList().Take(1))
                    train[run] = cls.Key;
            var clf = new ProfileMethodClassifier(TranscriptomicDatabase.FromParsed(new ReferenceDataService().BuildProteomicReference(data, train)));
            calls[rep] = labels.Where(kv => !train.ContainsKey(kv.Key)).Select(kv =>
            {
                var result = clf.PredictCellType(CellTypeClassificationManager.ExtractProteinAbundances(data, kv.Key), null, null, null);
                return (result.Confidence, result.TopCellType == kv.Value);
            }).ToList();
        });
        var all = calls.SelectMany(c => c).ToList();
        var right = all.Where(c => c.right).Select(c => c.confidence).ToList();
        var wrong = all.Where(c => !c.right).Select(c => c.confidence).ToList();
        double auroc = ClassifierEvaluationService.Auroc(right, wrong);

        var pair = labels.Where(kv => kv.Value is "R67" or "H1975").ToDictionary(kv => kv.Key, kv => kv.Value);
        var twoClass = new ProfileMethodClassifier(TranscriptomicDatabase.FromParsed(new ReferenceDataService().BuildProteomicReference(data, pair)));
        int distinct = pair.Keys.Select(r => Math.Round(twoClass.PredictCellType(CellTypeClassificationManager.ExtractProteinAbundances(data, r), null, null, null).Confidence, 12)).Distinct().Count();

        output.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"1 reference cell per class, {draws} draws: {right.Count} right, {wrong.Count} wrong, AUROC of the confidence {auroc:F3}; two-class reference: {distinct} distinct confidences over {pair.Count} cells"));
        Assert.True(auroc >= 0.95, $"AUROC {auroc:F3}");
        Assert.True(distinct > 10, $"{distinct} distinct confidences");
    }
}
