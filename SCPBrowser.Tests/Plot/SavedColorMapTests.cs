using System.Windows.Media;

namespace SCPBrowser.Tests.Plot;

/// <summary>
/// The legend colours a project saves ("CellTypeColors", "BioConditionColors", "PlateColors") are written and read by
/// one codec. Escaped keys and RGB values round-trip; the text a project already holds reads as it always did, with the
/// rules the Explorer's and the main window's former readers shared: an entry with no "=" or without six hexadecimal
/// digits is skipped, the last "=" ends the key, and a key given twice keeps its last colour.
/// </summary>
public sealed class SavedColorMapTests
{
    [Fact]
    public void EscapedKeysAndRgbValues_RoundTrip()
    {
        var map = new Dictionary<string, Color>
        {
            ["Neurons"] = Color.FromRgb(0x1F, 0x77, 0xB4),
            ["T cells, CD4+"] = Color.FromRgb(0, 0, 0),
            ["a=b"] = Color.FromRgb(0xFF, 0xFF, 0xFF),
            ["50% DMSO"] = Color.FromRgb(0x0A, 0xB0, 0x0C),
            ["Plate_1 / día 3"] = Color.FromRgb(1, 2, 3),
        };

        var read = ColorMapper.ParseSavedColors(ColorMapper.FormatSavedColors(map));

        Assert.Equal(map.OrderBy(kv => kv.Key, StringComparer.Ordinal), read.OrderBy(kv => kv.Key, StringComparer.Ordinal));
    }

    [Fact]
    public void TheSavedText_KeepsItsFormat()
    {
        var map = new Dictionary<string, Color>
        {
            ["A b"] = Color.FromRgb(0x0A, 0x0B, 0x0C),
            ["x=y,z"] = Color.FromRgb(0xFF, 0xFF, 0xFF),
        };

        Assert.Equal("A%20b=0A0B0C,x%3Dy%2Cz=FFFFFF", ColorMapper.FormatSavedColors(map));
        Assert.Equal(string.Empty, ColorMapper.FormatSavedColors(new Dictionary<string, Color>()));
        Assert.Equal(string.Empty, ColorMapper.FormatSavedColors(null));
    }

    [Fact]
    public void MalformedEntries_AreSkippedAndTheRestRead()
    {
        var read = ColorMapper.ParseSavedColors(
            "noequals,short=12345,long=0A0B0C0D,nothex=GG0000,ok=0a0B0c,a=b=010203,twice=010101,twice=020202,=030303");

        Assert.Equal(Color.FromRgb(0x0A, 0x0B, 0x0C), read["ok"]);
        Assert.Equal(Color.FromRgb(1, 2, 3), read["a=b"]);
        Assert.Equal(Color.FromRgb(2, 2, 2), read["twice"]);
        Assert.Equal(Color.FromRgb(3, 3, 3), read[""]);
        Assert.Equal(new[] { "", "a=b", "ok", "twice" }, read.Keys.OrderBy(k => k, StringComparer.Ordinal));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void NoText_ReadsAsNoMap(string? saved) => Assert.Empty(ColorMapper.ParseSavedColors(saved));
}
