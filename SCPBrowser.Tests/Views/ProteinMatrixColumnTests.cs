using System.Data;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Views;

/// <summary>
/// Every run column of the Protein Matrix shows its values, whatever characters the run name holds: a binding path
/// reads a dot as a step into a property and brackets as an indexer, so such a column used to stay blank.
/// </summary>
public class ProteinMatrixColumnTests
{
    private static readonly string[] Runs = { "HeLa_0.25ng_01", "plate2/A1", "cell[3]", "run,4", "plain_run" };

    [Fact]
    public void EveryRunColumnShowsItsValuesWhateverItsName()
    {
        var data = new ProteomicsData();
        foreach (string run in Runs)
            data.RawFileNames.Add(run);
        for (int p = 0; p < 3; p++)
            data.ProteinQuantMatrix[$"P{p}"] = Runs.Select((run, i) => (run, value: 1000.0 * (p + 1) + i))
                .ToDictionary(x => x.run, x => x.value);

        var shown = Sta.Run(() =>
        {
            var saved = CultureInfo.CurrentCulture;
            CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
            try
            {
                var matrix = new ProteinMatrixControl();
                matrix.UpdateMatrix(data);
                matrix.Measure(new Size(1600, 800));
                matrix.Arrange(new Rect(0, 0, 1600, 800));
                matrix.UpdateLayout();

                var grid = (DataGrid)matrix.FindName("ProteinMatrixGrid");
                var firstRow = (DataRowView)grid.Items[0];
                var result = new Dictionary<string, string>();
                foreach (var column in grid.Columns.OfType<DataGridTextColumn>())
                {
                    if (column.Header is not string header || !Runs.Contains(header))
                        continue;
                    // What a cell of this column shows for the first protein.
                    var cell = new TextBlock { DataContext = firstRow };
                    cell.SetBinding(TextBlock.TextProperty, column.Binding);
                    result[header] = cell.Text;
                }
                return result;
            }
            finally { CultureInfo.CurrentCulture = saved; }
        });

        Assert.Equal(Runs.OrderBy(r => r), shown.Keys.OrderBy(r => r));
        for (int i = 0; i < Runs.Length; i++)
            Assert.Equal((1000.0 + i).ToString("N2", CultureInfo.InvariantCulture), shown[Runs[i]]);
    }
}
