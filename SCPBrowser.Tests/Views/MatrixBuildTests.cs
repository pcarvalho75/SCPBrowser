using System.Data;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Views;

/// <summary>
/// How the Protein Matrix is built: the table is the same built on the UI thread (a load) or off it (a rebuild after a
/// filter pass), a rebuild leaves the UI thread at once and the latest one wins, and a search is applied once the
/// typing pauses. The control is built on the shared STA thread and never shown.
/// </summary>
public class MatrixBuildTests
{
    /// <summary>Two runs in data order rB, rA; P1 has no value in rA and an HVP score; P10 and P2 have none.</summary>
    private static (ProteomicsData Data, List<HvpResult> Hvp) Small()
    {
        var data = new ProteomicsData();
        data.RawFileNames.AddRange(["rB", "rA"]);
        data.ProteinQuantMatrix["P2"] = new() { ["rB"] = 4, ["rA"] = 5 };
        data.ProteinQuantMatrix["P10"] = new() { ["rB"] = 2, ["rA"] = 3.5 };
        data.ProteinQuantMatrix["P1"] = new() { ["rB"] = 1.25 };
        return (data, [new HvpResult { ProteinId = "P1", VarianceStandardized = 1.5, IsHighlyVariable = true }]);
    }

    private static readonly string[] SmallCsv =
    [
        "Contaminant,Protein Group,Description,Gene,Var_Std,rB,rA",
        "False,P1,,,1.5,1.25,",
        "False,P10,,,,2,3.5",
        "False,P2,,,,4,5",
    ];

    /// <summary><paramref name="proteins"/> proteins seen in every one of <paramref name="runs"/> runs.</summary>
    private static ProteomicsData Large(int proteins, int runs, string prefix = "P")
    {
        var data = new ProteomicsData();
        for (int r = 0; r < runs; r++)
            data.RawFileNames.Add($"run{r:D3}");
        for (int p = 0; p < proteins; p++)
            data.ProteinQuantMatrix[$"{prefix}{p:D5}"] = data.RawFileNames.ToDictionary(r => r, r => 1000.0 + p);
        return data;
    }

    private static ProjectSession Session() => new(Path.Combine(TestData.NewScratchFolder("matrixbuild"), "project.db"));

    private static string[] Csv(ProteinMatrixControl matrix, string name)
    {
        string path = Path.Combine(TestData.NewScratchFolder("matrixbuild"), name);
        matrix.WriteCsv(path);
        return File.ReadAllLines(path);
    }

    [Fact]
    public async Task TheTableIsTheSameBuiltOnTheUiThreadOrOffIt()
    {
        var (data, hvp) = Small();
        var result = await Sta.RunAsync(async () =>
        {
            var saved = CultureInfo.CurrentCulture;
            CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
            try
            {
                var matrix = new ProteinMatrixControl();
                matrix.UpdateMatrix(data, hvp);
                string[] onUiThread = Csv(matrix, "ui.csv");

                var other = new ProteinMatrixControl();
                other.FollowSession(Session(), () => (data, hvp));
                string[] atFollow = Csv(other, "follow.csv");
                other.RebuildFromSession();
                await other.WhenBuilt;
                return (onUiThread, atFollow, OffUiThread: Csv(other, "off.csv"));
            }
            finally { CultureInfo.CurrentCulture = saved; }
        });

        Assert.Equal(SmallCsv, result.onUiThread);
        Assert.Equal(SmallCsv, result.atFollow);
        Assert.Equal(SmallCsv, result.OffUiThread);
    }

    [Fact]
    public async Task ARebuildLeavesTheUiThreadAtOnceAndTheLatestRebuildWins()
    {
        var first = Large(3000, 100, "A");
        var second = Large(20, 3, "B");
        var result = await Sta.RunAsync(async () =>
        {
            var matrix = new ProteinMatrixControl();
            ProteomicsData content = first;
            matrix.FollowSession(Session(), () => (content, null));
            var grid = (DataGrid)matrix.FindName("ProteinMatrixGrid");
            int rowsAtFollow = grid.Items.Count;

            // A rebuild of the large table is still running when the call returns; a second one starts before it ends.
            matrix.RebuildFromSession();
            bool doneWhenTheCallReturned = matrix.WhenBuilt.IsCompleted;
            string describedWhileBuilding = matrix.DescribeState().Facts["behind"];
            var firstBuild = matrix.WhenBuilt;
            content = second;
            matrix.RebuildFromSession();
            await firstBuild;
            await matrix.WhenBuilt;
            return (rowsAtFollow, doneWhenTheCallReturned, describedWhileBuilding,
                    DescribedAfter: matrix.DescribeState().Facts["behind"],
                    Rows: grid.Items.Cast<DataRowView>().Select(r => r["Protein Group"].ToString()!).ToArray());
        });

        Assert.Equal(3000, result.rowsAtFollow);
        Assert.False(result.doneWhenTheCallReturned);
        Assert.Equal("true", result.describedWhileBuilding);   // the grid still shows the table from before
        Assert.Equal("false", result.DescribedAfter);
        Assert.Equal(Enumerable.Range(0, 20).Select(p => $"B{p:D5}"), result.Rows);
    }

    [Fact]
    public async Task TypingASearchFiltersOnceTheTypingPauses()
    {
        var data = Large(300, 5);
        var result = await Sta.RunAsync(async () =>
        {
            var matrix = new ProteinMatrixControl();
            matrix.UpdateMatrix(data);
            var grid = (DataGrid)matrix.FindName("ProteinMatrixGrid");
            var table = (DataTable)typeof(ProteinMatrixControl)
                .GetField("_fullDataTable", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                .GetValue(matrix)!;
            var search = (TextBox)matrix.FindName("SearchTextBox");
            foreach (char c in "P0012")
                search.Text += c;
            string filterWhileTyping = table.DefaultView.RowFilter;
            int rowsWhileTyping = grid.Items.Count;
            bool appliedWhileTyping = matrix.WhenSearchApplied.IsCompleted;
            // The filter comes once the pause has passed, when the window thread gets to it: the test waits for the
            // matrix to say it has applied the search, with a ceiling no load on the test thread reaches.
            await matrix.WhenSearchApplied.WaitAsync(TimeSpan.FromMinutes(3));
            return (filterWhileTyping, rowsWhileTyping, appliedWhileTyping, Rows: grid.Items.Count);
        });

        Assert.Equal(string.Empty, result.filterWhileTyping);
        Assert.Equal(300, result.rowsWhileTyping);
        Assert.False(result.appliedWhileTyping);
        Assert.Equal(10, result.Rows);   // P00120 to P00129
    }
}
