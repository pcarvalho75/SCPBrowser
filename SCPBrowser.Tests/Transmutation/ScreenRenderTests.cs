using System.Windows.Controls;
using System.Windows.Threading;
using SCPBrowser.Tests.Infrastructure;
using TransmutationLearning;

namespace SCPBrowser.Tests.Transmutation;

/// <summary>Every tab of TransmutationLearning with made-up cells, drawn off screen for a person to look at.</summary>
public class ScreenRenderTests
{
    [Fact]
    public void TheStringOptionIsNotOffered() => Sta.Run(() =>
        Assert.Equal(System.Windows.Visibility.Collapsed, ((Border)new TransmutationControl().FindName("PPISection")).Visibility));

    [Fact]
    public Task EveryTabIsDrawnFromTheFilterToThePanelReport() => Sta.RunAsync(async () =>
    {
        var window = new TransmutationControl();
        window.ShowDataset(PlantedCells.Create(new[] { 24, 16, 10 }, 120, (p, t) => p < 45 && p % 3 == t ? 1.6 : 0, (_, _) => 0.85, seed: 2, noise: 0.8));
        var tabs = (TabControl)window.FindName("MainTabControl");
        ((Slider)window.FindName("ThresholdSlider")).Value = 0;
        await SaveAsync("1-confidence-filter", 0);
        await SaveAsync("2-distillation", 1);

        await window.RunFeatureSelectionAsync();
        LogicalButtons.Press(window, "Select Passing");
        await SaveAsync("3-feature-selection", 2);

        ((Button)window.FindName("ViewPanelReportButton")).RaiseEvent(new System.Windows.RoutedEventArgs(Button.ClickEvent));
        await window.RunCrossValidationAsync();
        await SaveAsync("4-panel-report", 3);

        async Task SaveAsync(string name, int tab)
        {
            tabs.SelectedIndex = tab;
            string path = await Renders.SaveAsync(window, "transmutation-" + name, 1400, 950);
            await Dispatcher.Yield(DispatcherPriority.ContextIdle);
            path = await Renders.SaveAsync(window, "transmutation-" + name, 1400, 950);
            Assert.True(new FileInfo(path).Length > 10_000, $"{name} is nearly empty");
        }
    });
}
