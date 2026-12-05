using System.Windows.Media;
using System.Windows.Media.Imaging;
using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Views;

/// <summary>
/// Copy image puts an opaque figure on the clipboard: the clipboard's bitmap formats drop transparency, so a figure in
/// the Transparent style must be composited onto white or it pastes onto black. The clipboard itself is not touched.
/// </summary>
public class CopyImageTests
{
    private static byte[] Pixels(BitmapSource image)
    {
        var bgra = new FormatConvertedBitmap(image, PixelFormats.Pbgra32, null, 0);
        var pixels = new byte[bgra.PixelWidth * bgra.PixelHeight * 4];
        bgra.CopyPixels(pixels, bgra.PixelWidth * 4, 0);
        return pixels;
    }

    [Fact]
    public void ACopiedFigureInTheTransparentStyleIsOpaqueWhereTheFigureIsEmptyAndUnchangedElsewhere()
    {
        var runs = Enumerable.Range(1, 6).Select(i => new RawFileInfo
        {
            RawFileId = i, ImportId = 1, PlateId = 1, RawFileName = $"r{i}", BiologicalCondition = "cell",
        }).ToList();
        var data = new ProteomicsData();
        foreach (var run in runs)
        {
            data.RawFileNames.Add(run.RawFileName);
            data.ProteinCountPerFile[run.RawFileName] = 1000 + 100 * run.RawFileId;
        }
        var plates = new List<PlateInfo> { new() { PlateId = 1, PlateName = "Plate 1" } };

        var (figure, copied) = Sta.Run(() =>
        {
            var panel = new IdentificationsPanel { Grouping = IdentificationGrouping.Plate };
            panel.SetData(runs, plates, data, new HashSet<string>());
            var plot = (IdentificationBoxPlot)panel.FindName("Plot");
            plot.Style = new BoxPlotStyle { Background = PlotBackground.Transparent };
            return (Pixels(plot.RenderToBitmap(300)), Pixels(panel.ClipboardImage()));
        });

        Assert.Equal(figure.Length, copied.Length);
        // The figure as saved is transparent in its corner (Pbgra32: blue, green, red, alpha).
        Assert.Equal(0, figure[3]);
        // The copy is opaque white there, and every pixel the figure drew opaquely is unchanged.
        Assert.Equal(new byte[] { 255, 255, 255, 255 }, copied[..4]);
        int opaque = 0;
        for (int i = 0; i < figure.Length; i += 4)
        {
            Assert.Equal(255, copied[i + 3]);
            if (figure[i + 3] == 255)
            {
                opaque++;
                Assert.Equal(figure[i..(i + 4)], copied[i..(i + 4)]);
            }
        }
        Assert.True(opaque > 1000, $"only {opaque} opaque pixels in the figure");
    }
}
