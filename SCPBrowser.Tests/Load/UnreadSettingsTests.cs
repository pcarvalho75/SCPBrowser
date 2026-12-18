using System.Reflection;
using Microsoft.Data.Sqlite;
using SCPBrowser.Controls;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.State;

namespace SCPBrowser.Tests.Load;

/// <summary>
/// The Settings page, a new project's seeded settings and the analysis report hold only settings the program reads. The
/// GO p-value cutoff and minimum overlap had no reader (the enrichment that took them was never run), so the page does
/// not offer them, a new project does not store them, and the report of an older project that stored them does not print them.
/// </summary>
[Collection(TimingLogCollection.Name)] // serial with the other tests that open the main window
public sealed class UnreadSettingsTests : IDisposable
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private static readonly string[] GoKeys = ["GOPValueCutoff", "GOMinimumOverlap"];
    private readonly string _folder = TestData.NewScratchFolder("unreadsettings");

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static List<string> SettingKeys(string project)
    {
        using var connection = new SqliteConnection($"Data Source={project};Pooling=False;Mode=ReadOnly");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT setting_key FROM project_settings";
        using var reader = command.ExecuteReader();
        var keys = new List<string>();
        while (reader.Read())
            keys.Add(reader.GetString(0));
        return keys;
    }

    [Fact]
    public async Task TheSettingsPageAndTheUserSettingsHoldNoGoThresholds()
    {
        var settingsType = typeof(MainWindow).Assembly.GetType("SCPBrowser.Settings", throwOnError: true)!;
        Assert.All(GoKeys, key => Assert.Null(settingsType.GetProperty(key)));

        var names = await Sta.RunAsync(() =>
        {
            var page = new SettingsControl();
            return Task.FromResult(new[] { "PValueUpDown", "MinOverlapUpDown" }.Where(name => page.FindName(name) != null).ToList());
        });
        Assert.Empty(names);
    }

    [Fact]
    public async Task ANewProjectDoesNotStoreThemAndAnOlderProjectsReportDoesNotPrintThem()
    {
        string fresh = Path.Combine(_folder, "fresh.db");
        await new ProjectDatabaseService(fresh).CreateProjectAsync("fresh", "");
        SqlitePools.Release(fresh);
        // An older project: its version stored the two values.
        string older = await LoadProject.CreateTwoPlateProjectAsync(_folder, withReference: false);
        var db = new ProjectDatabaseService(older);
        await db.SetSettingAsync("GOPValueCutoff", "0.05");
        await db.SetSettingAsync("GOMinimumOverlap", "2");
        SqlitePools.Release(older);

        string report = null!;
        await Sta.RunAsync(async () =>
        {
            MainWindow window = ProjectWindow.Create();
            try
            {
                await (Task)typeof(MainWindow).GetMethod("SeedProjectSettingsAsync", Private)!
                    .Invoke(window, [new ProjectDatabaseService(fresh)])!;
                await LoadProject.OpenAsync(window, older);
                await ProjectWindow.RunActionAsync(window, new ScriptAction { Do = "openExportPanel" });
                var export = ProjectWindow.Field<ExportPLPControl>(window, "ExportPLPControl");
                report = await (Task<string>)typeof(ExportPLPControl)
                    .GetMethod("BuildAnalysisReportAsync", Private)!.Invoke(export, null)!;
            }
            finally
            {
                window.Close();
            }
        });
        SqlitePools.Release(fresh);
        SqlitePools.Release(older);

        var seeded = SettingKeys(fresh);
        Assert.Contains("ClassificationConfidenceThreshold", seeded);
        Assert.DoesNotContain(seeded, key => GoKeys.Contains(key));
        Assert.Contains("Min. proteins per cell", report);    // the report read the project's settings
        Assert.DoesNotContain("GO p-value cutoff", report);
        Assert.DoesNotContain("GO minimum overlap", report);
    }
}
