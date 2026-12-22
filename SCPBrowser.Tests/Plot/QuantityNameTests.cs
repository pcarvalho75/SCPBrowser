namespace SCPBrowser.Tests.Plot;

/// <summary>
/// The summed precursor quantity has one name wherever a person reads it: the plate summary, the point under the
/// mouse, the guide, and the refusal when two files of a project share a run.
/// </summary>
public sealed class QuantityNameTests
{
    private static string Source(string relative)
    {
        string root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "SCPBrowser.sln")))
            root = Path.GetDirectoryName(root) ?? throw new DirectoryNotFoundException("SCPBrowser.sln not found above the tests.");
        return File.ReadAllText(Path.Combine(root, relative));
    }

    [Fact]
    public void TheSummedPrecursorQuantityKeepsItsName()
    {
        string plate = Source(Path.Combine("SCPBrowser", "Controls", "PlateBrowserControl.xaml"));
        Assert.Contains("Summed Precursor Quantity: ", plate);
        Assert.DoesNotContain("Total TIC", plate);

        string tip = Source(Path.Combine("SCPBrowser", "ScatterPlotControl.xaml.cs"));
        Assert.Contains("{SummedSignal.PrecursorName}: {point.TicValue:E2}", tip);
        Assert.Equal("Summed Precursor Quantity", SCPBrowser.Services.SummedSignal.PrecursorName);
        Assert.DoesNotContain("TIC: {point.TicValue", tip);

        string guide = Source(Path.Combine("SCPBrowser", "Help", "SCPBrowserHelp.html"));
        Assert.DoesNotContain("ion current", guide, StringComparison.OrdinalIgnoreCase);

        string merge = Source(Path.Combine("SCPBrowser", "Services", "ProteomicsMerge.cs"));
        Assert.Contains("summed precursor quantity", merge, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("TIC", merge);
    }
}
