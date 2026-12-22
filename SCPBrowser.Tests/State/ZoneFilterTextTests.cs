using System.Reflection;
using System.Windows.Controls;
using SCPBrowser.Controls;
using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.State;

/// <summary>
/// The Cell Plate Viewer's zone filter keeps every cell detected at or before the farther of the two zone lines, a cell
/// whose position is unknown and every cell of a run without lines; its check box, tooltip and count say that.
/// </summary>
public class ZoneFilterTextTests
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    [Theory]
    [InlineData(300, 100, "50,200,300,none")]   // before the nearer line, between the lines, on the farther one
    [InlineData(100, 300, "50,200,300,none")]   // whichever line is the farther
    [InlineData(300, null, "50,200,300,none")]
    [InlineData(null, 100, "50,none")]
    [InlineData(null, null, "50,200,300,301,none")]
    public void TheFilterKeepsEveryCellUpToTheFartherLine(int? ejection, int? sedimentation, string kept)
    {
        var positions = new double?[] { 50, 200, 300, 301, null };
        string shown = Sta.Run(() =>
        {
            var viewer = new CellPlateViewerControl();
            typeof(CellPlateViewerControl).GetField("_currentRun", Private)!.SetValue(viewer, new CellRunSummary { EjectionBound = ejection, SedimentationBound = sedimentation });
            ((CheckBox)viewer.FindName("WithinBoundsCheck")).IsChecked = true;
            var passes = typeof(CellPlateViewerControl).GetMethod("PassesFilter", Private)!;
            return string.Join(",", positions.Where(x => (bool)passes.Invoke(viewer, [new IsolatedCell { ImageX = x }])!).Select(x => x?.ToString() ?? "none"));
        });

        Assert.Equal(kept, shown);
    }

    [Fact]
    public void TheTextsSayThatRule()
    {
        var (label, tooltip) = Sta.Run(() =>
        {
            var box = (CheckBox)new CellPlateViewerControl().FindName("WithinBoundsCheck");
            return ((string)box.Content, (string)box.ToolTip);
        });

        Assert.Equal("Only cells up to the farther line", label);
        Assert.Contains("at or before the farther of the two zone lines", tooltip);
        Assert.Contains("before the nearer line are kept", tooltip);
        Assert.Contains("position is not known", tooltip);
        Assert.DoesNotContain("between", tooltip);
    }
}
