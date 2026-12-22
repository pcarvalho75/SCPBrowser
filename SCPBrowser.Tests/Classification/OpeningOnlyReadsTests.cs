using System.Globalization;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Data.Sqlite;
using SCPBrowser.Controls;
using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.Load;
using SCPBrowser.Tests.State;
using Xunit.Abstractions;

namespace SCPBrowser.Tests.Classification;

/// <summary>
/// Opening a project, reloading its data, filtering it or changing the view only reads: every stored value (calls, clusters,
/// exclusions, marker classes, contaminants, quantities, settings) is afterwards what it was, whatever the calls were made
/// from and however many runs they cover. Driven in a hidden window; messages are recorded, none shown.
/// </summary>
[Collection(TimingLogCollection.Name)] // serial with the other tests that create the main window
public sealed class OpeningOnlyReadsTests(ITestOutputHelper output) : IDisposable
{
    private readonly string _folder = TestData.NewScratchFolder("openreads");

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static MainWindow Window() => ProjectWindow.Create();

    private static async Task WithWindowAsync(string project, Func<MainWindow, Task> use)
    {
        await Sta.RunAsync(async () =>
        {
            MainWindow window = Window();
            try
            {
                await LoadProject.OpenAsync(window, project);
                await Explorer(window).WhenChartIdleAsync();
                await use(window);
            }
            finally { window.Close(); }
        });
        SqlitePools.Release(project);
    }

    private static PeptideTicControl Explorer(MainWindow window) => ProjectWindow.Field<PeptideTicControl>(window, "PeptideTicTab");

    private static Task Do(MainWindow window, string verb, string? mode = null) =>
        ProjectWindow.RunActionAsync(window, new ScriptAction { Do = verb, Mode = mode });

