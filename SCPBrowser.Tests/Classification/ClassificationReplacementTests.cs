using Microsoft.Data.Sqlite;
using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Classification;

/// <summary>
/// A classification replaces the stored labels in one transaction, on the profile path and on the marker path: when
/// saving fails after the old labels were deleted and before the last new one was written, the previous labels are
/// all still stored, as they were.
/// </summary>
public sealed class ClassificationReplacementTests
{
    private const string Injected = "injected failure";

    /// <summary>
    /// Makes the project fail the insert of the call of its run with the highest id, the way a full disk or a bad value
    /// would fail a write part way through the save.
    /// </summary>
    private static void FailTheLastRunsInsert(string path)
    {
        using var connection = new SqliteConnection($"Data Source={path};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = $@"
            CREATE TRIGGER injected_failure BEFORE INSERT ON raw_file_cell_type_classifications
            WHEN NEW.raw_file_id = (SELECT MAX(raw_file_id) FROM raw_files)
            BEGIN SELECT RAISE(ABORT, '{Injected}'); END;";
        command.ExecuteNonQuery();
    }

    [Fact]
    public async Task AProfilePathSaveThatFailsPartWayLeavesThePreviousLabels()
    {
        var (path, all) = await MissingImportLabelTests.ClassifiedProjectAsync("Standard");
        var before = MissingImportLabelTests.StoredRows(path);
        Assert.Equal(all.RawFileNames.Count, before.Count);
        FailTheLastRunsInsert(path);

        var manager = new CellTypeClassificationManager();
        await manager.LoadDatabaseAsync(path);
        var failure = await Record.ExceptionAsync(() => manager.GetOrComputePredictionsAsync(all, path, importId: 1, forceRecompute: true));
        SqlitePools.Release(path);

        Assert.NotNull(failure);
        Assert.Contains(Injected, failure!.ToString());
        Assert.Equal(before, MissingImportLabelTests.StoredRows(path));
    }

    [Fact]
    public async Task AMarkerPathSaveThatFailsPartWayLeavesThePreviousLabels()
    {
        string path = await MarkerProjectAsync();
        var markers = new MarkerClassificationService(path);
        int scored = (await markers.ClassifyAndStoreAsync()).Values.Sum();
        var before = MissingImportLabelTests.StoredRows(path);
        Assert.Equal(Runs, scored);
        Assert.Equal(Runs, before.Count);
        FailTheLastRunsInsert(path);

        var failure = await Record.ExceptionAsync(() => markers.ClassifyAndStoreAsync());
        SqlitePools.Release(path);

        Assert.NotNull(failure);
        Assert.Contains(Injected, failure!.ToString());
        Assert.Equal(before, MissingImportLabelTests.StoredRows(path));
    }

    [Fact]
    public async Task RetainingALegacyRunNameKeepsTheCallsOfBothRegisteredIds()
    {
        var (path, all) = await MissingImportLabelTests.ClassifiedProjectAsync("Standard");
        string keptRun = all.RawFileNames[^1];
        using (var connection = new SqliteConnection($"Data Source={path};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = @"
                DROP INDEX IF EXISTS idx_raw_files_name_unique;
                INSERT INTO raw_files (import_id, plate_id, raw_file_name)
                    SELECT import_id, plate_id, raw_file_name FROM raw_files WHERE raw_file_name = @run;
                INSERT INTO raw_file_cell_type_classifications
                    (raw_file_id, predicted_cell_type, composite_score, spearman_correlation,
                     specificity_score, hypergeometric_pvalue, confidence, scorer_method)
                    VALUES (last_insert_rowid(), 'Legacy', 0, 0, 0, 1, 0.5, 'Standard');";
            command.Parameters.AddWithValue("@run", keptRun);
            command.ExecuteNonQuery();
        }

        var before = CallsForRun(path, keptRun);
        Assert.Equal(2, before.Count);
        var classifications = new CellTypeClassificationService(path);
        var replacement = await classifications.LoadCellTypeClassificationsAsync();
        Assert.True(replacement.Remove(keptRun));
        await classifications.ReplaceCellTypeClassificationsAsync(replacement, "Standard", null, [keptRun]);
        SqlitePools.Release(path);

        Assert.Equal(before, CallsForRun(path, keptRun));
    }

    /// <summary>
    /// Registers a second id for <paramref name="run"/>, as an older project could hold, with a call of its own made by
    /// <paramref name="method"/>.
    /// </summary>
    private static void AddLegacyDuplicate(string path, string run, string method)
    {
        using var connection = new SqliteConnection($"Data Source={path};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = @"
            DROP INDEX IF EXISTS idx_raw_files_name_unique;
            INSERT INTO raw_files (import_id, plate_id, raw_file_name)
                SELECT import_id, plate_id, raw_file_name FROM raw_files WHERE raw_file_name = @run;
            INSERT INTO raw_file_cell_type_classifications
                (raw_file_id, predicted_cell_type, composite_score, spearman_correlation,
                 specificity_score, hypergeometric_pvalue, confidence, scorer_method)
                VALUES (last_insert_rowid(), 'Legacy', 0, 0, 0, 1, 0.5, @method);";
        command.Parameters.AddWithValue("@run", run);
        command.Parameters.AddWithValue("@method", method);
        command.ExecuteNonQuery();
    }

    [Fact]
    public async Task ReplacingALegacyRunNameWritesItsNewCallToBothRegisteredIds()
    {
        var (path, all) = await MissingImportLabelTests.ClassifiedProjectAsync("Standard");
        string run = all.RawFileNames[0];
        AddLegacyDuplicate(path, run, "Standard");
        var classifications = new CellTypeClassificationService(path);
        var replacement = await classifications.LoadCellTypeClassificationsAsync();
        replacement[run] = new CellTypePredictionResult { TopCellType = "New", Confidence = 0.9, ScorerMethod = "Standard" };

        await classifications.ReplaceCellTypeClassificationsAsync(replacement, "Standard", null);
        SqlitePools.Release(path);

        var calls = CallsForRun(path, run);
        Assert.Equal(2, calls.Count);
        Assert.All(calls, call => Assert.Equal("New", call.Call));
    }

    [Fact]
    public async Task AKeptLegacyRunNameWithACallOfAnotherMethodIsRefused()
    {
        var (path, all) = await MissingImportLabelTests.ClassifiedProjectAsync("Standard");
        string run = all.RawFileNames[^1];
        AddLegacyDuplicate(path, run, "Quantitative");

        var methods = await new CellTypeClassificationService(path).GetStoredRunMethodsAsync();
        SqlitePools.Release(path);

        Assert.Equal(2, methods.Count(kv => kv.Key == run));
        var loaded = new HashSet<string>(all.RawFileNames.Where(r => r != run), StringComparer.Ordinal);
        var refusal = Assert.Throws<InvalidOperationException>(() =>
            CellTypeClassificationManager.KeptLabels(methods, "Standard", loaded, loaded));
        Assert.Equal(CellTypeClassificationManager.MissingImportMethodChange, refusal.Message);
    }

    private static List<(long Id, string Call)> CallsForRun(string path, string run)
    {
        var calls = new List<(long, string)>();
        using var connection = new SqliteConnection($"Data Source={path};Mode=ReadOnly;Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = @"SELECT c.raw_file_id, c.predicted_cell_type
                                FROM raw_file_cell_type_classifications c
                                JOIN raw_files r ON r.raw_file_id = c.raw_file_id
                                WHERE r.raw_file_name = @run ORDER BY c.raw_file_id";
        command.Parameters.AddWithValue("@run", run);
        using var reader = command.ExecuteReader();
        while (reader.Read())
            calls.Add((reader.GetInt64(0), reader.GetString(1)));
        return calls;
    }

    private const int Runs = 12, Genes = 20;

    /// <summary>
    /// A project of <see cref="Runs"/> runs with per-run protein intensities and gene names, and two marker classes:
    /// "Alpha" on genes 0 to 3, high in the even runs, and "Beta" on genes 4 to 7, high in the odd runs.
    /// </summary>
    internal static async Task<string> MarkerProjectAsync()
    {
        string path = Path.Combine(TestData.NewScratchFolder("markerreplace"), "project.db");
        await new ProjectDatabaseService(path).CreateProjectAsync("marker test", "");
        var runs = Enumerable.Range(0, Runs).Select(r => $"run{r:D2}").ToList();
        await TestProjects.AddRunsAsync(path, runs, MarkerClassificationService.MarkerScorerMethod);
        using (var connection = new SqliteConnection($"Data Source={path};Pooling=False"))
        {
            connection.Open();
            using var tx = connection.BeginTransaction();
            using (var annotation = connection.CreateCommand())
            {
                annotation.Transaction = tx;
                annotation.CommandText = "INSERT INTO protein_annotations (accession, gene_name) VALUES (@accession, @gene)";
                var accession = annotation.Parameters.Add("@accession", SqliteType.Text);
                var gene = annotation.Parameters.Add("@gene", SqliteType.Text);
                for (int g = 0; g < Genes; g++)
                {
                    accession.Value = $"P{g:D4}";
                    gene.Value = TestProjects.Gene(g);
                    annotation.ExecuteNonQuery();
                }
            }
            using (var quant = connection.CreateCommand())
            {
                quant.Transaction = tx;
                quant.CommandText = @"INSERT INTO protein_quant_summary (protein_id, raw_file_id, median_intensity)
                                      SELECT @protein, raw_file_id, @level FROM raw_files WHERE raw_file_name = @run";
                var protein = quant.Parameters.Add("@protein", SqliteType.Text);
                var level = quant.Parameters.Add("@level", SqliteType.Real);
                var run = quant.Parameters.Add("@run", SqliteType.Text);
                for (int r = 0; r < Runs; r++)
                    for (int g = 0; g < Genes; g++)
                    {
                        bool high = r % 2 == 0 ? g < 4 : g is >= 4 and < 8;
                        protein.Value = $"P{g:D4}";
                        level.Value = (high ? 100000.0 : 1000.0) + 10 * g + r;
                        run.Value = runs[r];
                        quant.ExecuteNonQuery();
                    }
            }
            tx.Commit();
        }
        var markers = new MarkerClassificationService(path);
        await markers.SaveClassAsync(new MarkerClass { Name = "Alpha", Genes = Enumerable.Range(0, 4).Select(TestProjects.Gene).ToList() });
        await markers.SaveClassAsync(new MarkerClass { Name = "Beta", Genes = Enumerable.Range(4, 4).Select(TestProjects.Gene).ToList() });
        SqlitePools.Release(path);
        return path;
    }
}
