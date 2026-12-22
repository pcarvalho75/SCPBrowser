using System.Windows;
using System.Windows.Controls;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Views;

public sealed class ProteinMatrixToolbarLayoutTests
{
    [Fact]
    public Task TheWholeToolbarAndMethodsFitAtTheNarrowMatrixSize() => Sta.RunAsync(async () =>
    {
        var matrix = new ProteinMatrixControl();
        matrix.UpdateMatrix(new ProteomicsData
        {
            RawFileNames = ["run1"],
            BiologicalConditionPerFile = new() { ["run1"] = "A" },
            ProteinQuantMatrix = new() { ["P1"] = new() { ["run1"] = 10 } },
        });
        var status = Assert.IsType<TextBlock>(matrix.FindName("StatusText"));
        status.Text += Environment.NewLine
            + "Protein groups filtered at group_q <= 0.01. "
            + "After Orion's identification q-value cut, identifications with fewer than 3 measured co-eluting fragments (evidence_fragments) were removed. "
            + "Unmeasured identifications were retained. The original q-values were retained, so the FDR is a nominal bound on the kept list. "
            + "Protein groups with no identifications left in any run were removed. A protein group that keeps an identification in one run is counted, with its quantity, in every run where Orion lists it, also where none of its identifications has the minimum. Protein quantities are reported as Orion computed them.";

        var size = new Size(1100, 420);
        await Renders.SaveAsync(matrix, "protein-matrix-toolbar", size.Width, size.Height);
        var viewport = new Rect(size);
        string[] toolbarButtons =
        [
            "ClearSearchButton", "ApplyContaminantsButton", "MarkBundledContaminantsButton",
            "LoadContaminantListButton", "SelectAllVisibleButton", "DeselectAllVisibleButton", "ExportButton",
        ];
        Assert.All(toolbarButtons, name =>
        {
            var button = Assert.IsType<Button>(matrix.FindName(name));
            AssertFits(button, matrix, viewport);
        });
        AssertFits(status, matrix, viewport);
    });

    private static void AssertFits(FrameworkElement element, FrameworkElement root, Rect viewport)
    {
        var bounds = element.TransformToAncestor(root).TransformBounds(new Rect(element.RenderSize));
        Assert.True(bounds.Width > 0 && bounds.Height > 0 && viewport.Contains(bounds),
            $"{element.Name} occupies {bounds} outside the {viewport.Width} x {viewport.Height} matrix.");
    }
}
