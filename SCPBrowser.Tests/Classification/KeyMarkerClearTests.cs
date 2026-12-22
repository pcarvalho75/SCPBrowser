using System.Reflection;
using System.Windows.Controls;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Classification;

/// <summary>Clearing the key markers of the cell type shown asks first and leaves those of the other types alone.</summary>
public class KeyMarkerClearTests
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    private static T Field<T>(OmicBrowserControl browser, string name) => (T)typeof(OmicBrowserControl).GetField(name, Private)!.GetValue(browser)!;

    private static async Task<(OmicBrowserControl Browser, string Project)> OpenAsync()
    {
        string project = await TestProjects.CreateWithReferenceAsync(TestProjects.Reference(["GENE1", "GENE2"]));
        var browser = new OmicBrowserControl();
        await browser.LoadDataAsync(project);
        var list = (ListBox)browser.FindName("CellTypeListBox");
        list.SelectedItem = list.Items.Cast<CellTypeMetadata>().Single(m => m.CellType == "A");
        return (browser, project);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]   // in a test every question is answered with its default button, which here is No
    public async Task ClearingTheMarkersOfATypeAsksAndTouchesNoOther(bool confirmed)
    {
        var (question, left, other, count) = await Sta.RunAsync(async () =>
        {
            var (browser, project) = await OpenAsync();
            var markers = Field<Dictionary<string, HashSet<string>>>(browser, "_keyMarkers");
            string gene = Field<CellTypeProfile>(browser, "_currentProfile").MedianExpression.Keys.First();
            markers["A"] = new(GeneNameUtility.Comparer) { gene };
            markers["B"] = new(GeneNameUtility.Comparer) { gene };
            using var said = TestMessages.Start();
            object?[] mouse = [browser, null];
            (typeof(OmicBrowserControl).GetMethod("ClearMarkersOfType_Click", Private) ?? typeof(OmicBrowserControl).GetMethod("ClearAllMarkers_Click", Private))!.Invoke(browser, mouse);
            if (confirmed)
                typeof(OmicBrowserControl).GetMethod("ClearMarkersOfType", Private)?.Invoke(browser, null);
            await browser.SettingsSaved;
            SqlitePools.Release(project);
            string text = string.Join(" ", ScreenText.Of((StackPanel)browser.FindName("CellTypeDetailsPanel")));
            return (string.Join("\n", said.Select(m => m.Text)), markers["A"].Count, markers["B"].Count, text);
        });

        Assert.StartsWith("Clear the 1 key marker of A?", question);
        Assert.Equal((confirmed ? 0 : 1, 1), (left, other));
        Assert.DoesNotContain("marker(s)", count);
        Assert.Contains("Clear the markers of this cell type", count);
    }
}
