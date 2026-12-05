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
/// file) and the export panel. The main window is the real one, opened windowless.
/// </summary>
public class ProjectSwitchViewsTests
{
    private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    private static string Hash(string path)
    {
        SqliteConnection.ClearAllPools();
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    [Fact]
    public async Task OpeningAnEmptyProjectOverAnotherLeavesNoRunOfTheFirstInTheProteinViews()
    {
        string projectA = await LoadProject.CreateTwoPlateProjectAsync(TestData.NewScratchFolder("switchA"));
        string projectB = Path.Combine(TestData.NewScratchFolder("switchB"), "project.db");
        await new ProjectDatabaseService(projectB).CreateProjectAsync("empty project", "");
        SqliteConnection.ClearAllPools();

        var result = await Sta.RunAsync(async () =>
        {
            MainWindow window = ProjectWindow.Create();
            try
            {
                await ProjectWindow.OpenAsync(window, projectA);
                var matrix = ProjectWindow.Field<ProteinMatrixControl>(window, "ProteinMatrixTab");
                var export = ProjectWindow.Field<ExportPLPControl>(window, "ExportPLPControl");

                // A's views hold A: the export panel opened on it, and one protein of A's matrix ticked as a
                // contaminant but not applied.
                await (Task<bool>)typeof(MainWindow).GetMethod("InitializeExportPanelAsync", Instance)!.Invoke(window, null)!;
                var grid = (DataGrid)matrix.FindName("ProteinMatrixGrid");
                ((DataRowView)grid.Items[0]).Row["Contaminant"] = true;
                var before = window.DescribeViews().ToDictionary(v => v.View, v => v.RunsShown.Count);
                string hashA = Hash(projectA);

                await ProjectWindow.OpenAsync(window, projectB);
                var after = window.DescribeViews().ToDictionary(v => v.View, v => v.RunsShown.Count);

                // Apply Contaminants on the matrix now: nothing of A may be written into A's file.
                typeof(ProteinMatrixControl).GetMethod("ApplyContaminantsButton_Click", Instance)!
                    .Invoke(matrix, [matrix, new RoutedEventArgs()]);
                await Task.Delay(200);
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
        Assert.Equal(result.HashBefore, result.HashAfter);
    }
}
