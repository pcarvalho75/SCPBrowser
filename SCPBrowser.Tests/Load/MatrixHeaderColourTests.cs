using System.Reflection;
using System.Windows.Media;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Load;

/// <summary>
/// The Protein Matrix colours each condition's column headers with that condition's colour in the Explorer's legend,
/// lightened so the header text stays readable, even on the darkest colour the legend offers.
/// </summary>
public sealed class MatrixHeaderColourTests
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Static;

    /// <summary>WCAG relative luminance of a colour.</summary>
    private static double Luminance(Color c)
    {
        static double Channel(byte v)
        {
            double s = v / 255.0;
            return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        }
        return 0.2126 * Channel(c.R) + 0.7152 * Channel(c.G) + 0.0722 * Channel(c.B);
    }

    /// <summary>WCAG contrast ratio between two colours (1 to 21).</summary>
    private static double Contrast(Color a, Color b)
    {
        double la = Luminance(a), lb = Luminance(b);
        return (Math.Max(la, lb) + 0.05) / (Math.Min(la, lb) + 0.05);
    }

    private static Dictionary<string, Color> HeaderColours(ProteomicsData data, IReadOnlyDictionary<string, Color>? legend) => Sta.Run(() =>
    {
        var matrix = new ProteinMatrixControl();
        if (legend != null)
            matrix.ConditionColorSource = () => legend;
        matrix.UpdateMatrix(data);
        return (Dictionary<string, Color>)typeof(ProteinMatrixControl).GetField("_bioConditionHeaderColors", Private)!.GetValue(matrix)!;
    });

    private static ProteomicsData TwoConditions()
    {
        var data = new ProteomicsData();
        foreach (var (run, condition) in new[] { ("r1", "Dark"), ("r2", "Light") })
        {
            data.RawFileNames.Add(run);
            data.BiologicalConditionPerFile[run] = condition;
        }
        data.ProteinQuantMatrix["P1"] = new Dictionary<string, double> { ["r1"] = 10, ["r2"] = 20 };
        data.TotalRawFiles = 2;
        return data;
    }

    [Fact]
    public void HeadersTakeTheLegendColourLightenedAndStayReadableOnItsDarkestColour()
    {
        // The darkest colour the Explorer's legend offers when the user recolours a condition.
        var palette = (Color[])typeof(PeptideTicControl).GetField("_colorPalette", Private)!.GetValue(null)!;
        Color darkest = palette.MinBy(Luminance);
        var legend = new Dictionary<string, Color> { ["Dark"] = darkest, ["Light"] = Color.FromRgb(0xE7, 0x4C, 0x3C) };

        var headers = HeaderColours(TwoConditions(), legend);

        foreach (var (condition, colour) in legend)
        {
            Color expected = Color.FromRgb((byte)(255 - (255 - colour.R) * 3 / 10), (byte)(255 - (255 - colour.G) * 3 / 10),
                (byte)(255 - (255 - colour.B) * 3 / 10));
            Assert.Equal(expected, headers[condition]);
        }
        // Header text is drawn in the default black: at least the 7:1 of WCAG AAA on the darkest legend colour.
        Assert.True(Contrast(Colors.Black, headers["Dark"]) >= 7.0,
            $"Contrast {Contrast(Colors.Black, headers["Dark"]):F1} of header text on {headers["Dark"]}.");
    }

    [Fact]
    public void WithoutTheLegendHeadersKeepTheirPastelColours()
    {
        var headers = HeaderColours(TwoConditions(), legend: null);

        Assert.Equal(ColorMapper.HsvToRgb(0.0, 0.25, 0.95), headers["Dark"]);
        Assert.Equal(ColorMapper.HsvToRgb(180.0, 0.25, 0.95), headers["Light"]);
    }
}
