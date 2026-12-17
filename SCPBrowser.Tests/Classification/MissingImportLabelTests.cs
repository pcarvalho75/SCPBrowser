using Microsoft.Data.Sqlite;
using SCPBrowser.Controls;
using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.Load;
using SCPBrowser.Tests.State;
using SCPBrowser.Tests.Views;

namespace SCPBrowser.Tests.Classification;

/// <summary>
/// A project whose import file is missing opens on the runs that were loaded. Classifying those runs never erases the
/// stored labels of the runs that were not loaded: those labels stay as stored, so they are there again when the file
/// is back. A stored label of a loaded run left out of the pass, and a label another method made, still go.
/// </summary>
public sealed class MissingImportLabelTests : IDisposable
{
    private const int Runs = 24, Genes = 60;
    private static readonly string[] LoadedHalf = Enumerable.Range(0, Runs / 2).Select(Run).ToArray();
    private static readonly string[] MissingHalf = Enumerable.Range(Runs / 2, Runs / 2).Select(Run).ToArray();

    private readonly string _folder = TestData.NewScratchFolder("missingimport");

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static string Run(int r) => $"run{r:D2}";

    /// <summary>The runs <paramref name="runs"/> of <paramref name="data"/> alone, as the open loads them when the other runs' import is missing.</summary>
    private static ProteomicsData Subset(ProteomicsData data, IReadOnlyCollection<string> runs)
    {
        var subset = new ProteomicsData();
        foreach (var run in data.RawFileNames.Where(runs.Contains))
        {
            subset.RawFileNames.Add(run);
            subset.BiologicalConditionPerFile[run] = data.BiologicalConditionPerFile[run];
        }
        foreach (var (protein, perRun) in data.ProteinQuantMatrix)
            subset.ProteinQuantMatrix[protein] = perRun.Where(kv => runs.Contains(kv.Key)).ToDictionary(kv => kv.Key, kv => kv.Value);
        foreach (var (protein, gene) in data.ProteinToGeneMap)
            subset.ProteinToGeneMap[protein] = gene;
        subset.TotalRawFiles = subset.RawFileNames.Count;
        return subset;
    }

    /// <summary>A project of <see cref="Runs"/> runs with a two-class reference and its method set, every run classified and stored.</summary>
    private static async Task<(string Path, ProteomicsData All)> ClassifiedProjectAsync(string method)
    {
        var features = Enumerable.Range(0, Genes).Select(TestProjects.Gene).ToList();
        string path = await TestProjects.CreateWithReferenceAsync(TestProjects.Reference(features));
        var all = TestProjects.GeneData(Runs, Genes);
        await TestProjects.AddRunsAsync(path, all.RawFileNames, method);
        var manager = new CellTypeClassificationManager();
        await manager.LoadDatabaseAsync(path);
        await manager.GetOrComputePredictionsAsync(all, path, importId: 1, forceRecompute: true);
        SqlitePools.Release(path);
        return (path, all);
    }

