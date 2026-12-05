using System.Globalization;
using System.Text.RegularExpressions;
using System.Windows.Media;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Views;

/// <summary>
/// Saved and copied identification figures print their numbers the same way on every computer: under pt-BR a tick of
/// ten thousand reads "10,000", never "10.000".
/// </summary>
public class SavedFigureNumberTests
{
    private static readonly Regex InvariantThousands = new(@"^\d{1,3}(,\d{3})+$");
    private static readonly Regex DotThousands = new(@"^\d{1,3}(\.\d{3})+$");

    /// <summary>Every text a drawing writes, one string per glyph run.</summary>
    private static List<string> Texts(Drawing drawing)
    {
        var texts = new List<string>();
        void Walk(Drawing d)
        {
            if (d is DrawingGroup group)
                foreach (var child in group.Children) Walk(child);
            else if (d is GlyphRunDrawing glyphs && glyphs.GlyphRun.Characters is { } characters)
                texts.Add(new string(characters.ToArray()));
        }
        Walk(drawing);
        return texts;
    }

    /// <summary>Runs <paramref name="body"/> on the calling thread under pt-BR and restores the culture after.</summary>
    private static T UnderPortuguese<T>(Func<T> body)
    {
        var saved = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("pt-BR");
        try { return body(); }
        finally { CultureInfo.CurrentCulture = saved; }
    }

    private static List<BoxPlotRun> Runs(params double[] values) =>
        values.Select((v, i) => new BoxPlotRun { RunName = $"run{i}", Value = v, Color = Colors.SteelBlue }).ToList();

    [Fact]
    public void ASavedBoxPlotUnderPtBrGroupsThousandsWithCommas()
    {
        var texts = Sta.Run(() => UnderPortuguese(() =>
        {
            var plot = new IdentificationBoxPlot
            {
                Categories = new[]
                {
                    new BoxPlotCategory { Key = "1", Label = "Plate 1", Boxes = new[] { new BoxPlotBox { Label = "Plate 1", Color = Colors.SteelBlue, Runs = Runs(11000, 18000, 24000) } } },
                    new BoxPlotCategory { Key = "2", Label = "Plate 2", Boxes = new[] { new BoxPlotBox { Label = "Plate 2", Color = Colors.Orange, Runs = Runs(9000, 15000, 21000, 23000) } } },
                },
            };
            return Texts(plot.RenderToDrawing());
        }));

        Assert.Contains(texts, t => InvariantThousands.IsMatch(t));
        Assert.DoesNotContain(texts, t => DotThousands.IsMatch(t));
        Assert.Contains("n=3", texts);
        Assert.Contains("n=4", texts);
    }

    [Fact]
    public void ASavedBarChartUnderPtBrGroupsThousandsWithCommas()
    {
        var texts = Sta.Run(() => UnderPortuguese(() =>
        {
            var chart = new RunBarChart
            {
                Groups = new[]
                {
                    new RunBarGroup
                    {
                        Key = "1", Label = "Plate 1",
                        Bars = new[] { 12000, 18000, 24000 }.Select((v, i) => new RunBar { RunName = $"run{i}", Total = v, Kept = v, Color = Colors.SteelBlue }).ToList(),
                    },
                },
            };
            return Texts(chart.RenderToDrawing());
        }));

        Assert.Contains(texts, t => InvariantThousands.IsMatch(t));
        Assert.DoesNotContain(texts, t => DotThousands.IsMatch(t));
        Assert.Contains("n=3", texts);
    }
}
