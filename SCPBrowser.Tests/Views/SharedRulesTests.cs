using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Views;

/// <summary>
/// Rules that several places each had a copy of: the median, the isolation zone of a cellenONE image, and the menu a colour
/// is picked from.
/// </summary>
public sealed class SharedRulesTests
{
    [Fact]
    public void TheMedianIsTheMiddleValueOrTheMeanOfTheTwo()
    {
        Assert.Equal(3.0, RobustStats.Median([9, 1, 3]));
        Assert.Equal(2.5, RobustStats.Median([4, 1, 9, 1]));
        Assert.Equal(7.0, RobustStats.Median([7]));
        Assert.True(double.IsNaN(RobustStats.Median([])));
        Assert.Equal(0.0, RobustStats.Median([], ofNone: 0));
        double[] given = [5, 4, 3];
        RobustStats.Median(given);
        Assert.Equal(new double[] { 5, 4, 3 }, given);   // left as it was
    }

    [Fact]
    public void TheDeviationIsTheMedianDistanceFromTheMedian()
    {
        Assert.Equal(1.0, RobustStats.MedianAbsoluteDeviation([1, 1, 2, 2, 4, 6, 9]));
        Assert.Equal(0.0, RobustStats.MedianAbsoluteDeviation([], ofNone: 0));
        Assert.True(double.IsNaN(RobustStats.MedianAbsoluteDeviation([])));
    }

    /// <summary>The value is, to the last bit, the one each of the copies gave.</summary>
    [Fact]
    public void TheMedianIsTheOneOfTheFormerCopies()
    {
        var random = new Random(29);
        for (int n = 1; n <= 60; n++)
        {
            var values = Enumerable.Range(0, n).Select(_ => Math.Exp(random.NextDouble() * 40 - 10)).ToList();
            var sorted = values.OrderBy(v => v).ToList();
            double byHalf = n % 2 == 1 ? sorted[n / 2] : 0.5 * (sorted[n / 2 - 1] + sorted[n / 2]);
            double byTwo = n % 2 == 1 ? sorted[n / 2] : (sorted[n / 2 - 1] + sorted[n / 2]) / 2;
            Assert.Equal(BitConverter.DoubleToInt64Bits(byHalf), BitConverter.DoubleToInt64Bits(RobustStats.Median(values)));
            Assert.Equal(BitConverter.DoubleToInt64Bits(byTwo), BitConverter.DoubleToInt64Bits(RobustStats.Median(values)));
        }
    }

    [Theory]
    [InlineData(35, 100, 200, true)]     // before both lines
    [InlineData(150, 100, 200, true)]    // between them
    [InlineData(200, 100, 200, true)]    // on the farther one
    [InlineData(200.5, 200, 100, false)] // beyond it, whichever line it is
    [InlineData(99, 100, null, true)]
    [InlineData(101, 100, null, false)]
    [InlineData(101, null, 100, false)]
    [InlineData(5000, null, null, true)]
    public void TheZoneEndsAtTheFartherLine(double x, int? ejection, int? sedimentation, bool inside) =>
        Assert.Equal(inside, IsolationZone.Contains(x, ejection, sedimentation));

    [Fact]
    public void OneMenuOffersTheColoursOfBothFormerPickers()
    {
        var blue = Color.FromRgb(52, 152, 219);     // the Explorer's
        var emerald = Color.FromRgb(16, 185, 129);  // the plate bar's
        var (title, swatches, marked, picked) = Sta.Run(() =>
        {
            Color? chosen = null;
            var menuType = typeof(App).Assembly.GetType("SCPBrowser.Controls.ColourSwatches")!;
            var menu = (ContextMenu)menuType.GetMethod("Menu", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, ["Plate_1", blue, new Action<Color>(c => chosen = c)])!;
            var borders = ((WrapPanel)((MenuItem)menu.Items[2]!).Header).Children.OfType<Border>().ToList();
            static Color Of(Border b) => ((SolidColorBrush)b.Background).Color;
            borders.Single(b => Of(b) == emerald).RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left) { RoutedEvent = UIElement.MouseLeftButtonUpEvent });
            var panel = (WrapPanel)((MenuItem)menu.Items[2]!).Header;
            ((MenuItem)menu.Items[2]!).Header = null;
            var white = new Border { Background = Brushes.White, Child = panel };
            Renders.Save(white, "colour_swatches", 290, 150);
            return ((string)((MenuItem)menu.Items[0]!).Header, borders.Select(Of).ToList(), borders.Where(b => b.BorderThickness.Left == 2).Select(Of).ToList(), chosen);
        });

        Assert.Equal("Color for: Plate__1", title);   // an underscore in a menu is an access key unless doubled
        Assert.Equal(50, swatches.Distinct().Count());
        Assert.Contains(blue, swatches);
        Assert.Equal(new[] { blue }, marked);
        Assert.Equal(emerald, picked);
    }
}
