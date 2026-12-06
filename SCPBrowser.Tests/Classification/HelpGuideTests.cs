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
        Assert.Contains("1/(n + 1) for fewer than 99 reference cells in the class, 0.01 from 99 on", text);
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
