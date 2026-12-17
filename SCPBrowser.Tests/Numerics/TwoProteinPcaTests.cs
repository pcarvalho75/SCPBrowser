using System.Windows;
using System.Windows.Controls;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.Plot;

namespace SCPBrowser.Tests.Numerics;

/// <summary>
/// The PCA view draws PC1 against PC2. Two proteins give one component, so the view draws nothing and says why in plain
/// words instead of failing while it draws; the loadings show PC1 and say there is no PC2.
/// </summary>
public class TwoProteinPcaTests
{
    [Fact]
    public async Task TwoProteins_ThePcaViewSaysWhyAndDrawingDoesNotFail()
    {
        var data = SyntheticProject.Create(10, 2, seed: 291);
        var control = Sta.Run(() =>
        {
            var c = new PeptideTicControl();
            c.Measure(new Size(1400, 900));
            c.Arrange(new Rect(0, 0, 1400, 900));
            c.UpdateLayout();
            c.UpdateChart(data);
            return c;
        });
        await Sta.RunAsync(() => control.WhenChartIdleAsync());
        Sta.Run(() =>
        {
            var view = (ComboBox)control.FindName("ViewModeComboBox");
            view.SelectedItem = view.Items.OfType<ComboBoxItem>().First(i => (string)i.Tag == "PCA");
        });
        await Sta.RunAsync(() => control.WhenChartIdleAsync());
        Sta.WaitForIdle();
        await Sta.RunAsync(() => control.WhenChartIdleAsync());

        var (failure, header, loadings) = Sta.Run(() =>
        {
            var scatter = (ScatterPlotControl)control.FindName("ScatterPlot");
            return (scatter.EmbeddingFailure(umapView: false), ((TextBlock)control.FindName("PlotGroupBoxHeader")).Text,
                scatter.GetPcaLoadings());
        });

        Assert.Equal("The PCA view needs 2 components; 2 proteins give 1", failure);
        Assert.Contains(failure, header);
        Assert.DoesNotContain("Drawing failed", header);
        // The loadings of the one component are still there for the loadings window.
        Assert.NotNull(loadings);
        Assert.Equal(1, PcaLoadingsDialog.Components(loadings!.Value.Loadings, loadings.Value.VarianceExplained));
    }

    [Fact]
    public void TheLoadingsOfAOneComponentPcaShowPc1AndSayThereIsNoPc2()
    {
        var names = new List<string> { "P1", "P2" };
        var loadings = new double[,] { { 0.6 }, { -0.8 } };
        var variance = new[] { 1.0 };

        int components = PcaLoadingsDialog.Components(loadings, variance);

        Assert.Equal(1, components);
        Assert.Equal(new[] { ("P2", -0.8), ("P1", 0.6) }, PcaLoadingsDialog.TopLoadings(names, loadings, 0, 10));
        Assert.Empty(PcaLoadingsDialog.TopLoadings(names, loadings, 1, 10));
        Assert.Contains("no PC2", PcaLoadingsDialog.VarianceLine(variance, components));
        Assert.DoesNotContain("PC2 =", PcaLoadingsDialog.VarianceLine(variance, components));
    }

    [Fact]
    public void TheLoadingsOfATwoComponentPcaShowBoth()
    {
        var names = new List<string> { "P1", "P2", "P3" };
        var loadings = new double[,] { { 0.1, 0.9 }, { 0.7, -0.2 }, { -0.7, 0.4 } };
        var variance = new[] { 0.6, 0.3 };

        Assert.Equal(2, PcaLoadingsDialog.Components(loadings, variance));
        Assert.Equal(new[] { ("P1", 0.9), ("P3", 0.4) }, PcaLoadingsDialog.TopLoadings(names, loadings, 1, 2));
        Assert.Equal($"Variance explained: PC1 = {0.6:P1}, PC2 = {0.3:P1}", PcaLoadingsDialog.VarianceLine(variance, 2));
    }
}
