using System.Globalization;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Classification;

/// <summary>
/// Looking at a prior weight does not change it: the box shows the weight in full, and leaving it with the text it was
/// given stores nothing and marks nothing as changed.
/// </summary>
public class PriorWeightBoxTests
{
    /// <summary>Opens the details of each type and leaves the box after <paramref name="edit"/>; the weight, the events and the last text.</summary>
    private static Task<(Dictionary<string, double> Weights, int Changes, string Text)> LeaveBoxAsync(
        Dictionary<string, double> weights, string type, Action<TextBox> edit, string culture = "en-US") => Sta.RunAsync(async () =>
    {
        var saved = CultureInfo.CurrentCulture;
        string project = await TestProjects.CreateWithReferenceAsync(TestProjects.Reference(["G1", "G2", "G3"]));
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
        try
        {
            var browser = new OmicBrowserControl();
            browser.SetPriorWeights(weights);
            await browser.LoadDataAsync(project);
            int changes = 0;
            browser.PriorWeightsChanged += (_, _) => changes++;
            var list = (ListBox)browser.FindName("CellTypeListBox");
            list.SelectedItem = list.Items.Cast<CellTypeMetadata>().Single(m => m.CellType == type);
            TextBox Box() => ((StackPanel)browser.FindName("CellTypeDetailsPanel")).Children.OfType<StackPanel>()
                .SelectMany(panel => panel.Children.OfType<TextBox>()).Single();
            var box = Box();
            edit(box);
            box.RaiseEvent(new RoutedEventArgs(UIElement.LostFocusEvent));
            return (browser.GetPriorWeights(), changes, Box().Text);
        }
        finally
        {
            CultureInfo.CurrentCulture = saved;
            SqlitePools.Release(project);
        }
    });

    [Theory]
    [InlineData(0.125, "en-US", "0.125")]
    [InlineData(0.004, "en-US", "0.004")]
    [InlineData(0.004, "pt-BR", "0,004")]
    [InlineData(2.0, "en-US", "2")]
    public async Task LeavingTheBoxUneditedKeepsTheWeight(double weight, string culture, string shown)
    {
        var after = await LeaveBoxAsync(new() { ["A"] = weight }, "A", _ => { }, culture);

        Assert.Equal(weight, after.Weights["A"]);
        Assert.Equal(0, after.Changes);
        Assert.Equal(shown, after.Text);
    }

    [Fact]
    public async Task ATypeWithoutAWeightGetsNoneByBeingLookedAt()
    {
        var after = await LeaveBoxAsync(new(), "A", _ => { });

        Assert.Empty(after.Weights);
        Assert.Equal(0, after.Changes);
        Assert.Equal("1", after.Text);
    }

    [Fact]
    public async Task AnEditIsStoredAsTypedAndTheSameWeightWrittenAnotherWayIsNoEdit()
    {
        var edited = await LeaveBoxAsync(new() { ["A"] = 0.5 }, "A", box => box.Text = "0.0625");
        Assert.Equal((0.0625, 1, "0.0625"), (edited.Weights["A"], edited.Changes, edited.Text));

        var same = await LeaveBoxAsync(new() { ["A"] = 0.5 }, "A", box => box.Text = "0.50");
        Assert.Equal((0.5, 0, "0.5"), (same.Weights["A"], same.Changes, same.Text));
    }
}
