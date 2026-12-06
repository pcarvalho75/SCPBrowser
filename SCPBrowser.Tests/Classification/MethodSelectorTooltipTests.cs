using System.Reflection;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using SCPBrowser.Controls;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Classification;

/// <summary>
/// The classification method selector's tooltip says of the Profile method what the program does and what the user
/// guide says: priors do not apply to it yet, and it has a confidence threshold of its own, on the margin percentile,
/// off by default.
/// </summary>
public class MethodSelectorTooltipTests
{
    [Fact]
    public async Task TheSelectorSaysWhatTheGuideSaysOfTheProfileThresholdAndPriors()
    {
        string path = await TestProjects.CreateWithReferenceAsync(
            TestProjects.Reference(Enumerable.Range(0, 20).Select(TestProjects.Gene).ToList(), ["C0", "C1"]));

        // The selector is built in the detail panel when a cell type is clicked.
        string tooltip = await Sta.RunAsync(async () =>
        {
            var browser = new OmicBrowserControl();
            browser.Measure(new Size(1000, 800));
            browser.Arrange(new Rect(0, 0, 1000, 800));
            await browser.LoadDataAsync(path);
            var list = (ListBox)browser.FindName("CellTypeListBox");
            list.SelectedItem = ((IEnumerable<CellTypeMetadata>)list.ItemsSource).First();
            var selector = (ComboBox)typeof(OmicBrowserControl)
                .GetField("_methodSelector", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(browser)!;
            return (string)selector.ToolTip;
        });
        SqlitePools.Release(path);
        string profile = tooltip.Split('\n')[0];

        // As the program does it: the threshold's own scale, its slider's caption and its default.
        Assert.StartsWith("Profile:", profile);
        Assert.Contains("Priors do not apply to it yet", profile);
        Assert.Contains("It has a confidence threshold of its own, on the margin percentile", profile);
        Assert.Contains(ConfidenceThresholds.Caption(percentile: true).TrimEnd(':'), profile);
        Assert.Equal(0.0, ConfidenceThresholds.DefaultPercentile);
        Assert.Contains("off (0) by default", profile);
        Assert.DoesNotContain("until", profile);

        // As the guide says it.
        string html = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Help", "SCPBrowserHelp.html"));
        string guide = Regex.Replace(Regex.Replace(html, "<[^>]+>", " "), @"\s+", " ");
        Assert.Contains("a threshold of its own, saved with the project and off (0) by default", guide);
        Assert.Contains("Priors do not apply to the Profile method yet; the method selector's tooltip says so", guide);
    }
}
