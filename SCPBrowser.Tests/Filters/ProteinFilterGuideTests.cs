using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using SCPBrowser.Services;

namespace SCPBrowser.Tests.Filters;

public sealed class ProteinFilterGuideTests
{
    [Fact]
    public void HelpLinksToTheDocumentedDefaultsAndOffValues()
    {
        string html = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Help", "SCPBrowserHelp.html"));
        const string link = "<a href=\"#protein-filters\">Protein filters</a>";
        Assert.Contains(link, Regex.Match(html, @"(?s)<nav>.*?</nav>").Value);
        Assert.Contains("<b>What's New</b>", html);

        var match = Regex.Match(html, @"(?s)<h3 id=""protein-filters"">Protein filters</h3>(.*?)(?=<h3>)");
        Assert.True(match.Success, "The Help link must point to the Protein filters section.");
        string text = WebUtility.HtmlDecode(Regex.Replace(Regex.Replace(match.Groups[1].Value, "<[^>]+>", " "), @"\s+", " "));
        var defaults = ProteinFilterValues.NewImportDefaults;
        var off = ProteinFilterValues.Off;

        foreach (string name in new[] { "Protein q-value", "Minimum peptides", "Minimum co-eluting fragments per identification" })
            Assert.Contains(name, text);
        Assert.Contains("The default is " + defaults.ProteinGroupQ.ToString(CultureInfo.InvariantCulture) + ".", text);
        Assert.Contains(FormattableString.Invariant($"Enter {off.ProteinGroupQ} to turn off the q-value filter."), text);
        Assert.Contains(FormattableString.Invariant($"The default is {defaults.MinimumPeptides}, which turns off the peptide minimum."), text);
        Assert.Contains(FormattableString.Invariant($"The default is {defaults.MinimumFragments}. Enter {off.MinimumFragments} to turn off the fragment filter."), text);
        Assert.Contains("DIA-NN reports a correlation score in Evidence", text);
        Assert.Contains("Orion files only", text);
        Assert.Contains("measured area above 0 over the extracted elution window", text);
        Assert.Contains("within the peak's half-height bounds", text);
        Assert.Contains("Rows with no measured fragment evidence pass the filter.", text);
        Assert.Contains("Rows retained from Parallax carry their first-pass value.", text);
        Assert.Contains("Earlier imports keep their existing settings and results.", text);
        Assert.Contains("Save PNG", text);
        Assert.Contains("300 DPI", text);
    }
}
