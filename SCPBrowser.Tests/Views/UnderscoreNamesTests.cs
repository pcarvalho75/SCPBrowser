using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using SCPBrowser.Controls;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.Load;

namespace SCPBrowser.Tests.Views;

/// <summary>
/// Names keep their underscores where WPF would read the first one as an access key: the Protein Matrix's run columns,
/// a menu item that names a run, and the condition check boxes of Evaluate Classifier read "Cell_01" and "a_b_c" as
/// drawn. The controls are built and drawn to pictures (Renders), never shown.
/// </summary>
public sealed class UnderscoreNamesTests
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    private static async Task<ProteomicsData> DataAsync()
    {
        string report = Path.Combine(TestData.NewScratchFolder("underscores"), "report.parquet");
        await SyntheticReport.WriteAsync(report, [new("Cell_01", "P1", "PEPTIDEA", 100), new("a_b_c", "P1", "PEPTIDEA", 200),
            new("a_b_c", "P2", "PEPTIDEB", 50)]);
        var data = await new ParquetDataService().LoadParquetFileAsync(report, ColumnMapping.CreateDiannDefault());
        data.BiologicalConditionPerFile["Cell_01"] = "T_cell";
        data.BiologicalConditionPerFile["a_b_c"] = "T_cell";
        return data;
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match)
                yield return match;
            foreach (var deeper in Descendants<T>(child))
                yield return deeper;
        }
    }

    /// <summary>
    /// The texts drawn under <paramref name="root"/> once laid out: a TextBlock's text, and for an access-key text what
    /// it draws (its first single underscore marks the key and is not drawn; a doubled one draws as one).
    /// </summary>
    private static List<string> Drawn(DependencyObject root)
    {
        var texts = new List<string>();
        void Walk(DependencyObject node)
        {
            if (node is AccessText access)
            {
                texts.Add(AsDrawn(access.Text));
                return;
            }
            if (node is TextBlock block)
                texts.Add(new System.Windows.Documents.TextRange(block.ContentStart, block.ContentEnd).Text);
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
                Walk(VisualTreeHelper.GetChild(node, i));
        }
        Walk(root);
        return texts;
    }

    private static string AsDrawn(string text)
    {
        var drawn = new System.Text.StringBuilder();
        bool keyTaken = false;
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] == '_' && i + 1 < text.Length && text[i + 1] == '_')
            {
                drawn.Append('_');
                i++;
            }
            else if (text[i] == '_' && !keyTaken)
                keyTaken = true;
            else
                drawn.Append(text[i]);
        }
        return drawn.ToString();
    }

    [Fact]
    public async Task TheProteinMatrixHeadsItsRunsWithTheirWholeNames()
    {
        var data = await DataAsync();
        var headers = await Sta.RunAsync(async () =>
        {
            var matrix = new ProteinMatrixControl();
            matrix.UpdateMatrix(data);
            var table = typeof(ProteinMatrixControl).GetField("_fullDataTable", Private)!;
            Assert.True(await LoadProject.UntilAsync(() => table.GetValue(matrix) != null), "The matrix was not built.");
            await Renders.SaveAsync(matrix, "underscore-names-matrix", 900, 300);
            return Descendants<DataGridColumnHeader>(matrix).SelectMany(Drawn).ToList();
        });

        Assert.Contains("Cell_01", headers);
        Assert.Contains("a_b_c", headers);
        Assert.DoesNotContain("Cell01", headers);
    }

    [Fact]
    public void AMenuItemNamingARunShowsItsWholeName()
    {
        var texts = Sta.Run(() =>
        {
            var menu = new ContextMenu();
            menu.Items.Add(new MenuItem { Header = $"Exclude \"{LiteralText.Escape("a_b_c")}\"" });
            menu.Items.Add(new MenuItem { Header = "Exclude \"a_b_c\"" });   // as the menus wrote it before
            Renders.Save(menu, "underscore-names-menu");
            return Drawn(menu);
        });

        Assert.Contains("Exclude \"a_b_c\"", texts);
        Assert.Contains("Exclude \"ab_c\"", texts);   // the unescaped name loses its first underscore
        Assert.Equal("Cell__01", LiteralText.Escape("Cell_01"));
    }

    [Fact]
    public async Task EvaluateClassifierNamesItsConditionsWhole()
    {
        var data = await DataAsync();
        var texts = await Sta.RunAsync(async () =>
        {
            var dialog = new ClassifierEvaluationDialog(data, "underscores");
            try
            {
                var content = Renders.TakeContent(dialog);
                await Renders.SaveAsync(content, "underscore-names-evaluate", 900, 650);
                return Descendants<CheckBox>(content).SelectMany(Drawn).ToList();
            }
            finally
            {
                dialog.Close();
            }
        });

        Assert.Contains("T_cell  (2 cells)", texts);
    }
}