    /// <summary>Every stored label row, by run: label, method, composite score and the time it was classified.</summary>
    internal static Dictionary<string, string> StoredRows(string path)
    {
        var rows = new Dictionary<string, string>(StringComparer.Ordinal);
        using var connection = new SqliteConnection($"Data Source={path};Mode=ReadOnly;Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = @"SELECT rf.raw_file_name, c.predicted_cell_type, c.scorer_method, c.composite_score, c.classified_at
                                FROM raw_file_cell_type_classifications c JOIN raw_files rf ON rf.raw_file_id = c.raw_file_id";
        using var reader = command.ExecuteReader();
        while (reader.Read())
            rows[reader.GetString(0)] = string.Join("|", Enumerable.Range(1, 4)
                .Select(i => reader.IsDBNull(i) ? "" : Convert.ToString(reader.GetValue(i), System.Globalization.CultureInfo.InvariantCulture)));
        return rows;
    }

    private static void Execute(string path, string sql)
    {
        using var connection = new SqliteConnection($"Data Source={path};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    [Fact]
    public async Task TheStoredLabelsOfTheLoadedRunsAreServedAndThoseOfAnImportNotLoadedStay()
    {
        var (path, all) = await ClassifiedProjectAsync("Standard");
        var before = StoredRows(path);
        Assert.Equal(Runs, before.Count);

        // As at an open with the second import's file missing: only the first half is loaded.
        var manager = new CellTypeClassificationManager();
        await manager.LoadDatabaseAsync(path);
        var served = await manager.GetOrComputePredictionsAsync(Subset(all, LoadedHalf), path, importId: 1, loadedRuns: LoadedHalf);
        SqlitePools.Release(path);

        Assert.Equal(LoadedHalf.Order(), served.Keys.Order());
        Assert.Equal(before, StoredRows(path));   // nothing classified again, nothing erased
    }

    [Fact]
    public async Task APassOverTheLoadedRunsReplacesTheirLabelsAndKeepsThoseOfAnImportNotLoaded()
    {
        var (path, all) = await ClassifiedProjectAsync("Standard");
        // A mark on every stored label, to tell a replaced label from a kept one.
        Execute(path, "UPDATE raw_file_cell_type_classifications SET predicted_cell_type = 'Old'");
        var before = StoredRows(path);

        var manager = new CellTypeClassificationManager();
        await manager.LoadDatabaseAsync(path);
        var labels = await manager.GetOrComputePredictionsAsync(Subset(all, LoadedHalf), path, importId: 1,
            forceRecompute: true, loadedRuns: LoadedHalf);
        SqlitePools.Release(path);
        var after = StoredRows(path);

        Assert.Equal(Runs, after.Count);
        Assert.All(LoadedHalf, run => Assert.Equal(labels[run].TopCellType, after[run].Split('|')[0]));
        Assert.All(LoadedHalf, run => Assert.NotEqual("Old", after[run].Split('|')[0]));
        Assert.All(MissingHalf, run => Assert.Equal(before[run], after[run]));
    }

    [Fact]
    public async Task AnotherMethodsLabelsOfAnImportNotLoadedGoSoTheTableHoldsOneMethod()
    {
        var (path, all) = await ClassifiedProjectAsync("Standard");
        await new ProjectDatabaseService(path).SetSettingAsync("classification_method", "Quantitative");
        SqlitePools.Release(path);

        var manager = new CellTypeClassificationManager();
        await manager.LoadDatabaseAsync(path);
        await manager.GetOrComputePredictionsAsync(Subset(all, LoadedHalf), path, importId: 1, loadedRuns: LoadedHalf);
        SqlitePools.Release(path);
        var after = StoredRows(path);

        Assert.Equal(LoadedHalf.Order(), after.Keys.Order());
        Assert.All(after.Values, row => Assert.Equal("Quantitative", row.Split('|')[1]));
    }

    [Theory]
    [InlineData(true)]    // the second half was loaded and left out of the pass, as negative controls are
    [InlineData(false)]   // the caller says nothing of what was loaded: every stored run counts as loaded
    public async Task AStoredLabelOfALoadedRunLeftOutOfThePassIsNotServedAndGoes(bool namesTheLoadedRuns)
    {
        var (path, all) = await ClassifiedProjectAsync("Standard");

        var manager = new CellTypeClassificationManager();
        await manager.LoadDatabaseAsync(path);
        var labels = await manager.GetOrComputePredictionsAsync(Subset(all, LoadedHalf), path, importId: 1,
            loadedRuns: namesTheLoadedRuns ? all.RawFileNames : null);
        SqlitePools.Release(path);

        Assert.Equal(LoadedHalf.Order(), labels.Keys.Order());
        Assert.Equal(LoadedHalf.Order(), StoredRows(path).Keys.Order());
    }

    [Fact]
    public void TheRuleNamesWhatIsServedAndWhatIsKept()
    {
        var pass = new[] { "a", "b" };
        var loaded = new HashSet<string>(["a", "b", "c"], StringComparer.Ordinal);
        Assert.True(CellTypeClassificationManager.StoredLabelsCover(["a", "b", "x"], pass, loaded));   // x was not loaded
        Assert.False(CellTypeClassificationManager.StoredLabelsCover(["a", "b", "c"], pass, loaded));  // c was loaded
        Assert.False(CellTypeClassificationManager.StoredLabelsCover(["a"], pass, loaded));            // b has no label
        Assert.False(CellTypeClassificationManager.StoredLabelsCover(["a", "b", "x"], pass, null));
        Assert.True(CellTypeClassificationManager.StoredLabelsCover(["a", "b"], pass, null));

        var methods = new Dictionary<string, string> { ["a"] = "Profile", ["c"] = "Profile", ["x"] = " profile ", ["y"] = "Standard" };
        Assert.Equal(["x"], CellTypeClassificationManager.KeptLabels(methods, "Profile", pass, loaded));
    }

}

/// <summary>
/// Opening a project with a missing import, end to end: a project of two imports is opened and classified; the second
/// import's file is then removed and the project opened again. The labels of the second import's runs are still stored
/// as they were, and the runs that were loaded have their labels.
/// </summary>
[Collection(TimingLogCollection.Name)] // serial with the other tests that create the main window
public sealed class MissingImportOpenTests : IDisposable
{
    private const int Runs = 24, Genes = 60;
    private static readonly string[] LoadedHalf = Enumerable.Range(0, Runs / 2).Select(r => $"run{r:D2}").ToArray();
    private static readonly string[] MissingHalf = Enumerable.Range(Runs / 2, Runs / 2).Select(r => $"run{r:D2}").ToArray();

    private readonly string _folder = TestData.NewScratchFolder("missingimportopen");

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public async Task OpeningAProjectWithAMissingImportKeepsTheStoredLabelsOfItsRuns()
    {
        string project = await TwoImportProjectAsync(_folder);
        var first = await OpenAsync(project);
        var stored = MissingImportLabelTests.StoredRows(project);
        Assert.Equal(Runs, stored.Count);
        Assert.Equal(Runs, first.Count);

        File.Delete(Path.Combine(_folder, "imports", "second.parquet"));
        var second = await OpenAsync(project);
        var after = MissingImportLabelTests.StoredRows(project);

        Assert.All(MissingHalf, run => Assert.True(after.TryGetValue(run, out var row) && row == stored[run],
            $"{run}: stored {stored[run]}, now {(after.TryGetValue(run, out var now) ? now : "erased")}"));
        Assert.Equal(LoadedHalf.Order(), second.Keys.Order());
        Assert.All(LoadedHalf, run => Assert.Equal(stored[run].Split('|')[0], second[run]));
    }

    /// <summary>
    /// A project of <see cref="Runs"/> runs in two reports (the first half in first.parquet, the second in
    /// second.parquet), one plate, a two-class reference over the reports' genes and a protein cutoff of 0.
    /// </summary>
    private static async Task<string> TwoImportProjectAsync(string folder)
    {
        string project = Path.Combine(folder, "project.db");
        await new ProjectDatabaseService(project).CreateProjectAsync("missing import test", "");
        await new ProjectDatabaseService(project).SetSettingAsync("ProteinCutoff", "0");
        int plate = await new PlateService(project).CreatePlateAsync(new PlateInfo { PlateName = "Plate 1" });
        string imports = Path.Combine(folder, "imports");
        Directory.CreateDirectory(imports);

        foreach (var (file, runs) in new[] { ("first.parquet", LoadedHalf), ("second.parquet", MissingHalf) })
        {
            var rows = new List<ReportRow>();
            foreach (var run in runs)
            {
                int r = int.Parse(run[3..], System.Globalization.CultureInfo.InvariantCulture);
                for (int g = 0; g < Genes; g++)
                {
                    double lift = (g % 3) == r % 2 ? 3.0 : 1.0;   // class A (even runs) on every third gene, B on the next
                    rows.Add(new ReportRow(run, $"P{g:D4}", $"PEPTIDE{g:D4}K", 1000.0 * (Genes - g) * lift + 7 * r,
                        Genes: TestProjects.Gene(g)));
                }
            }
            await SyntheticReport.WriteAsync(Path.Combine(imports, file), rows);
            await SyntheticReport.StoreImportAsync(project, file, plate, runs.ToDictionary(run => run, _ => plate));
        }

        var reference = TestProjects.Reference(Enumerable.Range(0, Genes).Select(TestProjects.Gene).ToList());
        await new ReferenceDataService().WriteTranscriptomicDataAsync(project, new ParsedTranscriptomicData
        {
            CellTypeProfiles = reference.CellTypeProfiles.Values.ToList(),
            CellTypeMetadata = reference.CellTypeMetadata.Values.ToList(),
            ExpressionScale = reference.ExpressionScale,
            DetectionScale = reference.DetectionScale,
        });
        SqlitePools.Release(project);
        return project;
    }

    /// <summary>Opens the project in a hidden window and returns the labels the session holds once the open has classified.</summary>
    private static async Task<Dictionary<string, string>> OpenAsync(string project)
    {
        Dictionary<string, string> labels = new();
        await Sta.RunAsync(async () =>
        {
            MainWindow window = ProjectWindow.Create();
            try
            {
                // The missing file is reported, and recorded rather than shown.
                await ProjectWindow.OpenAsync(window, project);
                await ProjectWindow.Field<PeptideTicControl>(window, "PeptideTicTab").WhenChartIdleAsync();
                var session = ProjectWindow.Field<ProjectSession>(window, "_session");
                Assert.True(await LoadProject.UntilAsync(() => session.Predictions is { Count: > 0 }), "the open classified nothing");
                labels = session.Predictions!.ToDictionary(kv => kv.Key, kv => kv.Value.TopCellType);
            }
            finally
            {
                window.Close();
            }
        });
        SqlitePools.Release(project);
        return labels;
    }
}
