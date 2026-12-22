using System.Data;
using System.Reflection;
using System.Windows.Controls;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Views;

/// <summary>
/// A matrix still being built when its project goes is never shown, and an exported matrix says what it holds: the
/// contaminants in use, not the ticks, and beside it the search, the filters and the changes not applied.
/// </summary>
public class MatrixExportAndSwitchTests
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    private static ProteomicsData Data(int proteins, int runs)
    {
        var data = new ProteomicsData { TotalRawFiles = runs, IdentificationFilter = "1% FDR: test filter" };
        for (int r = 0; r < runs; r++)
            data.RawFileNames.Add($"run{r}");
        for (int p = 0; p < proteins; p++)
            data.ProteinQuantMatrix[$"P{p}"] = data.RawFileNames.ToDictionary(run => run, _ => 1.0 + p);
        return data;
    }

    [Fact]
    public async Task ATableStillBeingBuiltIsNotShownAfterItsProjectWent()
    {
        var (rows, export, status) = await Sta.RunAsync(async () =>
        {
            var matrix = new ProteinMatrixControl();
            var build = (Task)typeof(ProteinMatrixControl).GetMethod("UpdateMatrixAsync", Private)!.Invoke(matrix, [Data(50, 5), null])!;
            matrix.ResetForProjectSwitch();   // the project is closed while the table is built
            await build;
            return (matrix.DescribeState().Facts["proteinRows"], ((Button)matrix.FindName("ExportButton")).IsEnabled, ((TextBlock)matrix.FindName("StatusText")).Text);
        });

        Assert.Equal("0", rows);
        Assert.False(export);
        Assert.Equal("No data to display", status);
    }

    [Fact]
    public async Task TheCsvHoldsTheContaminantsInUseAndItsNotesSayTheRest()
    {
        string folder = TestData.NewScratchFolder("matrixcsv"), project = Path.Combine(folder, "project.db"), csv = Path.Combine(folder, "matrix.csv");
        await new ProjectDatabaseService(project).CreateProjectAsync("test project", "");
        await new ProjectDatabaseService(project).EnsureProteinContaminantsTableExistsAsync();
        await new ProjectDatabaseService(project).SaveContaminantsAsync(["P1"]);
        string notesPath = await Sta.RunAsync(async () =>
        {
            var matrix = new ProteinMatrixControl();
            await matrix.LoadProteinAnnotationsAsync(project);
            matrix.UpdateMatrix(Data(12, 2));
            var grid = (DataGrid)matrix.FindName("ProteinMatrixGrid");
            var row = grid.Items.Cast<DataRowView>().Single(r => (string)r["Protein Group"] == "P10");
            row.Row["Contaminant"] = true;   // ticked, not applied
            ((HashSet<string>)typeof(ProteinMatrixControl).GetField("_draftContaminantIds", Private)!.GetValue(matrix)!).Add("P10");
            ((TextBox)matrix.FindName("SearchTextBox")).Text = "P1";
            await matrix.WhenSearchApplied;
            return (string)typeof(ProteinMatrixControl).GetMethod("WriteCsvWithNotes")!.Invoke(matrix, [csv])!;
        });
        SqlitePools.Release(project);
        var rows = File.ReadAllLines(csv).Skip(1).Select(line => line.Split(',')).ToDictionary(f => f[1], f => f[0]);
        string notes = File.ReadAllText(notesPath);

        Assert.Equal(new Dictionary<string, string> { ["P1"] = "True", ["P10"] = "False", ["P11"] = "False" }, rows);
        Assert.Contains("Protein rows: 3 of 12: only those that match the search \"P1\"", notes);
        Assert.Contains("Identification filter: 1% FDR: test filter", notes);
        Assert.Contains("Contaminants left out of the analyses: 1", notes);
        Assert.Contains("not applied: 1", notes);
    }
}
