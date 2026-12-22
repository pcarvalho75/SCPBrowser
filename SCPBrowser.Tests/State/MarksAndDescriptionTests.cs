using System.Reflection;
using System.Windows.Controls;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.State;

/// <summary>The contaminants marked on the selected rows are those rows and no other, and the text typed for one project's export stays with it.</summary>
public class MarksAndDescriptionTests
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    [Fact]
    public void MarkingTheSelectedRowsMarksEachInTheTableAndInTheDraft()
    {
        var (marked, draft) = Sta.Run(() =>
        {
            var matrix = new ProteinMatrixControl();
            var data = new ProteomicsData { TotalRawFiles = 1, RawFileNames = ["r1"] };
            foreach (string protein in new[] { "P1", "P2", "P3" })
                data.ProteinQuantMatrix[protein] = new Dictionary<string, double> { ["r1"] = 1 };
            matrix.UpdateMatrix(data);
            var grid = (DataGrid)matrix.FindName("ProteinMatrixGrid");
            using var host = new HiddenHost(matrix, 1000, 600, 1.0);
            foreach (var row in grid.Items.Cast<System.Data.DataRowView>().Where(r => (string)r["Protein Group"] != "P2"))
                grid.SelectedCells.Add(new DataGridCellInfo(row, grid.Columns[1]));
            typeof(ProteinMatrixControl).GetMethod("ToggleContaminantOnSelectedRows", Private)!.Invoke(matrix, [true]);
            var table = (System.Data.DataTable)typeof(ProteinMatrixControl).GetField("_fullDataTable", Private)!.GetValue(matrix)!;
            return (table.Rows.Cast<System.Data.DataRow>().Where(r => (bool)r["Contaminant"]).Select(r => (string)r["Protein Group"]).Order().ToList(),
                    ((HashSet<string>)typeof(ProteinMatrixControl).GetField("_draftContaminantIds", Private)!.GetValue(matrix)!).Order().ToList());
        });

        Assert.Equal(["P1", "P3"], marked);
        Assert.Equal(["P1", "P3"], draft);
    }

    [Fact]
    public void ADescriptionTypedForOneProjectIsNotGivenToTheNext()
    {
        var (link, after) = Sta.Run(() =>
        {
            var panel = new ExportPLPControl();
            var box = (TextBox)panel.FindName("DescriptionTextBox");
            box.Text = "The neurons of the first project";
            panel.ResetForProjectSwitch();
            return (ScreenText.Of(panel).Select(t => t.Trim()).Single(t => t.Contains("://")), box.Text);
        });

        Assert.Equal("SCPBrowser Export", after);
        Assert.Equal("https://patternlabforproteomics.org", link);
    }
}
