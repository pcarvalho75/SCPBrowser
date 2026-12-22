using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using SCPBrowser.Controls;
using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Classification;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Views;

/// <summary>
/// The Diagnostics tab of the marker classes shows the classes, markers and settings in force: any change of them makes it
/// compute again, a marker that is switched off is credited with no cell, and the class list counts the markers in use.
/// </summary>
public class MarkerDiagnosticsTests
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    [Fact]
    public async Task AMarkerSwitchedOffIsCreditedWithNoCell()
    {
        string path = await ClassificationReplacementTests.MarkerProjectAsync();
        var service = new MarkerClassificationService(path);
        await service.SetMinMarkersAsync(1);
        var before = await service.ComputeDiagnosticsAsync();
        // A marker whose class keeps cells without it.
        var marker = before.Markers.First(m => m.AssignedHits > 0 && before.Markers.Count(o => o.ClassName == m.ClassName && o.AssignedHits > 0) > 1);

        await service.SetMarkerEnabledAsync(marker.ClassName, marker.Gene, false);
        var after = await service.ComputeDiagnosticsAsync();
        SqlitePools.Release(path);

        var off = after.Markers.Single(m => m.ClassName == marker.ClassName && m.Gene == marker.Gene);
        Assert.True(after.ClassCounts.Any(c => c.ClassName == marker.ClassName), "the class lost its cells, so the test proved nothing");
        Assert.False(off.Enabled);
        Assert.Equal((0, 0.0, 0.0), (off.AssignedHits, off.AssignedFraction, off.ContributionFraction));
        Assert.True(off.HighCount > 0);   // what the marker does in the data is still told
    }

    [Theory]
    [InlineData("marker")]
    [InlineData("class")]
    [InlineData("save")]
    [InlineData("min markers")]
    [InlineData("top percent")]
    [InlineData("gate percent")]
    public async Task EveryChangeMakesTheDiagnosticsCurrentAgain(string change)
    {
        string path = await ClassificationReplacementTests.MarkerProjectAsync();
        bool fresh = false, kept = true;
        string captionBefore = "", captionAfter = "", shownAfter = "";
        await Sta.RunAsync(async () =>
        {
            var tab = new MarkerClassesControl();
            tab.Measure(new Size(1000, 800));
            tab.Arrange(new Rect(0, 0, 1000, 800));
            await tab.LoadAsync(path);
            tab.UpdateLayout();
            var diagnostics = typeof(MarkerClassesControl).GetField("_diag", Private)!;
            await (Task)typeof(MarkerClassesControl).GetMethod("RefreshDiagnosticsAsync", Private)!.Invoke(tab, null)!;
            fresh = diagnostics.GetValue(tab) != null;

            var list = (ListBox)tab.FindName("ClassList");
            var first = (MarkerClass)list.Items[0]!;
            list.SelectedItem = first;
            tab.UpdateLayout();
            string Shown() => ScreenText.Of(list).First(t => t.StartsWith(first.Name, StringComparison.Ordinal));
            captionBefore = Shown();
            void Box(string name, int value) => ((Xceed.Wpf.Toolkit.IntegerUpDown)tab.FindName(name)).Value = value;
            object Row(object dataContext) => new CheckBox { DataContext = dataContext, IsChecked = false };
            void Call(string handler, object sender) => typeof(MarkerClassesControl).GetMethod(handler, Private)!.Invoke(tab, [sender, new RoutedEventArgs()]);
            switch (change)
            {
                case "marker": Call("MarkerEnabled_Click", Row(((ItemsControl)tab.FindName("MarkerToggles")).Items[0]!)); break;
                case "class": Call("ClassEnabled_Click", Row(first)); break;
                case "save": Call("SaveClass_Click", tab); break;
                case "min markers": Box("MinMarkersBox", 7); break;
                case "top percent": Box("ExprTopPctBox", 33); break;
                default: Box("ExprGatePctBox", 12); break;
            }
            await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            kept = diagnostics.GetValue(tab) != null;
            tab.UpdateLayout();
            captionAfter = first.ToString();
            shownAfter = change == "save" ? captionAfter : Shown();
        });
        SqlitePools.Release(path);

        Assert.True(fresh);
        Assert.False(kept, $"after a change of the {change} the diagnostics of before are still taken as current");
        Assert.Equal(captionAfter, shownAfter);
        if (change == "marker")
            Assert.NotEqual(captionBefore, shownAfter);
    }

    [Fact]
    public void ACountAfterRemovalSaysSoOnTheAxisAndInTheFileName()
    {
        var (raw, removed, bars) = Sta.Run(() =>
        {
            var data = new ProteomicsData();
            data.RawFileNames.Add("r1");
            data.ProteinCountPerFile["r1"] = 1000;
            data.PeptideCountPerFile["r1"] = 4000;
            var panel = new IdentificationsPanel { Grouping = IdentificationGrouping.Plate };
            panel.SetNegativeControls(new NegativeControlOverlay { Removal = new Dictionary<string, RunRemovalSummary>() }, rebuild: false);
            panel.SetData([new RawFileInfo { RawFileId = 1, ImportId = 1, PlateId = 1, RawFileName = "r1", BiologicalCondition = "cell" }],
                [new PlateInfo { PlateId = 1, PlateName = "Plate 1" }], data, new HashSet<string>());
            (string, string) Now() => (((IdentificationBoxPlot)panel.FindName("Plot")).YAxisTitle,
                (string)typeof(IdentificationsPanel).GetMethod("DefaultFileName", Private)!.Invoke(panel, [".svg"])!);
            var first = Now();
            ((RadioButton)panel.FindName("AfterRemovalRadio")).IsChecked = true;
            var second = Now();
            ((RadioButton)panel.FindName("BarChartRadio")).IsChecked = true;   // bars show both counts
            return (first, second, Now());
        });

        Assert.Equal(("Protein groups per run", "protein_groups_per_run_by_plate.svg"), raw);
        Assert.Equal(("Protein groups per run, after background removal", "protein_groups_per_run_by_plate_after_removal.svg"), removed);
        Assert.Equal(("Protein groups per run", "protein_groups_per_run_by_plate_bars.svg"), bars);
    }
}
