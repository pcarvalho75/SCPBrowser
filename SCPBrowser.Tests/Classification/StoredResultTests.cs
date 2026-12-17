using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using Xunit.Abstractions;

namespace SCPBrowser.Tests.Classification;

/// <summary>
/// A stored classification is complete: every cell type the classifier scored for a run is stored with all its values
/// (the pooled score, the profile correlation, the method's other channels, marker coverage, marker and prior
/// adjustments) in the order the classifier listed them, and the run's row carries the call's marker coverage and
/// adjustments, the method and the parameters of the pass. Reopening the project gives back every class score, so the
/// runner-up and the margin survive and the diagnostics export is the same file before and after.
/// </summary>
public class StoredResultTests(ITestOutputHelper output)
{
    private sealed record StoredScore(string Run, string CellType, int Rank, double Composite, double Spearman, double Specificity,
        double PValue, double Coverage, double MarkerAdjustment, double PriorAdjustment, double SignatureRank, double Auroc, double Detection);

    private sealed record StoredRow(string Run, string CellType, string Method, double Coverage, double MarkerAdjustment,
        double PriorAdjustment, string Parameters);

    private static async Task<(ProteomicsData data, string path, CellTypeClassificationManager manager)> ProjectAsync(string method)
    {
        var data = TestProjects.ClassData(classes: 3, cellsPerClass: 8, genes: 200, seed: 21);
        string path = await TestProjects.CreateWithReferenceAsync(
            TestProjects.Reference(Enumerable.Range(0, 200).Select(TestProjects.Gene).ToList(), ["C0", "C1", "C2"]));
        await TestProjects.AddRunsAsync(path, data.RawFileNames, method);
        var manager = new CellTypeClassificationManager();
        await manager.LoadDatabaseAsync(path);
        return (data, path, manager);
    }

    private static double Real(SqliteDataReader r, int i) => r.IsDBNull(i) ? double.NaN : r.GetDouble(i);

    private static async Task<List<StoredScore>> ReadScoresAsync(string path)
    {
        var rows = new List<StoredScore>();
        using var connection = new SqliteConnection($"Data Source={path}");
        await connection.OpenAsync();
        using var command = connection.CreateCommand();
        command.CommandText = $@"
            SELECT rf.raw_file_name, s.cell_type, s.score_rank, s.composite_score, s.spearman_correlation, s.specificity_score,
                   s.hypergeometric_pvalue, s.marker_coverage, s.key_marker_adjustment, s.prior_adjustment,
                   s.signature_rank, s.auroc, s.detection_log_likelihood
            FROM {CellTypeClassificationService.ClassScoresTable} s JOIN raw_files rf ON rf.raw_file_id = s.raw_file_id
            ORDER BY rf.raw_file_name, s.score_rank";
        using var r = await command.ExecuteReaderAsync();
        while (await r.ReadAsync())
            rows.Add(new StoredScore(r.GetString(0), r.GetString(1), r.GetInt32(2), Real(r, 3), Real(r, 4), Real(r, 5), Real(r, 6),
                                     Real(r, 7), Real(r, 8), Real(r, 9), Real(r, 10), Real(r, 11), Real(r, 12)));
        SqliteConnection.ClearPool(connection);
        return rows;
    }

    private static async Task<List<StoredRow>> ReadRowsAsync(string path)
    {
        var rows = new List<StoredRow>();
        using var connection = new SqliteConnection($"Data Source={path}");
        await connection.OpenAsync();
        using var command = connection.CreateCommand();
        command.CommandText = @"
            SELECT rf.raw_file_name, c.predicted_cell_type, c.scorer_method, c.marker_coverage, c.key_marker_adjustment,
                   c.prior_adjustment, c.parameters
            FROM raw_file_cell_type_classifications c JOIN raw_files rf ON rf.raw_file_id = c.raw_file_id
            ORDER BY rf.raw_file_name";
        using var r = await command.ExecuteReaderAsync();
        while (await r.ReadAsync())
            rows.Add(new StoredRow(r.GetString(0), r.GetString(1), r.GetString(2), Real(r, 3), Real(r, 4), Real(r, 5),
                                   r.IsDBNull(6) ? null : r.GetString(6)));
        SqliteConnection.ClearPool(connection);
        return rows;
    }

