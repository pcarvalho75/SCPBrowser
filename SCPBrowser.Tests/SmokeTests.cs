using System.Windows;
using System.Windows.Media;
using SCPBrowser.Controls;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests;

public class SmokeTests
{
    [Fact]
    public void TestProjectCreatesAnAppControlOnTheSharedStaThread()
    {
        var (apartment, isApp, brush, size) = Sta.Run(() =>
        {
            var control = new MarkerClassesControl();
            control.Measure(new Size(800, 600));
            control.Arrange(new Rect(0, 0, 800, 600));
            return (
                Thread.CurrentThread.GetApartmentState(),
                Application.Current is App,
                Application.Current.TryFindResource("PrimaryBrush"),
                control.RenderSize);
        });

        Assert.Equal(ApartmentState.STA, apartment);
        Assert.True(isApp, "Application.Current should be the SCPBrowser App");
        Assert.IsType<SolidColorBrush>(brush);
        Assert.Equal(new Size(800, 600), size);
    }
}
