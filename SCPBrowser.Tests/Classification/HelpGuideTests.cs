using System.Globalization;
using System.Reflection;
using System.Text.RegularExpressions;
using SCPBrowser.Services;

namespace SCPBrowser.Tests.Classification;

/// <summary>
/// The user guide's sections on cell-type classification and its validation, as Help, User Guide opens them: the file
/// that ships next to the program, the two sections reached from the contents, every in-page link landing on its target,
/// every element closed in order, no long dash, and the numbers the text states equal to the program's own.
/// </summary>
public class HelpGuideTests
{
    /// <summary>The guide as it ships: copied next to the program by the build, where Help, User Guide opens it.</summary>
    private static string Guide() => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Help", "SCPBrowserHelp.html"));

    /// <summary>The two sections: from the classification heading to the comment that opens the section after validation.</summary>
    private static string Sections(string html)
    {
        int start = html.IndexOf("<h2 id=\"classification\">", StringComparison.Ordinal);
        int validation = html.IndexOf("<h2 id=\"validation\">", StringComparison.Ordinal);
        Assert.True(start >= 0 && validation > start);
        int end = html.IndexOf("<!--", validation, StringComparison.Ordinal);
        return html[start..(end < 0 ? html.Length : end)];
    }

    /// <summary>The sections' text as a reader sees it: tags removed, white space collapsed, entities decoded.</summary>
    private static string Text(string html) =>
        System.Net.WebUtility.HtmlDecode(Regex.Replace(Regex.Replace(html, "<[^>]+>", " "), @"\s+", " "));

    [Fact]
    public void TheGuideShipsWithTheProgramAndTheContentsReachBothSections()
    {
        string html = Guide();

        Assert.Contains("<a href=\"#classification\">", html);
        Assert.Contains("<a href=\"#validation\">", html);
        var ids = Regex.Matches(html, "id=\"([^\"]+)\"").Select(m => m.Groups[1].Value).ToHashSet(StringComparer.Ordinal);
        foreach (Match link in Regex.Matches(html, "href=\"#([^\"]+)\""))
            Assert.Contains(link.Groups[1].Value, ids);
    }

    [Fact]
    public void EveryElementOfTheTwoSectionsIsClosedInOrder()
    {
        string sections = Sections(Guide());
        string[] empty = ["br", "hr", "img", "meta", "link", "input", "col", "wbr"];
        var open = new Stack<string>();
        foreach (Match tag in Regex.Matches(sections, @"<(/?)([a-zA-Z][a-zA-Z0-9]*)\b[^>]*?(/?)>"))
        {
            string name = tag.Groups[2].Value.ToLowerInvariant();
            if (empty.Contains(name) || tag.Groups[3].Value == "/") continue;
            if (tag.Groups[1].Value.Length == 0) { open.Push(name); continue; }
            Assert.True(open.Count > 0, $"</{name}> closes nothing");
            Assert.Equal(name, open.Pop());
        }
        Assert.Empty(open);
    }

    [Fact]
    public void TheGuideNamesTheScaleAndCohortOfEachReportedResult()
    {
        string html = Guide();
        string text = Text(Sections(html));

        Assert.Contains("equivalent to checking Show cells unlike the reference as Unassigned", text);
        Assert.Contains("9 of 79 held-out cells that had a class label", text);
        Assert.Contains("The other 11 of the 90 held-out cells were Unassigned", text);
        Assert.Contains("1 of 90 cells scored against a reference they contributed to", text);
        Assert.Contains("confidence is the margin percentile", text);
        Assert.Contains("marker-panel scores. Profile uses the project's separate margin-percentile threshold", Text(html));
        Assert.DoesNotContain("classifier method (QScore or Standard)", Text(html));
    }

    [Fact]
    public void TheGuideSaysACellUnlikeTheReferenceKeepsItsClassUnlessTheSettingShowsItAsUnassigned()
    {
        string text = Text(Sections(Guide()));

        Assert.Contains("A marked cell keeps its called class and is marked unlike the reference", text);
        Assert.Contains("whatever the cause", text);
        Assert.Contains("UnlikeReference column", text);
        Assert.Contains("Show cells unlike the reference as Unassigned", text);
        Assert.Contains("off by default, shows marked cells as Unassigned instead", text);
        Assert.Contains("Turn it on when the sample may hold cell types the reference does not", text);
        // Keep the tested cohorts and the hand-prepared cells' unknown truth explicit.
        Assert.Contains("GroundTruth2 has one plate and one date", text);
        Assert.Contains("898 of 9,000 held-out predictions (10.0%) across 100 random half-splits", text);
        Assert.Contains("24 of 45 shallower cells (53%)", text);
        Assert.Contains("2 of 45 deeper cells (4%)", text);
        Assert.Contains("5 of 6 hand-prepared cells", text);
        Assert.Contains("The flagged benchmark cells had correct best-class labels", text);
        Assert.Contains("Their true class is unconfirmed", text);
        // Where the setting is, the hover line in a form true for every n, and the advice the depth result gives.
        Assert.Contains("in the Explorer's confidence panel beside the slider", text);
        Assert.Contains("ranks r of N among the reference's own class cells", text);
        Assert.DoesNotContain("than any of them", text);
        Assert.Contains("Check that the reference covers the measurement depths of the cells to be classified", text);
        Assert.DoesNotContain("10% for a reference drawn across depths", text);
    }

