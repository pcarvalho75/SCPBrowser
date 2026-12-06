using Microsoft.Data.Sqlite;
using SCPBrowser.Controls;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.State;

namespace SCPBrowser.Tests.Load;

/// <summary>
/// Opening a project never classifies it again for how its stored rows spell their method: a blank method is QScore,
/// as the project's method is resolved, and a known name with other spacing or case is that method, so the stored
/// labels are served as they are. The class runs alone, so the process-wide timing log holds only its own lines.
/// </summary>
[Collection(RunsAloneCollection.Name)]
public sealed class StoredMethodRestoreTests : IDisposable
{
    private readonly string _folder = TestData.NewScratchFolder("storedmethod");

    public void Dispose()
    {
        PerfLog.Stop();
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static void Execute(string project, string sql)
    {
        using var connection = new SqliteConnection($"Data Source={project};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    /// <summary>Every stored label row, as written: run, label, method, composite score and the time it was classified.</summary>
    private static List<string> StoredRows(string project)
    {
        var rows = new List<string>();
        using var connection = new SqliteConnection($"Data Source={project};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = @"SELECT rf.raw_file_name, c.predicted_cell_type, c.scorer_method, c.composite_score, c.classified_at
                                FROM raw_file_cell_type_classifications c JOIN raw_files rf ON rf.raw_file_id = c.raw_file_id
                                ORDER BY rf.raw_file_name";
        using var reader = command.ExecuteReader();
        while (reader.Read())
            rows.Add(string.Join("|", Enumerable.Range(0, 5).Select(i => reader.IsDBNull(i) ? "" : Convert.ToString(reader.GetValue(i), System.Globalization.CultureInfo.InvariantCulture))));
        return rows;
    }

    /// <summary>Opens the project in a hidden window and returns the labels the session holds after the open.</summary>
    private static async Task<Dictionary<string, string>> OpenAsync(string project)
    {
        Dictionary<string, string> labels = new();
        await Sta.RunAsync(async () =>
        {
            MainWindow window = ProjectWindow.Create();
            try
            {
                await LoadProject.OpenAsync(window, project);
                await ProjectWindow.Field<PeptideTicControl>(window, "PeptideTicTab").WhenChartIdleAsync();
                var session = ProjectWindow.Field<ProjectSession>(window, "_session");
                labels = (session.Predictions ?? new()).ToDictionary(kv => kv.Key, kv => kv.Value.TopCellType);
            }
            finally
            {
                window.Close();
            }
        });
        SqlitePools.Release(project);
        return labels;
    }

    [Theory]
    [InlineData("")]
    [InlineData(" quantitative ")]
    public async Task AProjectWhoseStoredMethodIsBlankOrSpelledOtherwiseIsNotClassifiedAgainAtOpen(string storedName)
    {
        // Classified with QScore, then its rows' method rewritten and its method setting removed.
        string project = await LoadProject.CreateTwoPlateProjectAsync(_folder);
        await new ProjectDatabaseService(project).SetSettingAsync("classification_method", "Quantitative");
        await OpenAsync(project);
        Execute(project, "DELETE FROM project_settings WHERE setting_key = 'classification_method'");
        Execute(project, $"UPDATE raw_file_cell_type_classifications SET scorer_method = '{storedName}'");
        var before = StoredRows(project);
        string log = Path.Combine(_folder, "perf.log");

        PerfLog.Start(log);
        var labels = await OpenAsync(project);
        PerfLog.Stop();

        Assert.Equal(LoadProject.Runs, before.Count);
        Assert.All(before, row => Assert.Equal(storedName, row.Split('|')[2]));
        // No classification pass ran, and nothing was written: the rows, their method and their times are as stored.
        Assert.DoesNotContain(File.ReadAllLines(log), line => line.Split('\t') is [_, "classify runs", ..]);
        Assert.Equal(before, StoredRows(project));
        Assert.Equal(before.ToDictionary(row => row.Split('|')[0], row => row.Split('|')[1]), labels);
        Assert.Equal("Quantitative", await ProjectClassificationMethod.ResolveAsync(project));
    }

    [Fact]
    public async Task AMarkerProjectWhoseTagHasSpacesShowsItsMarkerLabelsAtOpen()
    {
        // A project classified by marker classes alone (no reference profile), its stored tag padded. Its labels are
        // shown at open only when the tag is read as the marker tag.
        string project = await LoadProject.CreateTwoPlateProjectAsync(_folder, withReference: false);
        var markerLabels = await LoadProject.StoreMarkerLabelsAsync(project);
        Execute(project, "UPDATE raw_file_cell_type_classifications SET scorer_method = ' Marker '");
        var before = StoredRows(project);
        string log = Path.Combine(_folder, "perf.log");

        PerfLog.Start(log);
        var labels = await OpenAsync(project);
        PerfLog.Stop();

        // Read as marker labels: shown as stored, nothing classified or written.
        Assert.DoesNotContain(File.ReadAllLines(log), line => line.Split('	') is [_, "classify runs", ..]);
        Assert.Equal(before, StoredRows(project));
        Assert.Equal(markerLabels, labels);
    }
}
