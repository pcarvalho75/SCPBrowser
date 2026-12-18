using Microsoft.Data.Sqlite;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Classification;

/// <summary>
/// A Profile call with no runner-up (only one class could be scored) has no decision margin: the classifier stores
/// none, not 0, and every reader shows it blank, also for a project that stored 0 before; the call itself is kept.
/// </summary>
public sealed class NoRunnerUpMarginTests
{
    [Fact]
    public void AOneClassCallHasNoMarginAndKeepsItsCall()
    {
        var (data, reference) = TestProjects.OwnGenesOnly();
        string run = data.RawFileNames[0];
        var cell = CellTypeClassificationManager.ExtractProteinAbundances(data, run);

        var result = new ProfileMethodClassifier(reference).PredictCellType(cell, null, null, null);

        Assert.Equal(data.BiologicalConditionPerFile[run], result.TopCellType);
        Assert.Single(result.Scores);
        Assert.True(double.IsNaN(result.DecisionMargin));
        Assert.True(double.IsNaN(result.Confidence));
        Assert.True(ClassifierMethods.HasNoMargin(result));
        Assert.StartsWith("no decision margin (", ClassifierMethods.DescribeConfidence(result));
    }

    [Fact]
    public async Task AOneClassCallStoresAndExportsNoMargin()
    {
        var (data, path, calls) = await ClassifiedProjectAsync();

        Assert.Equal(0L, await ScalarAsync(path, "SELECT COUNT(*) FROM raw_file_cell_type_classifications WHERE decision_margin IS NOT NULL"));
        Assert.Equal(data.RawFileNames.Count, (int)await ScalarAsync(path, "SELECT COUNT(*) FROM raw_file_cell_type_classifications"));
        await AssertReopenedShowsNoMarginAsync(data, path, calls);
    }

    [Fact]
    public async Task AProjectThatStoredZeroForSuchACallShowsItBlankToo()
    {
        var (data, path, calls) = await ClassifiedProjectAsync();
        // As the classifier stored it before: a margin of 0.
        await ScalarAsync(path, "UPDATE raw_file_cell_type_classifications SET decision_margin = 0, confidence = 0");

        await AssertReopenedShowsNoMarginAsync(data, path, calls);
    }

    [Fact]
    public async Task AStoredZeroThatAlsoHasAPercentileShowsNoMargin()
    {
        // A reference with its own scale stored the percentile of that 0 beside it. Reopening still shows no margin.
        var (data, path, _) = await ClassifiedProjectAsync();
        await ScalarAsync(path,
            "UPDATE raw_file_cell_type_classifications SET decision_margin = 0, confidence = 0.25, margin_percentile = 0.25");

        var manager = new CellTypeClassificationManager();
        await manager.LoadDatabaseAsync(path);
        var reopened = await manager.GetOrComputePredictionsAsync(data, path, importId: 1);

        Assert.All(reopened.Values, p =>
        {
            Assert.Equal(0.25, p.MarginPercentile);
            Assert.True(ClassifierMethods.HasNoMargin(p));
            string hover = ClassifierMethods.DescribeConfidence(p);
            Assert.StartsWith("no decision margin (", hover);
            Assert.DoesNotContain("percentile", hover);
            Assert.False(ClassifierMethods.ConfidenceThresholdAppliesTo(p));
        });

        string file = Path.Combine(TestData.NewScratchFolder("no-runner-up-percentile"), "diagnostics.tsv");
        await manager.ExportClassificationDiagnosticsAsync(file, reopened, data, null, path);
        SqlitePools.Release(path);
        var lines = File.ReadAllLines(file).Where(l => l.Length > 0).ToList();
        var header = lines[0].Split('\t');
        int confidence = Array.IndexOf(header, "Confidence");
        int margin = Array.IndexOf(header, "DecisionMargin");
        int percentile = Array.IndexOf(header, "MarginPercentile");
        Assert.All(lines.Skip(1), line =>
        {
            var cells = line.Split('\t');
            Assert.Equal("", cells[confidence]);
            Assert.Equal("", cells[margin]);
            Assert.Equal("", cells[percentile]);
        });
    }

    [Fact]
    public void TheConfidenceMapDrawsNoMarginForSuchACall()
    {
        var (data, _) = TestProjects.OwnGenesOnly();

        var map = ConfidenceMapBuilder.Compute(data, ClassifierMethods.Profile);

        Assert.Equal(data.RawFileNames.Count, map.Rows.Count);
        Assert.All(map.Rows, row => Assert.True(double.IsNaN(row.Margin)));
        Assert.DoesNotContain("NaN", ConfidenceMapBuilder.BuildHtml(map));
    }

    /// <summary>The one-class data classified by the Profile method in a project, and the calls made.</summary>
    private static async Task<(ProteomicsData Data, string Path, Dictionary<string, string> Calls)> ClassifiedProjectAsync()
    {
        var (data, reference) = TestProjects.OwnGenesOnly();
        string path = await TestProjects.CreateWithReferenceAsync(reference);
        await TestProjects.AddRunsAsync(path, data.RawFileNames, ClassifierMethods.Profile);
        var manager = new CellTypeClassificationManager();
        await manager.LoadDatabaseAsync(path);
        var predictions = await manager.GetOrComputePredictionsAsync(data, path, importId: 1, forceRecompute: true);
        SqlitePools.Release(path);

        Assert.All(predictions, kv => Assert.Equal(data.BiologicalConditionPerFile[kv.Key], kv.Value.TopCellType));
        return (data, path, predictions.ToDictionary(kv => kv.Key, kv => kv.Value.TopCellType));
    }

    /// <summary>Reopens the project: the stored calls are kept, the hover and the export show no margin.</summary>
    private static async Task AssertReopenedShowsNoMarginAsync(ProteomicsData data, string path, Dictionary<string, string> calls)
    {
        var manager = new CellTypeClassificationManager();
        await manager.LoadDatabaseAsync(path);
        var reopened = await manager.GetOrComputePredictionsAsync(data, path, importId: 1);

        Assert.Equal(calls.OrderBy(kv => kv.Key), reopened.ToDictionary(kv => kv.Key, kv => kv.Value.TopCellType).OrderBy(kv => kv.Key));
        Assert.All(reopened.Values, p =>
        {
            Assert.True(ClassifierMethods.HasNoMargin(p));
            Assert.StartsWith("no decision margin (", ClassifierMethods.DescribeConfidence(p));
        });

        string file = Path.Combine(TestData.NewScratchFolder("no-runner-up-margin"), "diagnostics.tsv");
        await manager.ExportClassificationDiagnosticsAsync(file, reopened, data, null, path);
        SqlitePools.Release(path);
        var lines = File.ReadAllLines(file).Where(l => l.Length > 0).ToList();
        var header = lines[0].Split('\t');
        int confidence = Array.IndexOf(header, "Confidence"), margin = Array.IndexOf(header, "DecisionMargin");
        Assert.Equal(data.RawFileNames.Count, lines.Count - 1);
        Assert.All(lines.Skip(1), line =>
        {
            var cells = line.Split('\t');
            Assert.Equal("", cells[confidence]);
            Assert.Equal("", cells[margin]);
        });
    }

    private static async Task<long> ScalarAsync(string path, string sql)
    {
        using var connection = new SqliteConnection($"Data Source={path};Pooling=False");
        await connection.OpenAsync();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        object value = await command.ExecuteScalarAsync();
        return value is long n ? n : 0;
    }
}