    [Fact]
    public void TheGuideClaimsTheLedgerSumOnlyForCompleteStoredEvidenceAsTheLedgerDoes()
    {
        string text = Text(Sections(Guide()));

        Assert.Contains("For a result stored with its complete evidence it is the sum of the lines above", text);
        Assert.Contains("the last line starts with \"incomplete:\" and says what is missing", text);
        Assert.DoesNotContain("always add up", text);

        // As the ledger does: a Profile result whose stored margin the stored lines do not reach (saved before marker
        // lines were kept) ends with an "incomplete:" line and no sum; one whose lines reach it ends with the sum.
        CellTypePredictionResult Result(double storedMargin) => new()
        {
            TopCellType = "H1975",
            ScorerMethod = ClassifierMethods.Profile,
            DecisionMargin = storedMargin,
            Scores = new Dictionary<string, CellTypeScore>
            {
                ["H1975"] = new CellTypeScore { SpearmanCorrelation = 0.939 },
                ["R67"] = new CellTypeScore { SpearmanCorrelation = 0.885 },
            },
        };
        var incomplete = EvidenceLedger.For(Result(0.048))!;
        Assert.False(incomplete.IsComplete);
        Assert.Contains("incomplete:", incomplete.OneLine());
        Assert.DoesNotContain("decision margin +", incomplete.OneLine());
        var complete = EvidenceLedger.For(Result(0.939 - 0.885))!;
        Assert.True(complete.IsComplete);
        Assert.Contains("decision margin +0.054000", complete.OneLine());
    }

    [Fact]
    public void TheSectionsStateWhatTheProgramDoesInItsOwnNumbers()
    {
        string sections = Sections(Guide());
        string text = Text(sections);

        Assert.DoesNotContain('\u2014', sections);
        Assert.DoesNotContain('\u2013', sections);
        // What the guide said of the program before: gone.
        Assert.DoesNotContain("(default)", text);
        Assert.DoesNotContain("These act as multiplicative adjustments on the scores", text);
        Assert.DoesNotContain("the classifier cannot answer", text);

        // A new project uses Profile; a project keeps the method its classifications were made with.
        Assert.Contains("A new project uses the Profile method", text);
        Assert.Contains("keeps the method that produced them", text);

        // The three methods the selector lists.
        Assert.Equal(3, ClassifierMethods.All.Count);
        foreach (string method in new[] { "Profile", "QScore", "Standard" })
            Assert.Contains($"<b>{method}</b>", sections);

        // The share threshold's default is the program's setting; the margin-percentile threshold is off.
        var property = typeof(MainWindow).Assembly.GetType("SCPBrowser.Settings")!.GetProperty("ClassificationConfidenceThreshold")!;
        var attribute = property.GetCustomAttributes().Single(a => a.GetType().Name == "DefaultSettingValueAttribute");
        double share = double.Parse((string)attribute.GetType().GetProperty("Value")!.GetValue(attribute)!, CultureInfo.InvariantCulture);
        Assert.Contains($"The default is {share * 100:0}%", text);
        Assert.Equal(0.0, ConfidenceThresholds.DefaultPercentile);
        Assert.Contains("off (0) by default", text);
        Assert.Contains(ConfidenceThresholds.Caption(true).TrimEnd(':'), text);
        Assert.Contains(ConfidenceThresholds.Caption(false).TrimEnd(':'), text);
        Assert.Contains("the slider is off and reads Unavailable", text);

        // The not-in-reference rate as the reference's scale computes it.
        Assert.Contains("1/(n + 1) for fewer than 99 held-out correlations, 0.01 from 99 on", text);
        Assert.Contains("The cutoff is a nominal level for comparable cells of that class", text);
        Assert.Contains("can occur for a known class and does not establish that the true type is absent", text);
        Assert.DoesNotContain("probably of a type the reference does not hold", text);
        static double Rate(int n)
        {
            var cells = Enumerable.Range(0, n).SelectMany(i => new[]
            {
                new HeldOutCell($"a{i}", "A", 0.1, 0.9, "A"),
                new HeldOutCell($"b{i}", "B", 0.1, 0.9, "B"),
            });
            return ReferenceScale.FromHeldOut(cells).NotInReferenceAlpha("A");
        }
        Assert.Equal(1.0 / 18, Rate(17), 12);
        Assert.Equal(1.0 / 99, Rate(98), 12);
        Assert.Equal(0.01, Rate(99), 12);
        Assert.Equal(0.01, Rate(150), 12);
    }
}
