using System.Windows.Media;

namespace SCPBrowser.Tests.Classification;

/// <summary>
/// Cell types get colours that can be told apart: distinct for any number of types up to 30, never yellow (poor on a
/// white background) and never the grey used for "Undetermined".
/// </summary>
public class CellTypeColorTests
{
    private static readonly Color Undetermined = Color.FromRgb(180, 180, 180);

    [Fact]
    public async Task FifteenCellTypesGetFifteenDistinctColours()
    {
        var classes = Enumerable.Range(1, 15).Select(i => $"Type{i:D2}").ToList();
        string path = await TestProjects.CreateWithReferenceAsync(
            TestProjects.Reference(Enumerable.Range(0, 60).Select(TestProjects.Gene).ToList(), classes));
        var manager = new CellTypeClassificationManager();
        await manager.LoadDatabaseAsync(path);

        var map = manager.GenerateCellTypeColorMap();

        Assert.Equal(15, classes.Select(c => map[c]).Distinct().Count());
        Assert.Equal(Undetermined, map["Undetermined"]);
    }

    [Fact]
    public void ColoursAreDistinctNotYellowAndNotTheUndeterminedGreyForTwoToThirtyTypes()
    {
        for (int n = 2; n <= 30; n++)
        {
            var colours = CellTypeClassificationManager.CellTypePalette(n);

            Assert.Equal(n, colours.Count);
            Assert.Equal(n, colours.Distinct().Count());
            Assert.DoesNotContain(Undetermined, colours);
            foreach (var c in colours)
                Assert.False(IsYellow(c), $"{n} types: {c} is yellow");

            // Distinct is not enough on screen: every pair (and each colour against the grey) differs by a CIE76
            // distance of at least 12, well above the just-noticeable 2.3.
            var all = colours.Append(Undetermined).ToList();
            for (int i = 0; i < all.Count; i++)
                for (int j = i + 1; j < all.Count; j++)
                    Assert.True(DeltaE(all[i], all[j]) >= 12, $"{n} types: {all[i]} and {all[j]} are too close ({DeltaE(all[i], all[j]):F1})");
        }
    }

    [Fact]
    public void TheFirstColoursStayTheSameWhenMoreTypesAreAddedWithinTen()
    {
        // Up to ten types share one tier, so a colour depends on the count only through the hue spacing: the first
        // type is always the same red.
        Assert.All(Enumerable.Range(2, 29), n => Assert.Equal(CellTypeClassificationManager.CellTypePalette(2)[0], CellTypeClassificationManager.CellTypePalette(n)[0]));
    }

    private static bool IsYellow(Color c)
    {
        double r = c.R / 255.0, g = c.G / 255.0, b = c.B / 255.0;
        double max = Math.Max(r, Math.Max(g, b)), min = Math.Min(r, Math.Min(g, b));
        if (max - min < 0.2) return false;                     // grey-ish: no hue to speak of
        double hue = max == r ? 60 * (((g - b) / (max - min) + 6) % 6)
                   : max == g ? 60 * ((b - r) / (max - min) + 2)
                   : 60 * ((r - g) / (max - min) + 4);
        return hue > 40 && hue < 80;
    }

    private static double DeltaE(Color a, Color b)
    {
        var (l1, a1, b1) = Lab(a);
        var (l2, a2, b2) = Lab(b);
        return Math.Sqrt((l1 - l2) * (l1 - l2) + (a1 - a2) * (a1 - a2) + (b1 - b2) * (b1 - b2));
    }

    private static (double l, double a, double b) Lab(Color c)
    {
        static double Linear(byte u) { double v = u / 255.0; return v <= 0.04045 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4); }
        static double F(double t) => t > 0.008856 ? Math.Cbrt(t) : 7.787 * t + 16.0 / 116;
        double r = Linear(c.R), g = Linear(c.G), bl = Linear(c.B);
        double x = (0.4124 * r + 0.3576 * g + 0.1805 * bl) / 0.95047;
        double y = 0.2126 * r + 0.7152 * g + 0.0722 * bl;
        double z = (0.0193 * r + 0.1192 * g + 0.9505 * bl) / 1.08883;
        return (116 * F(y) - 16, 500 * (F(x) - F(y)), 200 * (F(y) - F(z)));
    }
}
