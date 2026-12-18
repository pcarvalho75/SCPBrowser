using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SCPBrowser.Controls;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Orion;

/// <summary>
/// Orion's mark draws at the two sizes the screens use, on the dark ground it is made for: the small badge beside the
/// word Orion (14 by 18) and the header tile (48 by 48). Drawn to pictures (Renders), never shown.
/// </summary>
public sealed class OrionMarkTests
{
    private static readonly Color Ground = Color.FromRgb(0x0B, 0x1A, 0x33);

    /// <summary>The share of a picture's pixels that are neither the dark ground nor the white page: the mark's.</summary>
    private static double MarkShare(string png)
    {
        var frame = BitmapDecoder.Create(new Uri(png), BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad).Frames[0];
        var pixels = new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);
        int stride = pixels.PixelWidth * 4;
        var bytes = new byte[stride * pixels.PixelHeight];
        pixels.CopyPixels(bytes, stride, 0);
        int marked = 0;
        for (int i = 0; i < bytes.Length; i += 4)
        {
            bool ground = Math.Abs(bytes[i] - Ground.B) + Math.Abs(bytes[i + 1] - Ground.G) + Math.Abs(bytes[i + 2] - Ground.R) < 24;
            bool page = bytes[i] > 250 && bytes[i + 1] > 250 && bytes[i + 2] > 250;
            if (!ground && !page)
                marked++;
        }
        return (double)marked / (bytes.Length / 4);
    }

    [Fact]
    public void TheMarkDrawsAsTheBadgeAndAsTheTile()
    {
        var (badge, tile) = Sta.Run(() =>
        {
            var badgeContent = new StackPanel { Orientation = Orientation.Horizontal };
            badgeContent.Children.Add(new OrionMark { Width = 14, Height = 18, Margin = new Thickness(0, 0, 6, 0) });
            badgeContent.Children.Add(new TextBlock
            {
                Text = "Orion", Foreground = Brushes.White, FontWeight = FontWeights.Bold, VerticalAlignment = VerticalAlignment.Center,
            });
            var badgeBorder = new Border
            {
                Background = new SolidColorBrush(Ground), CornerRadius = new CornerRadius(3), Padding = new Thickness(6, 3, 8, 3),
                Child = badgeContent,
            };
            var tileBorder = new Border
            {
                Background = new SolidColorBrush(Ground), CornerRadius = new CornerRadius(8), Padding = new Thickness(4, 3, 4, 3),
                Width = 48, Height = 48, Child = new OrionMark(),
            };
            return (Renders.Save(badgeBorder, "orion-mark-badge"), Renders.Save(tileBorder, "orion-mark-tile", 48, 48));
        });

        Assert.InRange(MarkShare(tile), 0.10, 0.95);
        Assert.InRange(MarkShare(badge), 0.10, 0.95);
    }
}
