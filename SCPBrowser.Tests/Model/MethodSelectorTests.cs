using Microsoft.Data.Sqlite;
using SCPBrowser.Services;
using SCPBrowser.Tests.Classification;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Model;

/// <summary>
/// A project keeps the classification method that made its stored classifications until it is reclassified: each of
/// the three methods classifies a small synthetic project, which is then reopened as an old project would be (no
/// method setting, only the stored rows), and must come back with the same method and the stored labels, read from
/// the project rather than computed again.
/// </summary>
public class MethodSelectorTests
{
    [Theory]
    [InlineData("Standard")]
    [InlineData("Quantitative")]
    [InlineData("Profile")]
    public async Task AProjectReopensWithItsStoredMethodAndItsStoredLabels(string method)
    {
        var data = TestProjects.ClassData(classes: 3, cellsPerClass: 8, genes: 120, seed: 31);
        var labels = data.BiologicalConditionPerFile.ToDictionary(kv => kv.Key, kv => kv.Value);
        var reference = TranscriptomicDatabase.FromParsed(new ReferenceDataService().BuildProteomicReference(data, labels));
        string path = await TestProjects.CreateWithReferenceAsync(reference);
        await TestProjects.AddRunsAsync(path, data.RawFileNames, method);

        Dictionary<string, string> classified = await Task.Run(async () =>
        {
            var manager = new CellTypeClassificationManager();
            await manager.LoadDatabaseAsync(path);
            var predictions = await manager.GetOrComputePredictionsAsync(data, path, importId: 1, forceRecompute: true);
            Assert.Equal(method, manager.ClassificationMethod);
            return predictions.ToDictionary(kv => kv.Key, kv => kv.Value.TopCellType);
        });
        Assert.Equal(data.RawFileNames.Count, classified.Count);
        Assert.All(classified.Values, Assert.NotNull);

        // An old project: no method setting. One stored label is changed by hand, so a recomputation would show.
        const string run = "C0_cell00";
        string changed = classified[run] == "C1" ? "C2" : "C1";
        await ExecuteAsync(path, "DELETE FROM project_settings WHERE setting_key = 'classification_method'");
        await ExecuteAsync(path, $@"UPDATE raw_file_cell_type_classifications SET predicted_cell_type = '{changed}'
            WHERE raw_file_id = (SELECT raw_file_id FROM raw_files WHERE raw_file_name = '{run}')");

        var (reopenedMethod, reopened) = await Task.Run(async () =>
        {
            var manager = new CellTypeClassificationManager();
            await manager.LoadDatabaseAsync(path);
            var predictions = await manager.GetOrComputePredictionsAsync(data, path, importId: 1);
            return (manager.ClassificationMethod, predictions.ToDictionary(kv => kv.Key, kv => kv.Value.TopCellType));
        });

        Assert.Equal(method, reopenedMethod);
        Assert.Equal(changed, reopened[run]);
        foreach (var (name, label) in classified.Where(kv => kv.Key != run))
            Assert.Equal(label, reopened[name]);
        SqliteConnection.ClearAllPools();
        Assert.Equal(method, await new CellTypeClassificationService(path).GetStoredScorerMethodAsync());
    }

    /// <summary>
    /// The diagnostics export of a Profile classification says which method made each row (so the Confidence column
    /// reads as the decision margin), leaves the Standard scorer's columns blank (specificity, p-value, coverage) and the
    /// prior adjustment blank (the method applies no prior), lists no marker-set columns, and carries the correlation.
    /// </summary>
    [Fact]
    public async Task TheDiagnosticsOfAProfileClassificationLeaveTheStandardColumnsBlank()
    {
        var data = TestProjects.ClassData(classes: 3, cellsPerClass: 6, genes: 100, seed: 37);
        var labels = data.BiologicalConditionPerFile.ToDictionary(kv => kv.Key, kv => kv.Value);
        var reference = TranscriptomicDatabase.FromParsed(new ReferenceDataService().BuildProteomicReference(data, labels));
        string path = await TestProjects.CreateWithReferenceAsync(reference);
        await TestProjects.AddRunsAsync(path, data.RawFileNames, "Profile");
        string export = Path.Combine(Path.GetDirectoryName(path)!, "diagnostics.tsv");

        await Task.Run(async () =>
        {
            var manager = new CellTypeClassificationManager();
            await manager.LoadDatabaseAsync(path);
            var predictions = await manager.GetOrComputePredictionsAsync(data, path, importId: 1, forceRecompute: true);
            Assert.All(predictions.Values, p => Assert.Equal("Profile", p.ScorerMethod));
            await manager.ExportClassificationDiagnosticsAsync(export, predictions, data);
        });

        var lines = File.ReadAllLines(export);
        var header = lines[0].Split('\t');
        Assert.DoesNotContain(header, h => h.StartsWith("Marker_", StringComparison.Ordinal));
        int specificity = Array.IndexOf(header, "SpecificityScore"), p = Array.IndexOf(header, "HypergeometricPValue"),
            coverage = Array.IndexOf(header, "MarkerCoverage"), spearman = Array.IndexOf(header, "SpearmanCorr"),
            method = Array.IndexOf(header, "Method"), prior = Array.IndexOf(header, "PriorAdjustment");
        Assert.Equal(Array.IndexOf(header, "Confidence") + 1, method);
        Assert.Equal(data.RawFileNames.Count + 1, lines.Length);
        foreach (var row in lines.Skip(1).Select(l => l.Split('\t')))
        {
            Assert.Equal("", row[specificity]);
            Assert.Equal("", row[p]);
            Assert.Equal("", row[coverage]);
            Assert.Equal("", row[prior]);
            Assert.Equal("Profile", row[method]);
            Assert.NotEqual("", row[spearman]);
        }
    }

    /// <summary>The reference browser keeps the project's method, Profile included, for its selector; no window is shown.</summary>
    [Theory]
    [InlineData("profile", "Profile")]
    [InlineData("Quantitative", "Quantitative")]
    [InlineData("standard", "Standard")]
    [InlineData(null, "Quantitative")]
    public void TheReferenceBrowserHoldsTheProjectsMethod(string? stored, string expected)
    {
        string selected = Sta.Run(() =>
        {
            var browser = new OmicBrowserControl();
            browser.SetSelectedClassificationMethod(stored!);
            return browser.SelectedClassificationMethod;
        });
        Assert.Equal(expected, selected);
    }

    private static async Task ExecuteAsync(string path, string sql)
    {
        using (var connection = new SqliteConnection($"Data Source={path}"))
        {
            await connection.OpenAsync();
            using var command = connection.CreateCommand();
            command.CommandText = sql;
            await command.ExecuteNonQueryAsync();
        }
        SqliteConnection.ClearAllPools();
    }
}
