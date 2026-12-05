using Microsoft.Data.Sqlite;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Classification;

/// <summary>
/// A reference carries the scale of its numbers (log2 or linear expression; detection as a fraction or a percent),
/// set by whoever produced it and stored with it, so that no scorer has to guess the scale from the largest value.
/// References stored before the scale was recorded get the scale that guess gives.
/// </summary>
public class ReferenceScaleTests
{
    [Fact]
    public async Task ACountTableOfSmallCountsIsReadAsLinear()
    {
        // Counts up to 30: the old largest-value rule (log2 when nothing exceeds 40) read this count table as log2.
        string folder = TestData.NewScratchFolder("small-counts");
        string matrix = Path.Combine(folder, "matrix.tsv"), metadata = Path.Combine(folder, "metadata.tsv");
        File.WriteAllLines(matrix, new[] { "gene\tc1\tc2\tc3\tc4" }
            .Concat(Enumerable.Range(0, 30).Select(g => $"G{g:D3}\t{g + 1}\t{30 - g}\t{(g % 5) + 1}\t{(g * 7 % 30) + 1}")));
        File.WriteAllLines(metadata, ["CellID\tAge\tSex\tBatch\tCellType", "c1\tNA\tNA\tb\tA", "c2\tNA\tNA\tb\tA", "c3\tNA\tNA\tb\tB", "c4\tNA\tNA\tb\tB"]);
        string output = Path.Combine(folder, "reference.db");

        await TranscriptomicConverterUtility.ConvertTsvToSqliteAsync(matrix, metadata, output);
        var reference = await new ReferenceDataService().LoadTranscriptomicDataAsync(output);
        var scorer = new QuantitativeCellTypeScorer(reference!);

        Assert.False(scorer.SourceIsLog2);
        Assert.False(scorer.PercentIsHundredScale);
        Assert.Equal(ExpressionScale.Linear, reference.ExpressionScale);
        Assert.Equal(DetectionScale.Fraction, reference.DetectionScale);
    }

    /// <summary>A two-class reference whose medians reach <paramref name="maxMedian"/> and shares reach <paramref name="maxShare"/>.</summary>
    private static TranscriptomicDatabase Reference(double maxMedian, double maxShare)
    {
        var db = TestProjects.Reference(Enumerable.Range(0, 60).Select(TestProjects.Gene).ToList());
        foreach (var profile in db.CellTypeProfiles.Values)
            foreach (string gene in profile.MedianExpression.Keys.ToList())
            {
                profile.MedianExpression[gene] = profile.MedianExpression[gene] / 20.0 * maxMedian;
                profile.PercentExpressing[gene] = maxShare;
            }
        return db;
    }

    private static async Task DropStoredScalesAsync(string path)
    {
        using (var connection = new SqliteConnection($"Data Source={path}"))
        {
            await connection.OpenAsync();
            using var command = connection.CreateCommand();
            command.CommandText = "DROP TABLE IF EXISTS reference_info";
            await command.ExecuteNonQueryAsync();
        }
        SqliteConnection.ClearAllPools();
    }

    [Theory]
    [InlineData(25.0, 100.0, ExpressionScale.Log2, DetectionScale.Percent)]     // a reference built from runs
    [InlineData(6317.0, 0.8, ExpressionScale.Linear, DetectionScale.Fraction)]  // a count table of large counts
    public async Task AReferenceStoredWithoutScalesGetsTheScaleTheOldRuleGives(
        double maxMedian, double maxShare, ExpressionScale expression, DetectionScale detection)
    {
        string path = await TestProjects.CreateWithReferenceAsync(Reference(maxMedian, maxShare));
        await DropStoredScalesAsync(path);

        var reference = await new ReferenceDataService().LoadTranscriptomicDataAsync(path);
        var scorer = new QuantitativeCellTypeScorer(reference!);

        Assert.Equal(expression, reference!.ExpressionScale);
        Assert.Equal(detection, reference.DetectionScale);
        Assert.Equal(expression == ExpressionScale.Log2, scorer.SourceIsLog2);
        Assert.Equal(detection == DetectionScale.Percent, scorer.PercentIsHundredScale);
    }

    [Fact]
    public async Task StoredScalesWinOverTheLargestValue()
    {
        // Medians up to 10 and shares up to 1: the old rule would say log2 and fraction.
        var written = Reference(maxMedian: 10, maxShare: 1.0);
        written.ExpressionScale = ExpressionScale.Linear;
        written.DetectionScale = DetectionScale.Percent;
        string path = await TestProjects.CreateWithReferenceAsync(written);

        var reference = await new ReferenceDataService().LoadTranscriptomicDataAsync(path);
        var scorer = new QuantitativeCellTypeScorer(reference!);

        Assert.Equal(ExpressionScale.Linear, reference!.ExpressionScale);
        Assert.Equal(DetectionScale.Percent, reference.DetectionScale);
        Assert.False(scorer.SourceIsLog2);
        Assert.True(scorer.PercentIsHundredScale);
    }

    [Fact]
    public async Task AReferenceBuiltFromRunsIsStoredAsLog2AndPercent()
    {
        var data = TestProjects.GeneData(runs: 6, genes: 80);
        var labels = data.BiologicalConditionPerFile.ToDictionary(kv => kv.Key, kv => kv.Value);
        var built = TranscriptomicDatabase.FromParsed(new ReferenceDataService().BuildProteomicReference(data, labels));
        Assert.Equal(ExpressionScale.Log2, built.ExpressionScale);
        Assert.Equal(DetectionScale.Percent, built.DetectionScale);

        string path = await TestProjects.CreateWithReferenceAsync(built);
        var reference = await new ReferenceDataService().LoadTranscriptomicDataAsync(path);

        Assert.Equal(ExpressionScale.Log2, reference!.ExpressionScale);
        Assert.Equal(DetectionScale.Percent, reference.DetectionScale);
    }

    [Fact]
    public async Task ClearingTheReferenceClearsItsScales()
    {
        var written = Reference(maxMedian: 10, maxShare: 1.0);
        written.ExpressionScale = ExpressionScale.Linear;
        string path = await TestProjects.CreateWithReferenceAsync(written);

        await new ReferenceDataService().ClearTranscriptomicDataAsync(path);
        SqliteConnection.ClearAllPools();

        using var connection = new SqliteConnection($"Data Source={path}");
        await connection.OpenAsync();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM reference_info";
        Assert.Equal(0L, (long)(await command.ExecuteScalarAsync())!);
    }
}
