using System.Reflection;
using System.Windows.Media;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Load;

/// <summary>
/// The colours the Explorer gives the classes of a marker classification: one distinct colour per class for up to 30
/// classes, never yellow, "Unassigned" in its own grey and "Undetermined" (cells under the confidence threshold) in
/// another.
/// </summary>
public sealed class MarkerClassColourTests
{
    private static readonly Color UnassignedGrey = Color.FromRgb(0xc8, 0xc8, 0xc8);
    private static readonly Color UndeterminedGrey = Color.FromRgb(180, 180, 180);

    /// <summary>The colour map the window builds after a marker classification, for these predicted class names.</summary>
    private static Dictionary<string, Color> ColourMap(IEnumerable<string> classes) => Sta.Run(() =>
    {
        var predictions = classes.Select((c, i) => (run: $"run{i:D3}", c))
            .ToDictionary(p => p.run, p => new CellTypePredictionResult { TopCellType = p.c });
        MethodInfo build = typeof(MainWindow).GetMethod("BuildMarkerCellTypeColorMap",
            BindingFlags.Static | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("MainWindow.BuildMarkerCellTypeColorMap not found.");
        return (Dictionary<string, Color>)build.Invoke(null, [predictions])!;
    });

    private static string[] Classes(int count) => Enumerable.Range(1, count).Select(i => $"Class {i:D2}").ToArray();

    /// <summary>Hue in degrees (0 to 360) and saturation (0 to 1) of a colour.</summary>
    private static (double hue, double saturation) HueAndSaturation(Color c)
    {
        double r = c.R / 255.0, g = c.G / 255.0, b = c.B / 255.0;
        double max = Math.Max(r, Math.Max(g, b)), min = Math.Min(r, Math.Min(g, b)), delta = max - min;
        double saturation = max == 0 ? 0 : delta / max;
        if (delta == 0) return (0, saturation);
        double hue = max == r ? 60 * (((g - b) / delta) % 6) : max == g ? 60 * ((b - r) / delta + 2) : 60 * ((r - g) / delta + 4);
        return (hue < 0 ? hue + 360 : hue, saturation);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(5)]
    [InlineData(10)]
    [InlineData(11)]
    [InlineData(20)]
    [InlineData(30)]
    public void EveryClassGetsItsOwnColourAndNoneIsYellowOrGrey(int count)
    {
        string[] classes = Classes(count);
        Dictionary<string, Color> map = ColourMap(classes);

        // Every class, plus Undetermined, each in its own colour.
        Assert.Equal(count + 1, map.Count);
        Assert.Equal(count + 1, map.Values.Distinct().Count());
        Assert.Equal(UndeterminedGrey, map["Undetermined"]);
        foreach (string cls in classes)
        {
            Color colour = map[cls];
            Assert.NotEqual(UnassignedGrey, colour);
            var (hue, saturation) = HueAndSaturation(colour);
            Assert.True(saturation > 0.2, $"{cls} is drawn in a grey ({colour}).");
            Assert.False(hue > 41 && hue < 79, $"{cls} is drawn in yellow ({colour}, hue {hue:F0}).");
        }
    }

    [Theory]
    [InlineData(11)]
    [InlineData(30)]
    public void UnassignedKeepsItsGreyBesideTheOtherClasses(int count)
    {
        Dictionary<string, Color> map = ColourMap(Classes(count).Append("Unassigned"));

        Assert.Equal(UnassignedGrey, map["Unassigned"]);
        Assert.Equal(UndeterminedGrey, map["Undetermined"]);
        Assert.Equal(count + 2, map.Values.Distinct().Count());
    }

    [Fact]
    public void ClassesKeepTheirColourWhateverOrderTheCellsComeIn()
    {
        string[] classes = Classes(12);
        Dictionary<string, Color> forward = ColourMap(classes);
        Dictionary<string, Color> backward = ColourMap(classes.Reverse());

        foreach (string cls in classes)
            Assert.Equal(forward[cls], backward[cls]);
    }
}
