using System.Data;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.Load;
using SCPBrowser.Tests.State;

namespace SCPBrowser.Tests.Views;

/// <summary>
/// The Protein Matrix's contaminants: Apply Contaminants starts from the set saved in the project, so ticking one more
/// protein adds it to the saved ones, and after a FASTA import the matrix keeps the rows of the saved contaminants. The
/// main window is the real one, opened windowless; the FASTA import runs through its own code.
/// </summary>
public class MatrixContaminantTests
{
    private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const string Ticked = "P0005";

    private static string Fasta(string folder)
    {
        string path = Path.Combine(folder, "search.fasta");
        File.WriteAllLines(path, Enumerable.Range(0, LoadProject.Genes).SelectMany(g => new[]
        {
            $">sp|P{g:D4}|PROT{g}_HUMAN Protein {g} OS=Homo sapiens OX=9606 GN=GENE{g:D4} PE=1 SV=1",
            "MPEPTIDEKMPEPTIDEK",
        }));
        return path;
    }

    private static DataRowView Row(DataGrid grid, string protein) =>
        grid.Items.Cast<DataRowView>().Single(r => r["Protein Group"].ToString() == protein);

    [Fact]
    public async Task AfterAFastaImportTickingOneProteinAndApplyingSavesThePreviousContaminantsPlusOne()
    {
        string folder = TestData.NewScratchFolder("matrixcontaminants");
        string project = await LoadProject.CreateTwoPlateProjectAsync(folder, contaminatedRuns: true);
        string fasta = Fasta(folder);
        var saved = await new ProjectDatabaseService(project).LoadContaminantsAsync();
        SqlitePools.Release(project);

        var result = await Sta.RunAsync(async () =>
        {
            MainWindow window = ProjectWindow.Create();
            try
            {
                await ProjectWindow.OpenAsync(window, project);
                var matrix = ProjectWindow.Field<ProteinMatrixControl>(window, "ProteinMatrixTab");
                var grid = (DataGrid)matrix.FindName("ProteinMatrixGrid");

                await (Task)typeof(MainWindow).GetMethod("ImportFastaFileAsync", Instance)!.Invoke(window, [fasta])!;
                bool savedRowKept = grid.Items.Cast<DataRowView>().Any(r => r["Protein Group"].ToString() == LoadProject.Contaminant);
                bool savedRowTicked = savedRowKept && (bool)Row(grid, LoadProject.Contaminant)["Contaminant"];

                // The user ticks one more protein in the grid and presses Apply Contaminants.
                Row(grid, Ticked).Row["Contaminant"] = true;
                typeof(ProteinMatrixControl).GetMethod("ApplyContaminantsButton_Click", Instance)!
                    .Invoke(matrix, [matrix, new RoutedEventArgs()]);
                for (int i = 0; i < 50 && matrix.ContaminantIds.Count < 2; i++)
                    await Task.Delay(20);
                await Task.Delay(200);
                return (savedRowKept, savedRowTicked);
            }
            finally
            {
                window.Close();
            }
        });

        var after = await new ProjectDatabaseService(project).LoadContaminantsAsync();
        SqlitePools.Release(project);

        Assert.Equal(new[] { LoadProject.Contaminant }, saved);
        Assert.Equal(saved.Count + 1, after.Count);
        Assert.True(result.savedRowKept, "the saved contaminant has no row after the FASTA import");
        Assert.True(result.savedRowTicked);
        Assert.Contains(LoadProject.Contaminant, after);
        Assert.Contains(Ticked, after);
    }

    [Fact]
    public async Task ApplyingKeepsASavedContaminantThatIsInNoRunOfTheProject()
    {
        // A contaminant saved earlier that no run of the current report has (as after re-importing a newer search).
        const string absent = "P9999";
        string project = await LoadProject.CreateTwoPlateProjectAsync(TestData.NewScratchFolder("matrixcontaminants"), contaminatedRuns: true);
        await new ProjectDatabaseService(project).SaveContaminantsAsync(
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { LoadProject.Contaminant, absent });
        SqlitePools.Release(project);

        await Sta.RunAsync(async () =>
        {
            MainWindow window = ProjectWindow.Create();
            try
            {
                await ProjectWindow.OpenAsync(window, project);
                var matrix = ProjectWindow.Field<ProteinMatrixControl>(window, "ProteinMatrixTab");
                var grid = (DataGrid)matrix.FindName("ProteinMatrixGrid");
                Row(grid, Ticked).Row["Contaminant"] = true;
                typeof(ProteinMatrixControl).GetMethod("ApplyContaminantsButton_Click", Instance)!
                    .Invoke(matrix, [matrix, new RoutedEventArgs()]);
                await Task.Delay(300);
            }
            finally
            {
                window.Close();
            }
        });

        var after = await new ProjectDatabaseService(project).LoadContaminantsAsync();
        SqlitePools.Release(project);
        Assert.Equal(new[] { LoadProject.Contaminant, Ticked, absent }.OrderBy(p => p, StringComparer.Ordinal),
            after.OrderBy(p => p, StringComparer.Ordinal));
    }
}
