using System.Reflection;
using System.Windows.Controls;
using SCPBrowser.Controls;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.State;

/// <summary>
/// The dot size and opacity of the identification plots go back to automatic with the arrow keys: the steps between
/// automatic and the smallest value are not values, so the slider passes over them both ways. The style is saved for the
/// user, so this class runs alone and puts it back.
/// </summary>
[Collection(RunsAloneCollection.Name)]
public sealed class PlotStyleSliderTests
{
    [Theory]
    [InlineData("PointSizeSlider", 1)]
    [InlineData("PointOpacitySlider", 5)]
    public void AnArrowStepsOverWhatIsTooSmall(string name, double step)
    {
        var seen = Sta.Run(() =>
        {
            var panel = new IdentificationsPanel();
            panel.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.FrameworkElement.LoadedEvent));   // listens to the style, as on screen
            var slider = (Slider)panel.FindName(name);
            var values = new List<double>();
            try
            {
                typeof(IdentificationsPanel).GetMethod("SyncStyleControls", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(panel, null);
                slider.Value = 3 * step;
                for (int press = 0; press < 3; press++)
                {
                    slider.Value -= step;
                    values.Add(slider.Value);
                }
                slider.Value += step;
                values.Add(slider.Value);
                return values;
            }
            finally
            {
                BoxPlotStyleStore.Reset();
                BoxPlotStyleStore.Flush();
                panel.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.FrameworkElement.UnloadedEvent));
            }
        });

        Assert.Equal(new[] { 2 * step, 0, 0, 2 * step }, seen);
    }
}