    /// <summary>
    /// Equal to the last bit, NaN included (a value the method did not compute is stored as NULL), except for the sign
    /// of a zero, which SQLite does not keep.
    /// </summary>
    private static void Same(double expected, double actual)
    {
        if (expected == 0.0 && actual == 0.0) return;
        Assert.Equal(BitConverter.DoubleToInt64Bits(expected), BitConverter.DoubleToInt64Bits(actual));
    }

    [Fact]
    public async Task EveryClassOfEveryRunIsStoredWithTheClassifiersOwnValues()
    {
        var (data, path, manager) = await ProjectAsync("Quantitative");

        var predictions = await manager.GetOrComputePredictionsAsync(data, path, importId: 1, forceRecompute: true);

        var scores = await ReadScoresAsync(path);
        Assert.Equal(data.RawFileNames.Count * 3, scores.Count);
        foreach (var (run, prediction) in predictions)
        {
            var stored = scores.Where(s => s.Run == run).ToList();
            Assert.Equal(prediction.Scores.Keys, stored.Select(s => s.CellType));        // the classifier's order, the call first
            Assert.Equal(prediction.TopCellType, stored[0].CellType);
            foreach (var s in stored)
            {
                var score = prediction.Scores[s.CellType];
                Same(score.CompositeScore, s.Composite);
                Same(score.SpearmanCorrelation, s.Spearman);
                Assert.Equal(4, score.Channels.Length);
                Same(score.Channels[0], s.Spearman);
                Same(score.Channels[1], s.SignatureRank);
                Same(score.Channels[2], s.Auroc);
                Same(score.Channels[3], s.Detection);
                // QScore computes no specificity, enrichment p-value or marker coverage: they are stored as not computed.
                Assert.True(double.IsNaN(s.Specificity) && double.IsNaN(s.PValue) && double.IsNaN(s.Coverage));
            }
        }

        var rows = await ReadRowsAsync(path);
        Assert.Equal(data.RawFileNames.Count, rows.Count);
        Assert.All(rows, row => Assert.Equal("Quantitative", row.Method));
        Assert.All(rows, row => Assert.True(double.IsNaN(row.Coverage)));
        using var parameters = JsonDocument.Parse(rows[0].Parameters);
        Assert.Equal("Quantitative", parameters.RootElement.GetProperty("method").GetString());
        Assert.Equal(["C0", "C1", "C2"], parameters.RootElement.GetProperty("reference_classes").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal([1.0, 1.0, 1.0, 1.0], parameters.RootElement.GetProperty("channel_weights").EnumerateArray().Select(e => e.GetDouble()));
        Assert.All(rows, row => Assert.Equal(rows[0].Parameters, row.Parameters));
        output.WriteLine(rows[0].Parameters);
    }

    [Fact]
    public async Task TheStandardMethodStoresItsPerClassValuesAndNoChannels()
    {
        var (data, path, manager) = await ProjectAsync("Standard");

        var predictions = await manager.GetOrComputePredictionsAsync(data, path, importId: 1, forceRecompute: true);

        var scores = await ReadScoresAsync(path);
        Assert.Equal(data.RawFileNames.Count * 3, scores.Count);
        foreach (var s in scores)
        {
            var score = predictions[s.Run].Scores[s.CellType];
            Same(score.CompositeScore, s.Composite);
            Same(score.SpearmanCorrelation, s.Spearman);
            Same(score.SpecificityScore, s.Specificity);
            Same(score.HypergeometricPValue, s.PValue);
            Same(score.MarkerCoverage, s.Coverage);
            Assert.True(double.IsNaN(s.SignatureRank) && double.IsNaN(s.Auroc) && double.IsNaN(s.Detection));
        }
        Assert.All(scores.Where(s => s.Rank == 0), s => Assert.Equal(predictions[s.Run].TopCellType, s.CellType));
        Assert.All(scores, s => Assert.False(double.IsNaN(s.Specificity) || double.IsNaN(s.PValue) || double.IsNaN(s.Coverage)));

        var rows = await ReadRowsAsync(path);
        Assert.All(rows, row => Same(predictions[row.Run].TopScore.MarkerCoverage, row.Coverage));
        using var parameters = JsonDocument.Parse(rows[0].Parameters);
        Assert.Equal("Standard", parameters.RootElement.GetProperty("method").GetString());
        Assert.Equal(CellTypePredictor.TSpearman, parameters.RootElement.GetProperty("softmax_temperatures").GetProperty("spearman").GetDouble());
    }

    [Fact]
    public async Task TheProfileMethodStoresItsCorrelationAndMarkerShareAndNothingItDoesNotCompute()
    {
        var (data, path, manager) = await ProjectAsync(ClassifierMethods.Profile);
        var markers = new Dictionary<string, HashSet<string>> { ["C1"] = [TestProjects.Gene(1), TestProjects.Gene(4)] };

        var predictions = await manager.GetOrComputePredictionsAsync(data, path, importId: 1, keyMarkers: markers, forceRecompute: true,
                                                                     priorWeights: new Dictionary<string, double> { ["C2"] = 3.0 });

        var scores = await ReadScoresAsync(path);
        Assert.Equal(predictions.Values.Sum(p => p.Scores.Count), scores.Count);
        foreach (var s in scores)
        {
            var score = predictions[s.Run].Scores[s.CellType];
            Same(score.CompositeScore, s.Composite);
            Same(score.SpearmanCorrelation, s.Spearman);
            Same(score.KeyMarkerAdjustment, s.MarkerAdjustment);
            // The profile correlation with its marker share is all the method computes; it applies no prior.
            Assert.True(double.IsNaN(s.Specificity) && double.IsNaN(s.PValue) && double.IsNaN(s.Coverage) && double.IsNaN(s.PriorAdjustment));
            Assert.True(double.IsNaN(s.SignatureRank) && double.IsNaN(s.Auroc) && double.IsNaN(s.Detection));
        }
        foreach (var row in await ReadRowsAsync(path))
        {
            Assert.Equal(ClassifierMethods.Profile, row.Method);
            Same(predictions[row.Run].TopScore.KeyMarkerAdjustment, row.MarkerAdjustment);
            Assert.True(double.IsNaN(row.Coverage) && double.IsNaN(row.PriorAdjustment));
        }
    }

    [Fact]
    public async Task KeyMarkersAndPriorsAreStoredOnTheRowAndForEveryClass()
    {
        var (data, path, manager) = await ProjectAsync("Quantitative");
        var markers = new Dictionary<string, HashSet<string>> { ["C1"] = [TestProjects.Gene(1), TestProjects.Gene(4), "NOTINDATA"] };
        var priors = new Dictionary<string, double> { ["C2"] = 3.0 };

        var predictions = await manager.GetOrComputePredictionsAsync(data, path, importId: 1, keyMarkers: markers,
                                                                     forceRecompute: true, priorWeights: priors);

        // The prior term of each class: ln(weight / total / uniform), with weights 1, 1 and 3.
        var expectedPrior = new Dictionary<string, double> { ["C0"] = Math.Log(0.2 * 3), ["C1"] = Math.Log(0.2 * 3), ["C2"] = Math.Log(0.6 * 3) };
        var scores = await ReadScoresAsync(path);
        Assert.Equal(data.RawFileNames.Count * 3, scores.Count);
        foreach (var s in scores)
        {
            Assert.Equal(expectedPrior[s.CellType], s.PriorAdjustment, 12);
            Same(predictions[s.Run].Scores[s.CellType].KeyMarkerAdjustment, s.MarkerAdjustment);
            if (s.CellType != "C1") Assert.Equal(0.0, s.MarkerAdjustment);
        }
        Assert.Contains(scores, s => s.CellType == "C1" && s.MarkerAdjustment != 0.0);

        foreach (var row in await ReadRowsAsync(path))
        {
            Same(predictions[row.Run].TopScore.KeyMarkerAdjustment, row.MarkerAdjustment);
            Assert.Equal(expectedPrior[row.CellType], row.PriorAdjustment, 12);
            using var parameters = JsonDocument.Parse(row.Parameters);
            Assert.Equal(["GENE0001", "GENE0004", "NOTINDATA"],
                         parameters.RootElement.GetProperty("key_markers").GetProperty("C1").EnumerateArray().Select(e => e.GetString()));
            Assert.Equal(3.0, parameters.RootElement.GetProperty("prior_weights").GetProperty("C2").GetDouble());
        }
    }

    [Fact]
    public async Task ClearingTheClassificationsClearsTheirClassValues()
    {
        var (data, path, manager) = await ProjectAsync("Quantitative");
        await manager.GetOrComputePredictionsAsync(data, path, importId: 1, forceRecompute: true);
        Assert.NotEmpty(await ReadScoresAsync(path));

        await new CellTypeClassificationService(path).DeleteAllCellTypeClassificationsAsync();

        Assert.Empty(await ReadScoresAsync(path));
        Assert.Empty(await ReadRowsAsync(path));
    }

    [Fact]
    public async Task RemovingAConditionRemovesTheClassValuesOfItsRuns()
    {
        var (data, path, manager) = await ProjectAsync("Quantitative");
        await manager.GetOrComputePredictionsAsync(data, path, importId: 1, forceRecompute: true);
        using (var connection = new SqliteConnection($"Data Source={path}"))
        {
            await connection.OpenAsync();
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE raw_files SET biological_condition = substr(raw_file_name, 1, 2)";
            await command.ExecuteNonQueryAsync();
            SqliteConnection.ClearPool(connection);
        }

        await new ParquetDataService(path).DeleteConditionCascadeAsync("C0");

        var scores = await ReadScoresAsync(path);
        Assert.DoesNotContain(scores, s => s.Run.StartsWith("C0", StringComparison.Ordinal));
        Assert.Equal(16 * 3, scores.Count);
        using (var connection = new SqliteConnection($"Data Source={path}"))
        {
            await connection.OpenAsync();
            using var command = connection.CreateCommand();
            command.CommandText = $"SELECT COUNT(*) FROM {CellTypeClassificationService.ClassScoresTable}";
            Assert.Equal(16L * 3, (long)(await command.ExecuteScalarAsync())!);   // no orphan rows either
            SqliteConnection.ClearPool(connection);
        }
    }

    /// <summary>Records the progress messages of a pass, to tell a load from a recomputation.</summary>
    private sealed class MessageLog : IProgressReporter
    {
        public readonly List<string> Messages = new();
        public void ReportMessage(string message) { lock (Messages) Messages.Add(message); }
        public void ReportProgress(string progress) { lock (Messages) Messages.Add(progress); }
    }

    /// <summary>
    /// Opens the project afresh, as a new session does, and gets its classifications without forcing a recomputation:
    /// they come from the file. A session asks with the project's own key markers and priors, the ones the stored
    /// classifications were made with (a stored call is served only for the settings it was made with).
    /// </summary>
    private static async Task<(CellTypeClassificationManager manager, Dictionary<string, CellTypePredictionResult> predictions)> ReopenAsync(
        ProteomicsData data, string path, Dictionary<string, HashSet<string>>? keyMarkers = null, Dictionary<string, double>? priorWeights = null)
    {
        SqlitePools.Release(path);
        var manager = new CellTypeClassificationManager();
        await manager.LoadDatabaseAsync(path);
        var log = new MessageLog();
        var predictions = await manager.GetOrComputePredictionsAsync(data, path, importId: 1, log, keyMarkers: keyMarkers,
            priorWeights: priorWeights);
        Assert.DoesNotContain(log.Messages, m => m.StartsWith("Computing", StringComparison.Ordinal));
        return (manager, predictions);
    }

    private static async Task<byte[]> ExportAsync(CellTypeClassificationManager manager, Dictionary<string, CellTypePredictionResult> predictions,
        ProteomicsData data)
    {
        string file = Path.Combine(TestData.NewScratchFolder("diagnostics"), "diagnostics.tsv");
        await manager.ExportClassificationDiagnosticsAsync(file, predictions, data);
        return await File.ReadAllBytesAsync(file);
    }

    [Theory]
    [InlineData("Quantitative")]
    [InlineData("Standard")]
    public async Task AReopenedProjectExportsTheSameDiagnostics(string method)
    {
        var (data, path, manager) = await ProjectAsync(method);
        var markers = new Dictionary<string, HashSet<string>> { ["C1"] = [TestProjects.Gene(1), TestProjects.Gene(4), "NOTINDATA"] };
        var priors = new Dictionary<string, double> { ["C2"] = 3.0 };
        var computed = await manager.GetOrComputePredictionsAsync(data, path, importId: 1, keyMarkers: markers,
                                                                  forceRecompute: true, priorWeights: priors);
        byte[] before = await ExportAsync(manager, computed, data);

        var (reopened, loaded) = await ReopenAsync(data, path, markers, priors);
        byte[] after = await ExportAsync(reopened, loaded, data);

        Assert.Equal(Encoding.UTF8.GetString(before), Encoding.UTF8.GetString(after));
        Assert.Equal(before, after);
    }

    [Fact]
    public async Task TheRunnerUpAndTheMarginSurviveAReopen()
    {
        var (data, path, manager) = await ProjectAsync("Quantitative");
        var computed = await manager.GetOrComputePredictionsAsync(data, path, importId: 1, forceRecompute: true);

        var (_, loaded) = await ReopenAsync(data, path);

        Assert.Equal(computed.Keys.Order(), loaded.Keys.Order());
        foreach (var (run, expected) in computed)
        {
            var actual = loaded[run];
            Assert.Equal(expected.TopCellType, actual.TopCellType);
            Assert.Equal("Quantitative", actual.ScorerMethod);
            Same(expected.Confidence, actual.Confidence);
            Assert.Equal(expected.Scores.Keys, actual.Scores.Keys);   // the classifier's order: call, runner-up, ...
            Assert.Same(actual.Scores[actual.TopCellType], actual.TopScore);
            foreach (var (cellType, score) in expected.Scores)
            {
                var back = actual.Scores[cellType];
                Same(score.CompositeScore, back.CompositeScore);
                Same(score.SpearmanCorrelation, back.SpearmanCorrelation);
                Same(score.KeyMarkerAdjustment, back.KeyMarkerAdjustment);
                Same(score.PriorAdjustment, back.PriorAdjustment);
                Assert.Equal(score.Channels.Select(BitConverter.DoubleToInt64Bits), back.Channels.Select(BitConverter.DoubleToInt64Bits));
            }
            // The margin between the call and the runner-up, on the profile correlation and on the pooled score.
            var second = expected.Scores.Keys.ElementAt(1);
            Same(expected.TopScore.SpearmanCorrelation - expected.Scores[second].SpearmanCorrelation,
                 actual.TopScore.SpearmanCorrelation - actual.Scores[second].SpearmanCorrelation);
        }
    }

    [Fact]
    public async Task AProjectSavedBeforeClassValuesWereStoredLoadsItsCallsAsSavedAndIsNotWritten()
    {
        // The classifications table as an older release wrote it: the call's values only, no per-class table.
        var (data, path, _) = await ProjectAsync("Quantitative");
        using (var connection = new SqliteConnection($"Data Source={path}"))
        {
            await connection.OpenAsync();
            using var command = connection.CreateCommand();
            command.CommandText = @"
                INSERT INTO raw_file_cell_type_classifications
                    (raw_file_id, predicted_cell_type, composite_score, spearman_correlation, specificity_score, hypergeometric_pvalue, confidence, scorer_method)
                SELECT raw_file_id, 'C1', 0.75, 0.5, 0.0, 1.0, 0.75, 'Quantitative' FROM raw_files";
            await command.ExecuteNonQueryAsync();
            SqliteConnection.ClearPool(connection);
        }
        var stamp = File.GetLastWriteTimeUtc(path);
        long length = new FileInfo(path).Length;

        var loaded = await new CellTypeClassificationService(path).LoadCellTypeClassificationsAsync();

        Assert.Equal(data.RawFileNames.Count, loaded.Count);
        Assert.All(loaded.Values, p =>
        {
            Assert.Equal("C1", p.TopCellType);
            Assert.Equal(["C1"], p.Scores.Keys);
            Assert.Equal(0.75, p.TopScore.CompositeScore);
            Assert.Equal(0.5, p.TopScore.SpearmanCorrelation);
            Assert.Null(p.TopScore.Channels);
        });
        SqlitePools.Release(path);
        Assert.Equal(stamp, File.GetLastWriteTimeUtc(path));
        Assert.Equal(length, new FileInfo(path).Length);
        using (var connection = new SqliteConnection($"Data Source={path};Mode=ReadOnly"))
        {
            await connection.OpenAsync();
            using var command = connection.CreateCommand();
            command.CommandText = $"SELECT COUNT(*) FROM sqlite_master WHERE name = '{CellTypeClassificationService.ClassScoresTable}'";
            Assert.Equal(0L, (long)(await command.ExecuteScalarAsync())!);
            SqliteConnection.ClearPool(connection);
        }
    }

    [DataFact]
    public async Task AClassificationOfGroundTruth2StoresEveryCellTimesEveryClass()
    {
        // The 90 cells of the five benchmark classes, classified against a reference built from them.
        var all = GroundTruth2.Data;
        var cells = all.RawFileNames.Where(run => GroundTruth2.Classes.Contains(all.BiologicalConditionPerFile[run])).ToList();
        var data = new ProteomicsData { TotalRawFiles = cells.Count };
        data.RawFileNames.AddRange(cells);
        foreach (string run in cells) data.BiologicalConditionPerFile[run] = all.BiologicalConditionPerFile[run];
        foreach (var (protein, perRun) in all.ProteinQuantMatrix)
            data.ProteinQuantMatrix[protein] = perRun.Where(kv => data.BiologicalConditionPerFile.ContainsKey(kv.Key)).ToDictionary(kv => kv.Key, kv => kv.Value);
        foreach (var (protein, gene) in all.ProteinToGeneMap) data.ProteinToGeneMap[protein] = gene;
        string path = await TestProjects.CreateWithReferenceAsync(
            TranscriptomicDatabase.FromParsed(new ReferenceDataService().BuildProteomicReference(data, data.BiologicalConditionPerFile)));
        await TestProjects.AddRunsAsync(path, cells, "Quantitative");
        var manager = new CellTypeClassificationManager();
        await manager.LoadDatabaseAsync(path);

        var predictions = await manager.GetOrComputePredictionsAsync(data, path, importId: 1, forceRecompute: true);

        var scores = await ReadScoresAsync(path);
        output.WriteLine($"{predictions.Count} cells, {scores.Count} stored class rows");
        Assert.Equal(90, predictions.Count);
        Assert.Equal(450, scores.Count);
        Assert.Equal(90, (await ReadRowsAsync(path)).Count);
        // A value QScore does not compute is NULL, not the Standard method's neutral 0 or 1.
        Assert.All(scores, s => Assert.True(double.IsNaN(s.Specificity) && double.IsNaN(s.PValue) && double.IsNaN(s.Coverage)));
        Assert.All(scores, s => Assert.False(double.IsNaN(s.Composite) || double.IsNaN(s.Spearman) || double.IsNaN(s.Auroc)));

        // Export the diagnostics, reopen, export again: the same file.
        byte[] before = await ExportAsync(manager, predictions, data);
        var (reopened, loaded) = await ReopenAsync(data, path);
        Assert.Equal(before, await ExportAsync(reopened, loaded, data));
        output.WriteLine($"diagnostics export of {before.Length} bytes identical after a reopen");
    }
}
