using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.Plot;

namespace SCPBrowser.Tests.Load;

/// <summary>
/// The Explorer's legend rows, as the condition and plate legends build them: most selected runs first, then by name
/// (by name alone while nothing is selected yet); ticked unless unticked; a box with a 12-pixel swatch in the value's
/// colour and the value. The condition legend's swatch takes a colour on right-click and its labels are black; the plate
/// legend's rows are plain. A tick or untick changes the category's ticked and unticked sets.
/// </summary>
[Collection(UmapCollection.Name)]
public sealed class LegendRowsTests
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    private static void Select(PeptideTicControl control, string tag)
    {
        var combo = (ComboBox)control.FindName("ColorModeComboBox");
        combo.SelectedItem = combo.Items.OfType<ComboBoxItem>().First(i => (string)i.Tag == tag);
    }

    private static CheckBox Box(PeptideTicControl control, string value) =>
        ((Panel)control.FindName("BioConditionCheckboxes")).Children.OfType<CheckBox>().First(c => (string)c.Tag == value);

    private static int RightClickHandlers(UIElement element)
    {
        object? store = typeof(UIElement).GetProperty("EventHandlersStore", Private)!.GetValue(element);
        if (store == null)
            return 0;
        var handlers = (RoutedEventHandlerInfo[]?)store.GetType().GetMethod("GetRoutedEventHandlers")!
            .Invoke(store, [UIElement.MouseRightButtonUpEvent]);
        return handlers?.Length ?? 0;
    }

    private static string Brush(object? value) => value is SolidColorBrush b ? b.Color.ToString() : value == DependencyProperty.UnsetValue ? "unset" : $"{value}";

    /// <summary>Each row of the legend as one line: everything the row shows and does.</summary>
    private static List<string> Rows(PeptideTicControl control) =>
        ((Panel)control.FindName("BioConditionCheckboxes")).Children.OfType<CheckBox>().Select(box =>
        {
            var row = (StackPanel)box.Content;
            var swatch = (Rectangle)row.Children[0];
            var label = (TextBlock)row.Children[1];
            return string.Join(" | ",
                box.Tag, box.IsChecked == true ? "ticked" : "unticked", box.Margin,
                Brush(swatch.Fill), Brush(swatch.Stroke), swatch.StrokeThickness, $"{swatch.Width}x{swatch.Height}", swatch.Margin,
                swatch.VerticalAlignment, swatch.ToolTip ?? "no tooltip", swatch.Cursor?.ToString() ?? "no cursor",
                $"{RightClickHandlers(swatch)} right-click",
                row.Orientation, label.Text, label.FontSize, label.VerticalAlignment, Brush(label.ReadLocalValue(TextBlock.ForegroundProperty)));
        }).ToList();

    /// <summary>The rows, one by one, so a difference shows the whole row.</summary>
    private static void AssertRows(string[] expected, List<string> actual)
    {
        Assert.Equal(expected.Length, actual.Count);
        for (int i = 0; i < expected.Length; i++)
            Assert.Equal(expected[i], actual[i]);
    }

    private static HashSet<string> Set(PeptideTicControl control, string field) =>
        (HashSet<string>)typeof(PeptideTicControl).GetField(field, Private)!.GetValue(control)!;

    [Fact]
    public async Task TheConditionAndPlateLegendsBuildTheirRowsAsBefore()
    {
        // Conditions: Z 12 runs, A and B 9 each; plate 2 holds exactly B's runs, plate 1 the others (so the plate rows
        // come in the same order by count and by name).
        var data = SyntheticProject.Create(30, 30, seed: 91);
        string[] conditions = [.. Enumerable.Repeat("Z", 12), .. Enumerable.Repeat("A", 9), .. Enumerable.Repeat("B", 9)];
        for (int i = 0; i < conditions.Length; i++)
            data.BiologicalConditionPerFile[data.RawFileNames[i]] = conditions[i];
        var runToPlate = data.RawFileNames.Select((r, i) => (r, i)).ToDictionary(x => x.r, x => conditions[x.i] == "B" ? 2 : 1);

        PeptideTicControl control = null!;
        Sta.Run(() =>
        {
            control = new PeptideTicControl();
            control.Measure(new Size(1400, 900));
            control.Arrange(new Rect(0, 0, 1400, 900));
            control.UpdateLayout();
            control.EnableBioConditionClassification(true);
            control.SetPlateColorMap(new Dictionary<string, Color> { ["Plate 1"] = Colors.SteelBlue, ["Plate 2"] = Colors.IndianRed });
            control.SetPlateMapping(runToPlate, new Dictionary<int, string> { [1] = "Plate 1", [2] = "Plate 2" });
            control.UpdateChart(data);
            Select(control, "BioCondition");
        });
        // The chart idle, then the dispatcher: the plot tells the Explorer its new selection at a lower priority.
        async Task Idle()
        {
            await Sta.RunAsync(() => control.WhenChartIdleAsync());
            Sta.WaitForIdle();
        }
        await Idle();

        var (colourOf, conditionRows) = Sta.Run(() => (control.GetBioConditionColorMap(), Rows(control)));
        string Condition(string value, string tick, string foreground) =>
            $"{value} | {tick} | 0,0,0,4 | {colourOf[value]} | #FF000000 | 1 | 12x12 | 0,0,6,0 | Center | Right-click to change color | Hand | 1 right-click | Horizontal | {value} | 11 | Center | {foreground}";
        // Built when the colour mode was chosen, before the plot had a selection to count: by name.
        AssertRows([Condition("A", "ticked", "#FF000000"), Condition("B", "ticked", "#FF000000"), Condition("Z", "ticked", "#FF000000")], conditionRows);

        // Untick B; the plate legend then counts no selected run on plate 2, whose runs are all B.
        Sta.Run(() => Box(control, "B").IsChecked = false);
        await Idle();
        Assert.Contains("B", Sta.Run(() => Set(control, "_untickedBioConditions")));
        Assert.DoesNotContain("B", Sta.Run(() => Set(control, "_checkedBioConditions")));

        Sta.Run(() => Select(control, "Plate"));
        await Idle();
        string Plate(string value, string colour) =>
            $"{value} | ticked | 0,0,0,4 | {colour} | #FF000000 | 1 | 12x12 | 0,0,6,0 | Center | no tooltip | no cursor | 0 right-click | Horizontal | {value} | 11 | Center | unset";
        AssertRows([Plate("Plate 1", Colors.SteelBlue.ToString()), Plate("Plate 2", Colors.IndianRed.ToString())], Sta.Run(() => Rows(control)));

        Sta.Run(() => Box(control, "Plate 2").IsChecked = false);
        await Idle();
        Assert.Contains("Plate 2", Sta.Run(() => Set(control, "_untickedPlates")));
        Assert.DoesNotContain("Plate 2", Sta.Run(() => Set(control, "_checkedPlates")));
        Sta.Run(() => Box(control, "Plate 2").IsChecked = true);
        await Idle();
        Assert.DoesNotContain("Plate 2", Sta.Run(() => Set(control, "_untickedPlates")));
        Assert.Contains("Plate 2", Sta.Run(() => Set(control, "_checkedPlates")));

        // Built again with counts: Z (12 selected runs), A (9), then B, unticked and with no selected run: the counts
        // hold no B, so it sorts as none and its label stays black.
        Sta.Run(() => Select(control, "BioCondition"));
        await Idle();
        AssertRows([Condition("Z", "ticked", "#FF000000"), Condition("A", "ticked", "#FF000000"), Condition("B", "unticked", "#FF000000")],
            Sta.Run(() => Rows(control)));
    }
}
