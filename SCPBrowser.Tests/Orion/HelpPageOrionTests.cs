using System.Text.RegularExpressions;
using System.Windows.Controls;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Orion;

/// <summary>
/// The user guide puts Orion first: its import section describes Orion results before DIA-NN reports, it names the
/// things the program shows with the program's own words (the menu item, the picker's first filter, the Parallax box,
/// the protein-value label, Get Orion), and no long dash is left in it.
/// </summary>
public sealed class HelpPageOrionTests
{
    private static string GuideHtml() => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Help", "SCPBrowserHelp.html"));

    private static string GuideText() =>
        System.Net.WebUtility.HtmlDecode(Regex.Replace(Regex.Replace(GuideHtml(), "<[^>]+>", " "), @"\s+", " "));

    [Fact]
    public void TheGuideHasNoLongDash()
    {
        string html = GuideHtml();
        Assert.DoesNotContain('\u2014', html);
        Assert.DoesNotContain('\u2013', html);
    }

    [Fact]
    public void TheImportSectionDescribesOrionBeforeDiann()
    {
        string html = GuideHtml();
        int orion = html.IndexOf("<h3>Orion results</h3>", StringComparison.Ordinal);
        int diann = html.IndexOf("<h3>DIA-NN reports</h3>", StringComparison.Ordinal);
        Assert.True(orion > 0 && diann > orion, "The Orion section does not come before the DIA-NN one.");
        Assert.DoesNotContain("<h3>DIA-NN parquet</h3>", html);
    }

    [Fact]
    public void TheGuideNamesWhatTheProgramShows()
    {
        string guide = GuideText();
        var (menuItem, parallaxBox) = Sta.Run(() =>
        {
            var window = new MainWindow();
            var dialog = new ImportParquetDialog(new ParquetDataService(), new PlateService(Path.Combine(TestData.NewScratchFolder("help-names"), "p.db")),
                TestData.NewScratchFolder("help-names-folder"));
            try
            {
                string item = ((string)((MenuItem)window.FindName("ImportParquetMenuItem")).Header).Replace("_", "");
                string box = (string)((CheckBox)dialog.FindName("ExcludeParallaxCheckBox")).Content;
                return (item, box);
            }
            finally
            {
                dialog.Close();
                window.Close();
            }
        });
        string firstFilter = ImportParquetDialog.NewFilePicker().Filter.Split('|')[0];

        Assert.Contains($"Import ▸ {menuItem.TrimEnd('.')}", guide);
        Assert.Contains(firstFilter.Replace(" (*.orn)", "", StringComparison.Ordinal) + " ( *.orn )", guide);
        Assert.Contains(parallaxBox, guide);
        Assert.Contains("Protein values: Orion protein-group quantity", guide);
        Assert.Contains(OrionSearches.SeparateSearchesNote, guide);
        Assert.Contains("Get Orion", guide);
        Assert.Contains("Open Orion", guide);
        Assert.Contains("Get Orion / Open Orion", guide);
    }
}
