using System.Reflection;
using System.Windows.Controls;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Plot.Views;

/// <summary>
/// A merge of cell types in the export panel lasts while both types exist: when no cell is of its target any more it is
/// undone and the panel says so, so no class of a PLP file is named after a type no cell has.
/// </summary>
public class ExportMergeTests
{
    private static readonly string[] Runs = ["r1", "r2", "r3"];

    private static Dictionary<string, CellTypePredictionResult> Labels(params string[] types) =>
        types.Select((type, i) => (type, i)).ToDictionary(t => Runs[t.i], t => new CellTypePredictionResult { TopCellType = t.type });

    private static ProteomicsData Data()
    {
        var data = new ProteomicsData { RawFileNames = [.. Runs], TotalRawFiles = Runs.Length };
        foreach (string run in Runs)
            data.BiologicalConditionPerFile[run] = "WT";
        data.ProteinQuantMatrix["P1"] = Runs.ToDictionary(run => run, _ => 1.0);
        return data;
    }

    private static void Give(ExportPLPControl panel, Dictionary<string, CellTypePredictionResult>? labels) =>
        panel.Initialize(Data(), new(), labels, new(), new(), new(), selectedRunNames: [.. Runs]);

    private static ComboBox MergeBox(ExportPLPControl panel, string type) =>
        ((StackPanel)panel.FindName("MergeCellTypesPanel")).Children.OfType<Grid>()
            .SelectMany(row => row.Children.OfType<ComboBox>()).Single(box => (string)box.Tag == type);

    private static List<string> Classes(ExportPLPControl panel) =>
        ((IEnumerable<ClassBreakdownItem>)((ItemsControl)panel.FindName("ClassBreakdownList")).ItemsSource).Select(c => $"{c.Label} {c.Count}").ToList();

    [Fact]
    public void AMergeIntoATypeNoCellHasAnyMoreIsUndoneAndSaid()
    {
        var (merged, after, box, status, options) = Sta.Run(() =>
        {
            var panel = new ExportPLPControl();
            Give(panel, Labels("Neuron", "Glia", "Astro"));
            MergeBox(panel, "Astro").SelectedItem = "Glia";
            var before = Classes(panel);
            Give(panel, Labels("Neuron", "Neuron", "Astro"));   // classified again without Glia
            var built = (PLPExportOptions)typeof(ExportPLPControl).GetMethod("BuildOptions", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(panel, null)!;
            return (before, Classes(panel), MergeBox(panel, "Astro").SelectedItem as string, ((TextBlock)panel.FindName("StatusText")).Text, built);
        });

        Assert.Equal(["[WT_Glia] 2", "[WT_Neuron] 1"], merged);
        Assert.Equal(["[WT_Astro] 1", "[WT_Neuron] 2"], after);
        Assert.Equal("Astro", box);
        Assert.Contains("The merge of Astro into Glia was undone", status);
        Assert.Null(options.CellTypeMergeMap);
    }

    [Fact]
    public void AMergeSurvivesLabelsClearedForAWhile()
    {
        var after = Sta.Run(() =>
        {
            var panel = new ExportPLPControl();
            Give(panel, Labels("Neuron", "Glia", "Astro"));
            MergeBox(panel, "Astro").SelectedItem = "Glia";
            Give(panel, null);                                  // the labels are cleared before the next classification
            Give(panel, Labels("Neuron", "Glia", "Astro"));
            ((ComboBox)panel.FindName("SecondaryLabelComboBox")).SelectedItem = panel.FindName("SecondaryCellTypeItem");
            return Classes(panel);
        });

        Assert.Equal(["[WT_Glia] 2", "[WT_Neuron] 1"], after);
    }
}
