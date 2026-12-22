using System.Text.RegularExpressions;
using System.Windows.Controls;
using System.Windows.Documents;
using SCPBrowser.Controls;
using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Views;

/// <summary>
/// The sum of what a search quantified in a run has one name on every screen. It is no total ion current (the signal of
/// all ions in the scans), which no search result holds, so no screen calls it that.
/// </summary>
public class SummedSignalNameTests
{
    private static readonly Regex TotalIonCurrent = new(@"\bTIC\b|total ion current(?! of the raw file)", RegexOptions.IgnoreCase);

    [Fact]
    public void NoScreenCallsTheSummedQuantityATotalIonCurrent()
    {
        var texts = Sta.Run(() => new System.Windows.FrameworkElement[] { new PlateBrowserControl(), new PeptideTicControl(), new SelectedPointsGridControl() }
            .SelectMany(ScreenText.Of).Distinct().ToList());

        Assert.Empty(texts.Where(text => TotalIonCurrent.IsMatch(text)));
        Assert.Contains(texts, text => text.Contains(SummedSignal.PrecursorName));
        Assert.Contains(SummedSignal.PrecursorName, texts);
    }

    [Theory]
    [InlineData(false, "Summed Precursor Quantity", "Summed Precursor Quantity: ")]
    [InlineData(true, "Total Intensity", "Total Intensity: ")]
    public async Task ThePlateTabNamesItForTheKindOfDataLoaded(bool geneMatrix, string header, string label)
    {
        string project = Path.Combine(TestData.NewScratchFolder("signalname"), "project.db");
        await new ProjectDatabaseService(project).CreateProjectAsync("test project", "");
        int plate = await new PlateService(project).CreatePlateAsync(new PlateInfo { PlateName = "Plate 1" });
        await SyntheticReport.StoreImportAsync(project, "report.parquet", plate, new Dictionary<string, int> { ["r1"] = plate });
        SqlitePools.Release(project);
        var data = new ProteomicsData { RawFileNames = ["r1"], IsGeneMatrix = geneMatrix };

        PlateBrowserControl browser = await Sta.RunAsync(async () =>
        {
            var control = new PlateBrowserControl { LoadedDataSource = () => data };
            await control.LoadDataAsync(project);
            ((ListBox)control.FindName("PlateListBox")).SelectedIndex = 0;
            return control;
        });
        await ViewWait.UntilAsync(() => Sta.Run(() => ((DataGrid)browser.FindName("RawFilesGrid")).Items.Count) == 1, "the plate's runs");
        var (column, summary) = Sta.Run(() => (((DataGridColumn)browser.FindName("SignalColumn")).Header as string, ((Run)browser.FindName("SelectedPlateSignalLabel")).Text));
        SqlitePools.Release(project);

        Assert.Equal((header, label), (column, summary));
    }
}