    private static void Execute(string project, string sql)
    {
        using var connection = new SqliteConnection($"Data Source={project};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    [Fact]
    public async Task AnImportOnlyFillsTheMissingCallsOfItsOwnRuns()
    {
        var (project, data) = await MissingImportLabelTests.ClassifiedProjectAsync(ClassifierMethods.Profile);
        string older = data.RawFileNames[0], newer = data.RawFileNames[^1];
        Execute(project, $"DELETE FROM raw_file_cell_type_classifications WHERE raw_file_id IN " +
            $"(SELECT raw_file_id FROM raw_files WHERE raw_file_name IN ('{older}', '{newer}'))");
        var before = MissingImportLabelTests.StoredRows(project);
        var manager = new CellTypeClassificationManager();
        await manager.LoadDatabaseAsync(project);

        var calls = await manager.GetOrComputePredictionsAsync(data, project, importId: 1, appendRuns: new HashSet<string> { newer });
        var after = MissingImportLabelTests.StoredRows(project);
        Assert.DoesNotContain(older, calls.Keys);
        Assert.Contains(newer, calls.Keys);
        Assert.DoesNotContain(older, after.Keys);
        Assert.Contains(newer, after.Keys);
        Assert.All(before, row => Assert.Equal(row.Value, after[row.Key]));
        SqlitePools.Release(project);
    }

    [Fact]
    public async Task AnImportClassifiesItsRunsWhenNoEarlierRunIsLoaded()
    {
        var (project, data) = await MissingImportLabelTests.ClassifiedProjectAsync(ClassifierMethods.Profile);
        string newer = data.RawFileNames[^1];
        Execute(project, "DELETE FROM raw_file_cell_type_classifications WHERE raw_file_id IN " +
            $"(SELECT raw_file_id FROM raw_files WHERE raw_file_name = '{newer}')");
        var before = MissingImportLabelTests.StoredRows(project);
        var imported = new DataFilterService().SubsetRuns(data, [newer]);
        var manager = new CellTypeClassificationManager();
        await manager.LoadDatabaseAsync(project);

        var calls = await manager.GetOrComputePredictionsAsync(imported, project, importId: 1,
            loadedRuns: imported.RawFileNames, appendRuns: new HashSet<string> { newer });
        var after = MissingImportLabelTests.StoredRows(project);
        Assert.Contains(newer, calls.Keys);
        Assert.Equal(before.Count + 1, after.Count);
        Assert.All(before, row => Assert.Equal(row.Value, after[row.Key]));
        SqlitePools.Release(project);
    }

    [Fact]
    public async Task OpeningProfileCallsIgnoresUnusedPriorsAndCannotReplaceACall()
    {
        var (project, data) = await MissingImportLabelTests.ClassifiedProjectAsync(ClassifierMethods.Profile);
        var manager = new CellTypeClassificationManager();
        await manager.LoadDatabaseAsync(project);
        await manager.GetOrComputePredictionsAsync(data, project, importId: 1, forceRecompute: true, priorWeights: new() { ["A"] = 0.5 });
        var before = Everything(project).Lines;

        var calls = await manager.GetOrComputePredictionsAsync(data, project, importId: 1,
            forceRecompute: true, priorWeights: new() { ["A"] = 0.7 }, storedOnly: true);
        Assert.NotEmpty(calls);
        Assert.All(calls.Values, call => Assert.Null(call.MadeOtherwise));
        Assert.True(before.SequenceEqual(Everything(project).Lines), "An opening request replaced a stored classification.");

        data.ProteinQuantMatrix["P0003"][data.RawFileNames[5]] *= 1.5;
        var changed = await manager.GetOrComputePredictionsAsync(data, project, importId: 1, storedOnly: true);
        Assert.Equal("from other protein values, or another reference, than the project has now",
            Assert.Single(changed.Values.Where(call => call.MadeOtherwise != null)).MadeOtherwise);
        SqlitePools.Release(project);
    }

    [Fact]
    public async Task RestoringACallSetRequiresAnExistingSetAndCommitsItsMethodWithItsCalls()
    {
        string project = await LoadProject.CreateTwoPlateProjectAsync(_folder);
        var classifications = new CellTypeClassificationService(project);
        var calls = await classifications.LoadCellTypeClassificationsAsync();
        Assert.NotEmpty(calls);
        await classifications.ReplaceCellTypeClassificationsAsync(calls, ClassifierMethods.Standard, null);
        await classifications.ReplaceCellTypeClassificationsAsync(calls, ClassifierMethods.QScore, null);
        var history = new EarlierCallsService(project);
        long standard = (await history.ListAsync()).Single(set => set.Method == ClassifierMethods.Standard).Id;

        // Model a failure to save the restored method after selecting a set. Neither the live rows nor history can move.
        Execute(project, """
            CREATE TRIGGER fail_restored_method BEFORE INSERT ON project_settings
            WHEN NEW.setting_key = 'classification_method' AND NEW.setting_value = 'Standard'
            BEGIN SELECT RAISE(ABORT, 'test setting failure'); END;
            """);
        var before = Everything(project).Lines;
        await Assert.ThrowsAsync<SqliteException>(() => history.RestoreAsync(standard));
        Assert.True(before.SequenceEqual(Everything(project).Lines), "The failed method write changed the live or earlier calls.");
        await Assert.ThrowsAsync<InvalidOperationException>(() => history.RestoreAsync(long.MaxValue));
        Assert.True(before.SequenceEqual(Everything(project).Lines), "A stale set ID changed the live or earlier calls.");
        SqlitePools.Release(project);
    }

    /// <summary>
    /// Every row of every table, as "table column=value ..." lines. With <paramref name="earlier"/>, only the columns that
    /// state had: an open may add columns to an older file, never change a value.
    /// </summary>
    private static (Dictionary<string, List<string>> Columns, List<string> Lines) Everything(string project, Dictionary<string, List<string>>? earlier = null)
    {
        var columns = new Dictionary<string, List<string>>();
        var lines = new List<string>();
        using var connection = new SqliteConnection($"Data Source={project};Mode=ReadOnly;Pooling=False");
        connection.Open();
        List<string> Column(string sql, int index)
        {
            using var command = connection.CreateCommand();
            command.CommandText = sql;
            using var reader = command.ExecuteReader();
            var values = new List<string>();
            while (reader.Read()) values.Add(reader.GetString(index));
            return values;
        }
        foreach (string table in Column("SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%' ORDER BY name", 0))
        {
            columns[table] = earlier?.GetValueOrDefault(table) ?? Column($"PRAGMA table_info(\"{table}\")", 1);
            using var rows = connection.CreateCommand();
            rows.CommandText = $"SELECT {string.Join(", ", columns[table].Select(c => $"\"{c}\""))} FROM \"{table}\"";
            using var reader = rows.ExecuteReader();
            while (reader.Read())
                lines.Add(table + string.Concat(columns[table].Select((name, i) =>
                    reader.IsDBNull(i) ? "" : $" {name}={Convert.ToString(reader.GetValue(i), CultureInfo.InvariantCulture)}")));
        }
        return (columns, lines);
    }

    /// <summary>
    /// The project as a program of last August left it: Standard calls that say nothing of their input, none for the last six
    /// runs, no table of class scores; k-means clusters, an excluded run and marked contaminants.
    /// </summary>
    private async Task<string> AugustProjectAsync()
    {
        string project = await LoadProject.CreateTwoPlateProjectAsync(_folder, contaminatedRuns: true);
        await WithWindowAsync(project, async window =>
        {
            await Do(window, "setView", "PCA");
            await Do(window, "setColour", "KMeans");
        });
        await new ProjectDatabaseService(project).SetSettingAsync("classification_method", "Standard");
        Execute(project, @"
            DELETE FROM raw_file_cell_type_classifications WHERE raw_file_id IN (SELECT raw_file_id FROM raw_files ORDER BY raw_file_id DESC LIMIT 6);
            UPDATE raw_file_cell_type_classifications SET scorer_method = 'Standard', confidence = 0.25, classified_at = '2026-08-01T10:00:00Z';
            ALTER TABLE raw_file_cell_type_classifications DROP COLUMN input_fingerprint;
            ALTER TABLE raw_file_cell_type_classifications DROP COLUMN parameters;
            DROP TABLE raw_file_cell_type_scores; DROP TABLE raw_file_marker_terms;
            INSERT OR REPLACE INTO excluded_runs (raw_file_id, excluded_at, exclusion_reason) SELECT raw_file_id, '2026-08-01', 'by hand' FROM raw_files WHERE raw_file_name = 'run03'");
        SqlitePools.Release(project);
        return project;
    }

    [Fact]
    public async Task AnOpenAReloadAFilterAndAViewLeaveEveryStoredValueAsItWas()
    {
        string project = await AugustProjectAsync();
        var (columns, before) = Everything(project);
        string header = "";
        int shown = 0;

        await WithWindowAsync(project, async window =>
        {
            await window.ReloadProjectDataAsync();
            await Do(window, "setColour", "CellType");
            await LoadProject.SetPlateTickedAsync(window, LoadProject.SecondPlate, false);
            await LoadProject.SetPlateTickedAsync(window, LoadProject.SecondPlate, true);
            await Explorer(window).WhenChartIdleAsync();
            shown = ProjectWindow.Field<ProjectSession>(window, "_session").Predictions?.Count ?? 0;
            header = ((TextBlock)Explorer(window).FindName("PlotGroupBoxHeader")).Text;
            var button = (Button)Explorer(window).FindName("ReclassifyAllButton");
            Assert.Equal(Visibility.Visible, button.Visibility);
            await Renders.SaveAsync(Explorer(window), "stored-calls", 1400, 900);
        });

        Assert.Equal(LoadProject.Runs - 6, shown);
        // The Explorer leaves the excluded run out.
        Assert.Contains("17 cell type calls were made with an earlier calculation of the Standard method, before the program kept identifications to 1% FDR, read precursor quantities and left the project's " +
                        "1 contaminant protein group out; Reclassify All Cells updates them  |  6 cells are not classified; Reclassify All Cells classifies them", header);
        var after = Everything(project, columns).Lines;
        // The colouring chosen above is saved (with the view), and settings a project does not have yet are added.
        static bool Kept(string line) => !line.StartsWith("project_settings setting_key=ColorMode ", StringComparison.Ordinal)
                                         && !line.StartsWith("project_settings setting_key=ViewMode ", StringComparison.Ordinal);
        foreach (string line in before.Except(after)) output.WriteLine("- " + line[..Math.Min(300, line.Length)]);
        foreach (string line in after.Except(before)) output.WriteLine("+ " + line[..Math.Min(300, line.Length)]);
        Assert.Empty(before.Where(Kept).Except(after));
        Assert.Empty(after.Where(Kept).Except(before).Where(line => !line.StartsWith("project_settings ", StringComparison.Ordinal)));
    }

    /// <summary>
    /// Reclassify All Cells tells the user what it replaces, keeps the earlier calls whole, and Earlier Cell Type Calls brings
    /// them back as they were; a second pass that changes nothing keeps nothing.
    /// </summary>
    [Fact]
    public async Task ReclassifyKeepsTheEarlierCallsAndTheyCanBeBroughtBack()
    {
        string project = await AugustProjectAsync();
        var stored = MissingImportLabelTests.StoredRows(project);
        var kept = new List<EarlierCallSet>();
        var messages = new List<string>();
        Dictionary<string, string> replaced = new(), broughtBack = new();
        int shown = 0, sets = 0;
        string comparison = Path.Combine(_folder, "comparison.tsv");

        await WithWindowAsync(project, async window =>
        {
            Task Reclassify() => (Task)typeof(MainWindow).GetMethod("ReclassifyFromBrowserAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(window, [new ReclassifyRequestedEventArgs { ApplyKeyMarkers = true }])!;
            var service = new EarlierCallsService(project);
            using (var recorded = TestMessages.Start())
            {
                await Reclassify();
                messages.AddRange(recorded.Select(m => m.Text));
            }
            replaced = MissingImportLabelTests.StoredRows(project);
            await Reclassify();
            kept = await service.ListAsync();
            await service.ExportComparisonAsync(kept[0].Id, comparison);

            var dialog = new EarlierCallsDialog(service);   // never shown
            await dialog.LoadAsync();
            await Renders.SaveAsync((FrameworkElement)dialog.Content, "earlier-calls", 820, 420);
            dialog.Close();

            await service.RestoreAsync(kept[0].Id);
            broughtBack = MissingImportLabelTests.StoredRows(project);
            sets = (await service.ListAsync()).Count;
            await (Task)typeof(MainWindow).GetMethod("ShowRestoredCallsAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(window, [ProjectWindow.Field<ProjectSession>(window, "_session")])!;
            shown = ProjectWindow.Field<ProjectSession>(window, "_session").Predictions!.Count;
        });

        Assert.Contains("The project holds 18 cell type calls. 18 cell type calls were made with an earlier calculation of the Standard method, before the program", messages[0]);
        Assert.Contains("The present calls are kept in the project", messages[0]);
        Assert.Contains("earlier calls are kept", messages[^1]);
        Assert.Equal(LoadProject.Runs, replaced.Count);
        var set = Assert.Single(kept);
        Assert.Equal((18, "Standard", new DateTime(2026, 8, 1, 10, 0, 0, DateTimeKind.Utc)), (set.Calls, set.Method, set.ClassifiedAt));
        Assert.Equal(19, File.ReadAllLines(comparison).Length);
        Assert.Equal(stored, broughtBack);                       // every value and time as they were
        Assert.Equal((18, 1), (shown, sets));                    // shown again, and the replaced ones kept in their place
    }
}
