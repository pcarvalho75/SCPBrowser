using System.Reflection;
using System.Windows.Controls;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Classification;

/// <summary>
/// Key markers in the Omic tab: a pasted list is split at spaces too, a gene the reference has is never called missing, a
/// gene row says in how many cell types the gene is expressed, and the tab says what the chosen method does with prior
/// weights.
/// </summary>
public class KeyMarkerPasteTests
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    /// <summary>Types A, B, C...: each expresses SHARED1 and SHARED2 and one gene of its own (ONLYA, ONLYB...).</summary>
    private static async Task<(OmicBrowserControl Browser, string Project)> OpenAsync(int types)
    {
        var reference = new TranscriptomicDatabase();
        for (int t = 0; t < types; t++)
        {
            string type = ((char)('A' + t)).ToString();
            var profile = new CellTypeProfile { CellType = type, CellCount = 10 };
            foreach (string gene in new[] { "SHARED1", "SHARED2", "ONLY" + type })
                (profile.MedianExpression[gene], profile.MeanExpression[gene], profile.PercentExpressing[gene]) = (5, 5, 0.9);
            reference.CellTypeProfiles[type] = profile;
            reference.CellTypeMetadata[type] = new CellTypeMetadata { CellType = type, CellCount = 10, GenesExpressed = 3 };
        }
        string project = await TestProjects.CreateWithReferenceAsync(reference);
        var browser = new OmicBrowserControl();
        await browser.LoadDataAsync(project);
        var list = (ListBox)browser.FindName("CellTypeListBox");
        list.SelectedItem = list.Items.Cast<CellTypeMetadata>().Single(m => m.CellType == "A");
        return (browser, project);
    }

    private static T Field<T>(OmicBrowserControl browser, string name) => (T)typeof(OmicBrowserControl).GetField(name, Private)!.GetValue(browser)!;

    private static string Paste(OmicBrowserControl browser, string text)
    {
        Field<TextBox>(browser, "_pasteTextBox").Text = text;
        typeof(OmicBrowserControl).GetMethod("PasteAddButton_Click", Private)!.Invoke(browser, [browser, null]);
        return Field<TextBlock>(browser, "_pasteResultText").Text;
    }

    [Fact]
    public async Task APastedListIsReadWholeAndSaysTheTruthOfEachGene()
    {
        var (said, markers, listed) = await Sta.RunAsync(async () =>
        {
            var (browser, project) = await OpenAsync(3);
            string result = Paste(browser, "shared1 SHARED2\nONLYB; NOTHERE");
            var rows = Field<StackPanel>(browser, "_markersListPanel").Children.OfType<Border>().Select(row => (string)row.Tag).ToList();
            SqlitePools.Release(project);
            return (result, browser.GetKeyMarkers()["A"].Order().ToList(), rows);
        });

        Assert.Equal(["ONLYB", "SHARED1", "SHARED2"], markers);
        Assert.Contains("Added 3: SHARED1, SHARED2, ONLYB", said);
        Assert.Contains("Not expressed in A: ONLYB", said);
        Assert.Contains("Not in the reference: NOTHERE", said);
        Assert.DoesNotContain("Not found in DB", said);
        Assert.Contains("ONLYB", listed);   // so that it can be taken back
    }

    [Theory]
    [InlineData(2)]
    [InlineData(4)]
    [InlineData(8)]
    public async Task AGeneRowSaysInHowManyTypesTheGeneIsExpressed(int types)
    {
        var (own, shared) = await Sta.RunAsync(async () =>
        {
            var (browser, project) = await OpenAsync(types);
            string Row(string gene) => string.Join(" ", ScreenText.Of((Border)typeof(OmicBrowserControl).GetMethod("CreateGeneRow", Private)!.Invoke(browser, [gene, 5.0, false])!));
            SqlitePools.Release(project);
            return (Row("ONLYA"), Row("SHARED1"));
        });

        Assert.Contains($"1 of {types} types", own);
        Assert.Contains($"{types} of {types} types", shared);
    }

    [Fact]
    public async Task TheTabSaysThatProfileCorrelationDoesNotUseThePriorWeights()
    {
        var (profile, qscore) = await Sta.RunAsync(async () =>
        {
            var (browser, project) = await OpenAsync(2);
            string Note() => string.Join(" ", ScreenText.Of((StackPanel)browser.FindName("CellTypeDetailsPanel")));
            browser.SetSelectedClassificationMethod(ClassifierMethods.Profile);
            string first = Note();
            browser.SetSelectedClassificationMethod(ClassifierMethods.QScore);
            SqlitePools.Release(project);
            return (first, Note());
        });

        Assert.Contains("not used by Profile correlation", profile);
        Assert.DoesNotContain("(auto-normalized)", profile);
        Assert.Contains("(auto-normalized)", qscore);
        Assert.DoesNotContain("not used by Profile correlation", qscore);
    }

    [Theory]
    [InlineData(ClassifierMethods.Profile, 0)]
    [InlineData(ClassifierMethods.QScore, 1)]
    public async Task ClosingAfterAPriorWeightChangeReclassifiesOnlyWithAMethodThatUsesIt(string method, int expected)
    {
        int asked = await Sta.RunAsync(async () =>
        {
            string project = Path.Combine(TestData.NewScratchFolder("priorclose"), "project.db");
            await new ProjectDatabaseService(project).CreateProjectAsync("test project", "");
            await new ProjectDatabaseService(project).SetSettingAsync("classification_method", method);
            var browser = new ProjectBrowser2();
            int requests = 0;
            browser.ReclassifyRequested += (_, _) => requests++;
            await browser.ShowWithDatabaseAsync(project);
            typeof(ProjectBrowser2).GetMethod("OmicBrowser_PriorWeightsChanged", Private)!.Invoke(browser, [browser, new PriorWeightsChangedEventArgs { CellType = "A", Weight = 2 }]);
            typeof(ProjectBrowser2).GetMethod("CloseButton_Click", Private)!.Invoke(browser, [browser, new System.Windows.RoutedEventArgs()]);
            SqlitePools.Release(project);
            return requests;
        });

        Assert.Equal(expected, asked);
    }
}
