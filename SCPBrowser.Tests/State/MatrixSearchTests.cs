using System.Data;
using System.Reflection;
using System.Windows.Controls;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.State;

/// <summary>
/// The Protein Matrix search matches the typed text literally: brackets, wildcards and quotes in it are characters to
/// find, not parts of a filter expression, so such a search finds the rows that hold the text and raises nothing. The
/// search is applied as the pause after typing applies it; the control is built on the shared STA thread, never shown.
/// </summary>
public sealed class MatrixSearchTests
{
    private static readonly string[] Proteins = ["Q[ab*1", "Qab1", "Qa%b", "Qab2", "Qx]y", "Qit's", "Qxy"];

    private static ProteomicsData Data()
    {
        var data = new ProteomicsData();
        data.RawFileNames.AddRange(["r1", "r2"]);
        foreach (string protein in Proteins)
            data.ProteinQuantMatrix[protein] = new() { ["r1"] = 1, ["r2"] = 2 };
        return data;
    }

    [Theory]
    [InlineData("[ab*", "Q[ab*1")]
    [InlineData("a%b", "Qa%b")]
    [InlineData("x]y", "Qx]y")]
    [InlineData("it's", "Qit's")]
    [InlineData("*1", "Q[ab*1")]
    public async Task ASearchFindsTheLiteralTextAndRaisesNothing(string search, string expected)
    {
        var found = await Sta.RunAsync(() =>
        {
            var matrix = new ProteinMatrixControl();
            matrix.UpdateMatrix(Data());
            ((TextBox)matrix.FindName("SearchTextBox")).Text = search;
            // What the pause after typing runs; called here so that a filter it cannot build fails this test.
            typeof(ProteinMatrixControl).GetMethod("ApplySearchNow", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(matrix, []);
            var table = (DataTable)typeof(ProteinMatrixControl).GetField("_fullDataTable", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(matrix)!;
            return Task.FromResult(table.DefaultView.Cast<DataRowView>().Select(row => (string)row["Protein Group"]).ToArray());
        });

        Assert.Equal([expected], found);
    }
}
