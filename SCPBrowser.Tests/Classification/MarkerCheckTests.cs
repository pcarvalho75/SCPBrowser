using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using SCPBrowser.Controls;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using Xunit.Abstractions;

namespace SCPBrowser.Tests.Classification;

/// <summary>
/// The reference browser holds each key marker against the loaded reference: its level and detection in every class,
/// and a flag when the reference does not place it highest in the class it is declared for, or does not hold it.
/// </summary>
public class MarkerCheckTests(ITestOutputHelper output)
{
    /// <summary>Three classes; GENE0001 is highest in X, GENE0002 ties between X and Y, GENE0003 is absent from Z.</summary>
    private static TranscriptomicDatabase Reference()
    {
        var levels = new Dictionary<string, double[]>
        {
            ["GENE0001"] = [9.0, 4.0, 2.0],
            ["GENE0002"] = [6.0, 6.0, 1.0],
            ["GENE0003"] = [3.0, 5.0, 0.0],
            ["GENE0004"] = [7.0, 7.5, 8.0],
        };
        var db = new TranscriptomicDatabase { DetectionScale = DetectionScale.Percent };
        string[] classes = ["X", "Y", "Z"];
        for (int c = 0; c < classes.Length; c++)
        {
            var profile = new CellTypeProfile { CellType = classes[c], CellCount = 10 };
            foreach (var (gene, perClass) in levels)
            {
                if (perClass[c] <= 0) continue;
                profile.MedianExpression[gene] = perClass[c];
                profile.MeanExpression[gene] = perClass[c];
                profile.PercentExpressing[gene] = 40.0 + 10 * c;
            }
            db.CellTypeProfiles[classes[c]] = profile;
            db.CellTypeMetadata[classes[c]] = new CellTypeMetadata { CellType = classes[c], CellCount = 10, GenesExpressed = profile.MedianExpression.Count };
        }
        return db;
    }

    [Fact]
    public void AMarkerHighestInItsClassReadsHighestAndIsNotFlagged()
    {
        var check = MarkerCheck.Check(Reference(), "X", "GENE0001");

        Assert.Equal("highest of 3", check.Summary);
        Assert.False(check.IsFlagged);
        Assert.Equal(["X", "Y", "Z"], check.Classes.Select(c => c.Class));
        Assert.Equal([9.0, 4.0, 2.0], check.Classes.Select(c => c.Level));
        Assert.Equal([0.4, 0.5, 0.6], check.Classes.Select(c => c.Detection));   // stored in percent, shown as shares
    }

    [Fact]
    public void AMarkerDeclaredForAnotherClassIsFlaggedWithItsPlaceAndTheClassWhereItIsHighest()
    {
        var check = MarkerCheck.Check(Reference(), "Z", "GENE0001");

        Assert.True(check.IsFlagged);
        Assert.Equal(3, check.Rank);
        Assert.Equal("3rd highest of 3, highest in X", check.Summary);
    }

    [Fact]
    public void ATieIsFlaggedAndAGeneNoClassExpressesIsAbsent()
    {
        var tie = MarkerCheck.Check(Reference(), "Y", "GENE0002");
        Assert.True(tie.IsFlagged);
        Assert.Equal("highest of 3, tied with X", tie.Summary);

        var absent = MarkerCheck.Check(Reference(), "X", "NOTAGENE");
        Assert.Equal(MarkerCheckOutcome.AbsentFromReference, absent.Outcome);
        Assert.Equal("not in the reference", absent.Summary);

        // A class whose profile lacks the gene has level 0: GENE0003 declared for Z is last.
        var lacking = MarkerCheck.Check(Reference(), "Z", "GENE0003");
        Assert.Equal(0.0, lacking.Classes.Single(c => c.Class == "Z").Level);
        Assert.Equal("3rd highest of 3, highest in Y", lacking.Summary);
    }

    [Fact]
    public void AMarkerExpectedLowIsJudgedFromTheBottom()
    {
        Assert.Equal("lowest of 3", MarkerCheck.Check(Reference(), "X", "GENE0004", MarkerDirection.Low).Summary);
        Assert.True(MarkerCheck.Check(Reference(), "Z", "GENE0004", MarkerDirection.Low).IsFlagged);
    }

    [DataFact]
    public void OnTheGroundTruth2ReferenceVimReadsHighestOfFiveForR67AndIsFlaggedForH1975()
    {
        var data = GroundTruth2.Data;
        var labels = data.BiologicalConditionPerFile.Where(kv => GroundTruth2.Classes.Contains(kv.Value)).ToDictionary(kv => kv.Key, kv => kv.Value);
        var reference = TranscriptomicDatabase.FromParsed(new ReferenceDataService().BuildProteomicReference(data, labels));

        var forR67 = MarkerCheck.Check(reference, "R67", "VIM");
        var forH1975 = MarkerCheck.Check(reference, "H1975", "VIM");

        output.WriteLine($"VIM for R67: {forR67.Summary}; " + string.Join(", ", forR67.Classes.Select(c => $"{c.Class} {c.Level:0.00} ({c.Detection:P0})")));
        output.WriteLine($"VIM for H1975: {forH1975.Summary}");
        Assert.Equal("highest of 5", forR67.Summary);
        Assert.False(forR67.IsFlagged);
        Assert.True(forH1975.IsFlagged);
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) yield return match;
            foreach (var deeper in Descendants<T>(child)) yield return deeper;
        }
    }

    /// <summary>The marker lines the details panel shows, as "gene: verdict".</summary>
    private static List<string> CheckLines(OmicBrowserControl browser)
    {
        var panel = (StackPanel)browser.FindName("CellTypeDetailsPanel");
        panel.UpdateLayout();
        return Descendants<TextBlock>(panel).Where(t => t.Tag is MarkerCheckResult)
                                            .Select(t => string.Concat(t.Inlines.OfType<System.Windows.Documents.Run>().Select(r => r.Text)))
                                            .ToList();
    }

    [Fact]
    public async Task TheBrowserListsTheCheckOfEachKeyMarkerAndFollowsAnEdit()
    {
        string path = await TestProjects.CreateWithReferenceAsync(Reference());

        await Sta.RunAsync(async () =>
        {
            var browser = new OmicBrowserControl();
            browser.Measure(new Size(1000, 800));
            browser.Arrange(new Rect(0, 0, 1000, 800));
            browser.SetKeyMarkers(new Dictionary<string, HashSet<string>> { ["Z"] = ["GENE0001"] });
            await browser.LoadDataAsync(path);
            var list = (ListBox)browser.FindName("CellTypeListBox");
            list.SelectedItem = ((IEnumerable<CellTypeMetadata>)list.ItemsSource).Single(m => m.CellType == "Z");

            Assert.Equal(["GENE0001: 3rd highest of 3, highest in X"], CheckLines(browser));

            // Clicking a gene of the list makes it a key marker: its check appears at once.
            var panel = (StackPanel)browser.FindName("CellTypeDetailsPanel");
            var gene = Descendants<Border>(panel).First(b => b.Tag is string g && g == "GENE0004");
            gene.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left) { RoutedEvent = UIElement.MouseLeftButtonUpEvent });

            Assert.Equal(["GENE0001: 3rd highest of 3, highest in X", "GENE0004: highest of 3"], CheckLines(browser));
        });
    }
}
