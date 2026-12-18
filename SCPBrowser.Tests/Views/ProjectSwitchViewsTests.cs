using System.Data;
using System.Reflection;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Data.Sqlite;
using SCPBrowser.Controls;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.Load;
using SCPBrowser.Tests.State;

namespace SCPBrowser.Tests.Views;

/// <summary>
/// Opening another project over the open one leaves nothing of the first in the views that keep a copy of it: the
/// Protein Groups tab, the Protein Matrix (whose Apply Contaminants would otherwise write into the first project's
/// file), the export panel, the Project Browser (whose edits would otherwise go to the first project's database) and
/// the Cell Plate Viewer. The main window is the real one, opened windowless.
/// </summary>
public class ProjectSwitchViewsTests
{
    private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    private static string Hash(string path)
    {
        SqlitePools.Release(path);
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    /// <summary>
    /// What a database holds, table by table (its schema included): each table's rows sorted, as text. Compared between
    /// two copies of a file, it names what a write changed.
    /// </summary>
    private static Dictionary<string, string> Content(string path)
    {
        var content = new Dictionary<string, string>();
        using var connection = new SqliteConnection($"Data Source={path};Mode=ReadOnly;Pooling=False");
        connection.Open();
        var tables = new List<string>();
        using (var list = connection.CreateCommand())
        {
            list.CommandText = "SELECT name, sql FROM sqlite_master ORDER BY name";
            using var reader = list.ExecuteReader();
            var schema = new List<string>();
            while (reader.Read())
            {
                schema.Add(reader.IsDBNull(1) ? reader.GetString(0) : reader.GetString(1));
                if (!reader.IsDBNull(1) && reader.GetString(1).StartsWith("CREATE TABLE", StringComparison.OrdinalIgnoreCase))
                    tables.Add(reader.GetString(0));
            }
            content["(schema)"] = string.Join("\n", schema);
        }
        foreach (string table in tables)
        {
            using var command = connection.CreateCommand();
            command.CommandText = $"SELECT * FROM \"{table}\"";
            using var reader = command.ExecuteReader();
            var rows = new List<string>();
            while (reader.Read())
                rows.Add(string.Join("|", Enumerable.Range(0, reader.FieldCount).Select(i =>
                    reader.IsDBNull(i) ? "NULL" : reader.GetValue(i) is byte[] blob ? Convert.ToHexString(SHA256.HashData(blob)) : Convert.ToString(reader.GetValue(i), System.Globalization.CultureInfo.InvariantCulture))));
            rows.Sort(StringComparer.Ordinal);
            content[table] = string.Join("\n", rows);
        }
        return content;
    }

    /// <summary>The tables of <paramref name="after"/> that differ from <paramref name="before"/>, with rows gone (-) and added (+).</summary>
    private static string Changes(Dictionary<string, string> before, Dictionary<string, string> after)
    {
        var changes = new List<string>();
        foreach (string table in before.Keys.Union(after.Keys).OrderBy(t => t, StringComparer.Ordinal))
        {
            string a = before.GetValueOrDefault(table) ?? "", b = after.GetValueOrDefault(table) ?? "";
            if (a == b) continue;
            var gone = a.Split('\n').Except(b.Split('\n')).Take(5);
            var added = b.Split('\n').Except(a.Split('\n')).Take(5);
            changes.Add($"{table}: -[{string.Join("; ", gone)}] +[{string.Join("; ", added)}]");
        }
        return changes.Count == 0 ? "no table, row or schema changed (only the file's bytes)" : string.Join("\n", changes);
    }

    [Fact]
    public async Task OpeningAnEmptyProjectOverAnotherLeavesNoRunOfTheFirstInTheProteinViews()
    {
        string projectA = await LoadProject.CreateTwoPlateProjectAsync(TestData.NewScratchFolder("switchA"));
        string projectB = Path.Combine(TestData.NewScratchFolder("switchB"), "project.db");
        await new ProjectDatabaseService(projectB).CreateProjectAsync("empty project", "");
        SqlitePools.Release(projectA, projectB);

        string copyA = Path.Combine(Path.GetDirectoryName(projectA)!, "project-at-switch.db");
        var result = await Sta.RunAsync(async () =>
        {
            MainWindow window = ProjectWindow.Create();
            try
            {
                // Opened as a script opens it: the open, then everything it set going (the Explorer's drawing, timers,
                // background refreshes) ended, so that A's file is read when A's own work is done.
                await ProjectWindow.RunActionAsync(window, new ScriptAction { Do = "open", Project = projectA });
                var matrix = ProjectWindow.Field<ProteinMatrixControl>(window, "ProteinMatrixTab");
                var export = ProjectWindow.Field<ExportPLPControl>(window, "ExportPLPControl");

                // A's views hold A: the export panel opened on it, and one protein of A's matrix ticked as a
                // contaminant but not applied.
                await export.RebuildNowAsync();
                var grid = (DataGrid)matrix.FindName("ProteinMatrixGrid");
                ((DataRowView)grid.Items[0]).Row["Contaminant"] = true;
                var before = window.DescribeViews().ToDictionary(v => v.View, v => v.RunsShown.Count);
                string hashA = Hash(projectA);
                File.Copy(projectA, copyA, overwrite: true);

                // B opened the same way: whatever its open sets going has ended too, so a write it makes into A is seen.
                await ProjectWindow.RunActionAsync(window, new ScriptAction { Do = "open", Project = projectB });
                var after = window.DescribeViews().ToDictionary(v => v.View, v => v.RunsShown.Count);

                // Apply Contaminants on the matrix now: nothing of A may be written into A's file.
                await matrix.ApplyContaminantsAsync();
                return (Before: before, After: after, HashBefore: hashA, HashAfter: Hash(projectA),
                        ExportOpen: export.Visibility == Visibility.Visible, Errors: window.ProjectResetErrors);
            }
            finally
            {
                window.Close();
            }
        });

        // The setup did what the test needs: A's runs were in the three views.
        Assert.Equal(LoadProject.Runs, result.Before["Protein Groups"]);
        Assert.Equal(LoadProject.Runs, result.Before["Protein Matrix"]);
        Assert.True(result.Before["Export"] > 0);

        Assert.Empty(result.Errors);
        Assert.Equal(0, result.After["Protein Groups"]);
        Assert.Equal(0, result.After["Protein Matrix"]);
        Assert.Equal(0, result.After["Export"]);
        Assert.False(result.ExportOpen);
        // A write into A after the switch fails the test with what it changed, so the writer can be found.
        if (result.HashBefore != result.HashAfter)
            Assert.Fail("Project A's file changed after the switch:\n" + Changes(Content(copyA), Content(projectA)));
    }

    [Fact]
    public async Task AfterASwitchTheProjectBrowserIsClosedAndAKeyMarkerEditedInItLandsInTheNewProject()
    {
        string projectA = await LoadProject.CreateTwoPlateProjectAsync(TestData.NewScratchFolder("switchA"));
        string projectB = Path.Combine(TestData.NewScratchFolder("switchB"), "project.db");
        await new ProjectDatabaseService(projectB).CreateProjectAsync("empty project", "");
        SqlitePools.Release(projectA, projectB);

        var result = await Sta.RunAsync(async () =>
        {
            MainWindow window = ProjectWindow.Create();
            try
            {
                await ProjectWindow.OpenAsync(window, projectA);
                var browser = ProjectWindow.Field<ProjectBrowser2>(window, "ProjectBrowserDialog");
                await browser.ShowWithDatabaseAsync(ProjectWindow.Field<string>(window, "_projectReferenceDatabasePath"));

                // A Cell Plate Viewer window of A (built, never shown).
                var viewer = new Window();
                bool viewerClosed = false;
                viewer.Closed += (_, _) => viewerClosed = true;
                typeof(MainWindow).GetField("_cellPlateViewerWindow", Instance)!.SetValue(window, viewer);

                await ProjectWindow.OpenAsync(window, projectB);
                bool browserOpenAfterSwitch = browser.Visibility == Visibility.Visible;

                // The user edits a key marker: in the browser still open, or after opening it again from the menu.
                if (!browserOpenAfterSwitch)
                    await browser.ShowWithDatabaseAsync(ProjectWindow.Field<string>(window, "_projectReferenceDatabasePath"));
                var edit = typeof(ProjectBrowser2).GetMethod("OmicBrowser_KeyMarkersChanged", Instance)!;
                edit.Invoke(browser, [browser, new KeyMarkersChangedEventArgs { CellType = "A", Markers = new HashSet<string> { "SWITCHMARKER" } }]);
                // The edit is saved asynchronously: wait until the project open now holds it.
                await ViewWait.UntilAsync(async () =>
                {
                    var saved = await new ProjectDatabaseService(projectB).LoadAllKeyMarkersAsync();
                    SqlitePools.Release(projectB);
                    return saved.TryGetValue("A", out var markers) && markers.Contains("SWITCHMARKER");
                }, "the key marker to be saved in the project open now");

                return (BrowserOpenAfterSwitch: browserOpenAfterSwitch, ViewerClosed: viewerClosed,
                        ViewerKept: typeof(MainWindow).GetField("_cellPlateViewerWindow", Instance)!.GetValue(window) != null,
                        Errors: window.ProjectResetErrors);
            }
            finally
            {
                window.Close();
            }
        });

        var markersA = await new ProjectDatabaseService(projectA).LoadAllKeyMarkersAsync();
        var markersB = await new ProjectDatabaseService(projectB).LoadAllKeyMarkersAsync();
        SqlitePools.Release(projectA, projectB);

        Assert.Empty(result.Errors);
        Assert.False(result.BrowserOpenAfterSwitch);
        Assert.True(result.ViewerClosed);
        Assert.False(result.ViewerKept);
        Assert.DoesNotContain(markersA.Values, m => m.Contains("SWITCHMARKER"));
        Assert.Contains("SWITCHMARKER", markersB["A"]);
    }
}
