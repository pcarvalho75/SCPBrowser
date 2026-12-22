using System.Reflection;
using Microsoft.Data.Sqlite;
using SCPBrowser.Controls;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.State;

namespace SCPBrowser.Tests.Load;

/// <summary>
/// A test on the projects the last release wrote (a QScore project and a marker project, written by that release's own
/// code into <see cref="Folder"/> of the data folder). It is skipped, with the reason, when the data folder or those
/// projects are absent: they are delivered apart from the code, and a run without them must not fail.
/// </summary>
public sealed class ReleaseProjectsFactAttribute : FactAttribute
{
    public const string Folder = "release-1.0.0.22-projects";

    public ReleaseProjectsFactAttribute()
    {
        if (TestData.SkipReason is string reason)
            Skip = reason;
        else if (!File.Exists(TestData.PathOf(Folder, "profile", "project.db")) || !File.Exists(TestData.PathOf(Folder, "markers", "project.db")))
            Skip = $"Skipped: the projects written by the last release are not in the data folder ({Folder}).";
    }
}

/// <summary>
/// A new project classifies with the Profile method; a stored project keeps the method it has, and one that holds
/// classifications but no method setting keeps QScore, the method that made them. The selector, the stored rows and
/// the state dump agree on the method.
/// </summary>
[Collection(TimingLogCollection.Name)] // serial with the other tests that open the main window
public sealed class ClassificationMethodDefaultTests : IDisposable
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private readonly string _folder = TestData.NewScratchFolder("methoddefault");

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private sealed class NoProgress : IProgressReporter
    {
        public void ReportMessage(string message) { }
        public void ReportProgress(string progressDetail) { }
    }

    private static void Execute(string project, string sql)
    {
        using var connection = new SqliteConnection($"Data Source={project};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static string? Setting(string project)
    {
        using var connection = new SqliteConnection($"Data Source={project};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT setting_value FROM project_settings WHERE setting_key = 'classification_method'";
        return command.ExecuteScalar() as string;
    }

    /// <summary>The stored labels by run: label, scorer method and composite score.</summary>
    private static Dictionary<string, (string Label, string? Method, double Score)> Stored(string project)
    {
        var rows = new Dictionary<string, (string, string?, double)>(StringComparer.Ordinal);
        using var connection = new SqliteConnection($"Data Source={project};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = @"SELECT rf.raw_file_name, c.predicted_cell_type, c.scorer_method, c.composite_score
                                FROM raw_file_cell_type_classifications c JOIN raw_files rf ON rf.raw_file_id = c.raw_file_id";
        using var reader = command.ExecuteReader();
        while (reader.Read())
            rows[reader.GetString(0)] = (reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2), reader.IsDBNull(3) ? double.NaN : reader.GetDouble(3));
        return rows;
    }

    /// <summary>What the open window says about the method: the Explorer's fact, the browser's selector, the labels it holds.</summary>
    private sealed record Seen(string ExplorerMethod, string SelectorMethod, Dictionary<string, string> Labels);

    private static async Task<Seen> OpenAndLookAsync(string project)
    {
        Seen? seen = null;
        await Sta.RunAsync(async () =>
        {
            MainWindow window = ProjectWindow.Create();
            try
            {
                await LoadProject.OpenAsync(window, project);
                var explorer = ProjectWindow.Field<PeptideTicControl>(window, "PeptideTicTab");
                await explorer.WhenChartIdleAsync();
                var browser = ProjectWindow.Field<ProjectBrowser2>(window, "ProjectBrowserDialog");
                await browser.ShowWithDatabaseAsync(project);
                var selector = ProjectWindow.Field<OmicBrowserControl>(browser, "OmicBrowser");
                var session = ProjectWindow.Field<ProjectSession>(window, "_session");
                seen = new Seen(explorer.DescribeState().Facts["classificationMethod"], selector.SelectedClassificationMethod,
                    (session.Predictions ?? new()).ToDictionary(kv => kv.Key, kv => kv.Value.TopCellType));
            }
            finally
            {
                window.Close();
            }
        });
        SqlitePools.Release(project);
        return seen!;
    }

    [Fact]
    public async Task ANewProjectClassifiesWithProfile()
    {
        string project = await LoadProject.CreateTwoPlateProjectAsync(_folder);
        string? seeded = Setting(project);

        var seen = await OpenAndLookAsync(project);
        var stored = Stored(project);

        Assert.Equal("Profile", seeded);
        Assert.Equal("Profile", seen.SelectorMethod);
        Assert.Equal("Profile", seen.ExplorerMethod);
        Assert.Equal(LoadProject.Runs, stored.Count);
        Assert.All(stored.Values, r => Assert.Equal("Profile", r.Method));
        Assert.Equal("Profile", Setting(project));
    }

    [Fact]
    public async Task AProjectWithQScoreClassificationsAndNoMethodSettingKeepsQScoreAndItsLabels()
    {
        // Classified with QScore, then the setting removed: a project the last release wrote (it saved no setting).
        string project = await LoadProject.CreateTwoPlateProjectAsync(_folder);
        await new CellTypeClassificationService(project).DeleteAllCellTypeClassificationsAsync();
        await new ProjectDatabaseService(project).SetSettingAsync("classification_method", "Quantitative");
        await LoadProject.ClassifyAsImportedAsync(project);
        Execute(project, "DELETE FROM project_settings WHERE setting_key = 'classification_method'");
        var before = Stored(project);

        var seen = await OpenAndLookAsync(project);

        Assert.Equal(LoadProject.Runs, before.Count);
        Assert.All(before.Values, r => Assert.Equal("Quantitative", r.Method));
        Assert.Equal("Quantitative", seen.SelectorMethod);
        Assert.Equal("Quantitative", seen.ExplorerMethod);
        Assert.Equal(before, Stored(project));                                  // not classified again
        Assert.Equal(before.ToDictionary(kv => kv.Key, kv => kv.Value.Label), seen.Labels);
        Assert.Null(Setting(project));                                          // opening writes no method
    }

    [ReleaseProjectsFact]
    public async Task ProjectsWrittenByTheLastReleaseKeepTheirMethodAndLabels()
    {
        // Projects the last release wrote: one classified with QScore against a reference, one by marker classes.
        var methods = new Dictionary<string, string>();
        foreach (string name in new[] { "profile", "markers" })
        {
            string source = TestData.PathOf(ReleaseProjectsFactAttribute.Folder, name);
            string copy = Path.Combine(_folder, name);
            foreach (string file in Directory.GetFiles(source, "*", SearchOption.AllDirectories))
            {
                string target = Path.Combine(copy, Path.GetRelativePath(source, file));
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(file, target);
            }
            string project = Path.Combine(copy, "project.db");
            var before = Stored(project);

            var seen = await OpenAndLookAsync(project);

            Assert.Equal(before, Stored(project));
            Assert.Equal(before.ToDictionary(kv => kv.Key, kv => kv.Value.Label), seen.Labels);
            Assert.Null(Setting(project));
            methods[name] = $"{seen.ExplorerMethod}/{seen.SelectorMethod}/{await ProjectClassificationMethod.ResolveAsync(project)}";
            SqlitePools.Release(project);
        }

        // The QScore project keeps QScore. The marker project's labels are marker classes; no profile method made
        // them, so a profile classification it is given later uses the default.
        Assert.Equal("Quantitative/Quantitative/Quantitative", methods["profile"]);
        Assert.Equal("Marker/Profile/Profile", methods["markers"]);
    }

    [Fact]
    public async Task AProjectWithMarkerLabelsAndNoMethodSettingKeepsItsLabels()
    {
        // Marker labels stored and no method setting, as the last release left a marker-classified project.
        string project = await LoadProject.CreateTwoPlateProjectAsync(_folder, withReference: false);
        var labels = await LoadProject.StoreMarkerLabelsAsync(project);
        Execute(project, "DELETE FROM project_settings WHERE setting_key = 'classification_method'");
        var before = Stored(project);

        var seen = await OpenAndLookAsync(project);

        Assert.Equal(labels, before.ToDictionary(kv => kv.Key, kv => kv.Value.Label));
        Assert.Equal(before, Stored(project));
        Assert.Equal(labels, seen.Labels);
        Assert.Equal("Marker", seen.ExplorerMethod);
        // No profile method made these labels: a profile classification given later uses the default.
        Assert.Equal("Profile", seen.SelectorMethod);
        Assert.Null(Setting(project));
    }

    [Fact]
    public async Task AStoredProjectWithNeitherClassificationsNorAMethodResolvesToProfile()
    {
        string project = await LoadProject.CreateTwoPlateProjectAsync(_folder, withReference: false);
        Execute(project, "DELETE FROM project_settings WHERE setting_key = 'classification_method'");

        string resolved = await ProjectClassificationMethod.ResolveAsync(project);
        var seen = await OpenAndLookAsync(project);

        Assert.Equal("Profile", resolved);
        Assert.Equal("Profile", seen.SelectorMethod);
        Assert.Equal("", seen.ExplorerMethod);
        Assert.Empty(Stored(project));
    }

    [Fact]
    public async Task EveryReaderResolvesTheMethodOneWay()
    {
        string project = await LoadProject.CreateTwoPlateProjectAsync(_folder, withReference: false);
        await new ProjectDatabaseService(project).EnsureCellTypeClassificationsTableExistsAsync();
        Execute(project, "DELETE FROM project_settings WHERE setting_key = 'classification_method'");
        SqlitePools.Release(project);
        async Task<string> WithRows(string method)
        {
            Execute(project, "DELETE FROM raw_file_cell_type_classifications");
            if (method != "none")
                Execute(project, @"INSERT INTO raw_file_cell_type_classifications
                                   (raw_file_id, predicted_cell_type, composite_score, spearman_correlation, specificity_score, hypergeometric_pvalue, scorer_method)
                                   SELECT raw_file_id, 'A', 0.5, 0.5, 0.5, 0.5, '" + method + "' FROM raw_files");
            string resolved = await ProjectClassificationMethod.ResolveAsync(project);
            SqlitePools.Release(project);
            return resolved;
        }

        Assert.Equal("Profile", await WithRows("none"));          // no classifications
        Assert.Equal("Quantitative", await WithRows(""));         // rows that name no method
        Assert.Equal("Standard", await WithRows("Standard"));     // a stored project keeps its method
        Assert.Equal("Quantitative", await WithRows("Quantitative"));
        Assert.Equal("Profile", await WithRows("Marker"));        // marker assignments only
        await new ProjectDatabaseService(project).SetSettingAsync("classification_method", "Standard");
        Assert.Equal("Standard", await WithRows("Quantitative")); // the setting wins
    }

    [Fact]
    public async Task AReclassifyThatNamesNoMethodKeepsTheProjectsOwn()
    {
        // A new project, and a project with QScore classifications and no setting: each reclassified with no method named.
        string fresh = await LoadProject.CreateTwoPlateProjectAsync(Directory.CreateDirectory(Path.Combine(_folder, "new")).FullName);
        string legacy = await LoadProject.CreateTwoPlateProjectAsync(Directory.CreateDirectory(Path.Combine(_folder, "legacy")).FullName);
        await new CellTypeClassificationService(legacy).DeleteAllCellTypeClassificationsAsync();
        await new ProjectDatabaseService(legacy).SetSettingAsync("classification_method", "Quantitative");
        await LoadProject.ClassifyAsImportedAsync(legacy);
        Execute(legacy, "DELETE FROM project_settings WHERE setting_key = 'classification_method'");

        foreach (string project in new[] { fresh, legacy })
        {
            await Sta.RunAsync(async () =>
            {
                MainWindow window = ProjectWindow.Create();
                try
                {
                    await LoadProject.OpenAsync(window, project);
                    MethodInfo reclassify = typeof(MainWindow).GetMethod("ReclassifyAllRunsAsync", Private)!;
                    await (Task<Dictionary<string, CellTypePredictionResult>?>)reclassify.Invoke(window,
                        [null, null, null, null, new NoProgress()])!;
                }
                finally
                {
                    window.Close();
                }
            });
            SqlitePools.Release(project);
        }

        Assert.Equal("Profile", Setting(fresh));
        Assert.All(Stored(fresh).Values, r => Assert.Equal("Profile", r.Method));
        Assert.Equal("Quantitative", Setting(legacy));
        Assert.All(Stored(legacy).Values, r => Assert.Equal("Quantitative", r.Method));
    }
}
