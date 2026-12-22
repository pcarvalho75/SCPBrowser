using System.Data;
using System.Reflection;
using System.Windows.Controls;
using System.Windows.Documents;
using Microsoft.Data.Sqlite;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.Load;
using SCPBrowser.Tests.State;

namespace SCPBrowser.Tests.Views;

/// <summary>
/// Contaminants saved in a project that cannot be read are never taken for "none marked": the user is told, the matrix
/// and the status strip keep saying it, and Apply Contaminants cannot replace the list nobody has seen.
/// </summary>
public class UnreadContaminantsTests
{
    private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    private static void Execute(string project, string sql)
    {
        using (var connection = new SqliteConnection($"Data Source={project};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = sql;
            command.ExecuteNonQuery();
        }
        SqlitePools.Release(project);
    }

    // A row the reader fails on stands for any read that fails; it fails at once, where a locked file waits 30 seconds.
    private static void MakeUnreadable(string project) => Execute(project, "INSERT INTO protein_contaminants (protein_group) VALUES (NULL)");
    private static void MakeReadable(string project) => Execute(project, "DELETE FROM protein_contaminants WHERE protein_group IS NULL");

    private static async Task<string> ProjectWithContaminantsAsync(params string[] proteins)
    {
        string project = Path.Combine(TestData.NewScratchFolder("unreadcontaminants"), "project.db");
        var database = new ProjectDatabaseService(project);
        await database.CreateProjectAsync("test project", "");
        await database.EnsureProteinContaminantsTableExistsAsync();
        await database.SaveContaminantsAsync([.. proteins]);
        SqlitePools.Release(project);
        return project;
    }

    private static ProteomicsData Data(params string[] proteins)
    {
        var data = new ProteomicsData { RawFileNames = ["run1"], TotalRawFiles = 1 };
        foreach (string protein in proteins)
            data.ProteinQuantMatrix[protein] = new Dictionary<string, double> { ["run1"] = 100 };
        return data;
    }

    private static void Tick(ProteinMatrixControl matrix, string protein) =>
        ((DataGrid)matrix.FindName("ProteinMatrixGrid")).Items.Cast<DataRowView>()
            .Single(row => (string)row["Protein Group"] == protein).Row["Contaminant"] = true;

    [Fact]
    public async Task AFailedReadIsSaidAndApplyNeitherReplacesNorLosesTheSavedList()
    {
        string project = await ProjectWithContaminantsAsync("P1", "P2", "P3");
        MakeUnreadable(project);

        var (openMessages, status, applyMessages, afterFailedApply, inUse) = await Sta.RunAsync(async () =>
        {
            var matrix = new ProteinMatrixControl();
            using var open = TestMessages.Start();
            await matrix.LoadProteinAnnotationsAsync(project);
            var said = open.Select(m => m.Text).ToList();
            matrix.UpdateMatrix(Data("P1", "P2", "P3", "P9"));
            string line = ((TextBlock)matrix.FindName("StatusText")).Text;

            // The user marks one protein and applies while the list still cannot be read.
            Tick(matrix, "P9");
            using var apply = TestMessages.Start();
            await matrix.ApplyContaminantsAsync();
            var refused = apply.Select(m => m.Text).ToList();
            MakeReadable(project);
            var kept = await new ProjectDatabaseService(project).LoadContaminantsAsync();
            SqlitePools.Release(project);

            // Once it can be read, the same Apply adds the tick to the saved list.
            await matrix.ApplyContaminantsAsync();
            return (said, line, refused, kept, matrix.ContaminantIds.Order().ToList());
        });
        var saved = await new ProjectDatabaseService(project).LoadContaminantsAsync();
        SqlitePools.Release(project);

        Assert.Contains(openMessages, m => m.Contains("could not be read") && m.Contains("no contaminant is left out"));
        Assert.Contains("could not be read", status);
        Assert.DoesNotContain("no contaminants marked", status);
        Assert.Contains(applyMessages, m => m.Contains("Nothing was applied"));
        Assert.Equal(["P1", "P2", "P3"], afterFailedApply.Order());
        Assert.Equal(["P1", "P2", "P3", "P9"], saved.Order());
        Assert.Equal(["P1", "P2", "P3", "P9"], inUse);
    }

    [Fact]
    public async Task TheStatusStripSaysItAndAReloadOfTheProjectPutsTheListInUse()
    {
        string project = await LoadProject.CreateTwoPlateProjectAsync(TestData.NewScratchFolder("unreadstrip"), contaminatedRuns: true, withReference: false);
        MakeUnreadable(project);

        var (strip, inUse, stripAfter, ticked) = await Sta.RunAsync(async () =>
        {
            MainWindow window = ProjectWindow.Create();
            try
            {
                await ProjectWindow.OpenAsync(window, project);
                string Strip()
                {
                    var text = ProjectWindow.Field<TextBlock>(window, "PipelineStatusText");
                    return new TextRange(text.ContentStart, text.ContentEnd).Text;
                }
                string before = Strip();
                MakeReadable(project);
                await (Task)typeof(MainWindow).GetMethod("ReloadProjectDataAsync", Instance)!.Invoke(window, [])!;
                var matrix = ProjectWindow.Field<ProteinMatrixControl>(window, "ProteinMatrixTab");
                bool shown = ((DataGrid)matrix.FindName("ProteinMatrixGrid")).Items.Cast<DataRowView>()
                    .Any(row => (string)row["Protein Group"] == LoadProject.Contaminant && (bool)row["Contaminant"]);
                return (before, matrix.ContaminantIds.ToList(), Strip(), shown);
            }
            finally { window.Close(); }
        });
        SqlitePools.Release(project);

        Assert.Contains("contaminants saved in this project could not be read", strip);
        Assert.Equal([LoadProject.Contaminant], inUse);
        Assert.DoesNotContain("could not be read", stripAfter);
        Assert.True(ticked, "The saved contaminant is not ticked in the matrix after the reload.");
    }

    [Fact]
    public async Task AnnotationsThatCannotBeReadAreSaidInTheStatusLine()
    {
        string project = await ProjectWithContaminantsAsync("P1");
        // A file that is no longer a database stands for a read that fails. An empty annotation table is a project with no FASTA.
        SqlitePools.Release(project);
        File.WriteAllBytes(project, "not a sqlite database"u8.ToArray());

        var (note, status) = await Sta.RunAsync(async () =>
        {
            var matrix = new ProteinMatrixControl();
            await matrix.LoadProteinAnnotationsAsync(project);
            matrix.UpdateMatrix(Data("P1"));
            return (matrix.AnnotationsNotReadNote, ((TextBlock)matrix.FindName("StatusText")).Text);
        });
        SqlitePools.Release(project);

        Assert.NotNull(note);
        Assert.Contains("could not be read", note);
        Assert.Contains("gene and description", status);
    }
}
