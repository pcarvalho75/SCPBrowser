using System.Windows.Controls;
using Microsoft.Data.Sqlite;
using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Views;

/// <summary>
/// The plate counts of the plate bar and the Plate Data tab say what they count: the runs of each plate, wherever its
/// report was imported; the distinct counts and the identifications box plot say which identifications and runs they
/// include.
/// </summary>
public class PlateCountTests
{
    /// <summary>
    /// Two plates and one report whose five runs were split between them at import (three on the plate the report was
    /// imported under, two on the other). Returns the project path and the two plate ids.
    /// </summary>
    private static async Task<(string Project, int Plate1, int Plate2)> ReportSpanningTwoPlatesAsync()
    {
        string project = Path.Combine(TestData.NewScratchFolder("platecounts"), "project.db");
        await new ProjectDatabaseService(project).CreateProjectAsync("test project", "");
        var plates = new PlateService(project);
        int plate1 = await plates.CreatePlateAsync(new PlateInfo { PlateName = "Plate 1" });
        int plate2 = await plates.CreatePlateAsync(new PlateInfo { PlateName = "Plate 2" });
        await SyntheticReport.StoreImportAsync(project, "report.parquet", plate1, new Dictionary<string, int>
        {
            ["r1"] = plate1, ["r2"] = plate1, ["r3"] = plate1, ["r4"] = plate2, ["r5"] = plate2,
        });
        SqliteConnection.ClearAllPools();
        return (project, plate1, plate2);
    }

    [Fact]
    public async Task AReportSpanningTwoPlatesShowsEachPlatesOwnRunCountInThePlateBarAndPlateData()
    {
        var (project, plate1, plate2) = await ReportSpanningTwoPlatesAsync();

        var counts = await Sta.RunAsync(async () =>
        {
            var bar = new PlateFilterControl();
            await bar.LoadPlatesAsync(project);
            var barCounts = ((ItemsControl)bar.FindName("PlateButtonsControl")).Items.Cast<PlateFilterItem>()
                .ToDictionary(p => p.PlateId, p => p.FileCount);

            var browser = new PlateBrowserControl();
            await browser.LoadDataAsync(project);
            var listCounts = ((ListBox)browser.FindName("PlateListBox")).Items.Cast<PlateInfo>()
                .ToDictionary(p => p.PlateId, p => p.FileCount);
            return (barCounts, listCounts);
        });

        var expected = new Dictionary<int, int> { [plate1] = 3, [plate2] = 2 };
        Assert.Equal(expected, counts.barCounts);
        Assert.Equal(expected, counts.listCounts);
    }

    [Fact]
    public async Task TheSelectedPlateSummaryCountsThatPlatesRuns()
    {
        var (project, _, plate2) = await ReportSpanningTwoPlatesAsync();

        var browser = await Sta.RunAsync(async () =>
        {
            var control = new PlateBrowserControl();
            await control.LoadDataAsync(project);
            var list = (ListBox)control.FindName("PlateListBox");
            list.SelectedItem = list.Items.Cast<PlateInfo>().Single(p => p.PlateId == plate2);
            return control;
        });

        // Selecting a plate reads its runs asynchronously; wait for the summary to show them.
        string runs = "";
        for (int i = 0; i < 100 && runs != "2"; i++)
        {
            await Task.Delay(50);
            runs = Sta.Run(() => ((System.Windows.Documents.Run)browser.FindName("SelectedPlateRawFilesText")).Text);
        }
        Assert.Equal("2", runs);
    }

    [Fact]
    public async Task TheReaderRecordsTheQValueFilterItApplied()
    {
        string folder = TestData.NewScratchFolder("report");
        string withQ = Path.Combine(folder, "with-q.parquet");
        string withoutQ = Path.Combine(folder, "without-q.parquet");
        var rows = new List<ReportRow>
        {
            new("r1", "P1", "PEPTIDEA", 100),
            new("r1", "P2", "PEPTIDEB", 100, QValue: 0.05f),
            new("r2", "P1", "PEPTIDEA", 100),
        };
        await SyntheticReport.WriteAsync(withQ, rows);
        await SyntheticReport.WriteAsync(withoutQ, rows, withQValues: false);

        var reader = new ParquetDataService();
        var filtered = await reader.LoadParquetFileAsync(withQ, SyntheticReport.Mapping);
        var unfiltered = await reader.LoadParquetFileAsync(withoutQ, SyntheticReport.Mapping);

        // The row above 1% FDR is dropped, and the description says that is the filter.
        Assert.Equal(1, filtered.ProteinCountPerFile["r1"]);
        Assert.Equal("1% FDR: precursor and protein-group q-values at or below 0.01", filtered.IdentificationFilter);

        Assert.Equal(2, unfiltered.ProteinCountPerFile["r1"]);
        Assert.Equal("no q-value filter (the report has no q-value column)", unfiltered.IdentificationFilter);

        Assert.Equal("values as exported in the gene matrix", new ProteomicsData { IsGeneMatrix = true }.DescribeIdentifications());
    }

    [Fact]
    public async Task TwoReportsReadWithDifferentFiltersNameBoth()
    {
        string folder = TestData.NewScratchFolder("report");
        string withQ = Path.Combine(folder, "with-q.parquet");
        string withoutQ = Path.Combine(folder, "without-q.parquet");
        await SyntheticReport.WriteAsync(withQ, new List<ReportRow> { new("r1", "P1", "PEPTIDEA", 100) });
        await SyntheticReport.WriteAsync(withoutQ, new List<ReportRow> { new("r2", "P1", "PEPTIDEA", 100) }, withQValues: false);

        var merged = await new ParquetDataService().LoadMultipleParquetFilesAsync(new List<string> { withQ, withoutQ }, SyntheticReport.Mapping);

        Assert.Equal("1% FDR: precursor and protein-group q-values at or below 0.01; no q-value filter (the report has no q-value column)",
            merged.IdentificationFilter);
    }

    [Fact]
    public async Task TheBoxPlotCaptionAndTheDistinctCountTooltipsStateTheCohort()
    {
        var (project, _, _) = await ReportSpanningTwoPlatesAsync();
        string report = Path.Combine(TestData.NewScratchFolder("report"), "report.parquet");
        await SyntheticReport.WriteAsync(report, new List<ReportRow>
        {
            new("r1", "P1", "PEPTIDEA", 100), new("r2", "P1", "PEPTIDEA", 100), new("r3", "P1", "PEPTIDEA", 100),
            new("r4", "P1", "PEPTIDEA", 100), new("r5", "P1", "PEPTIDEA", 100),
        });
        var data = await new ParquetDataService().LoadParquetFileAsync(report, SyntheticReport.Mapping);
        var rawFiles = await new ParquetDataService(project).GetRawFilesAsync();
        var plates = await new PlateService(project).GetPlatesAsync();

        string caption = Sta.Run(() =>
        {
            var panel = new IdentificationsPanel();
            panel.SetData(rawFiles, plates, data, new HashSet<string>());
            return ((TextBlock)panel.FindName("CaptionText")).Text;
        });
        var (proteins, peptides) = PlateBrowserControl.DistinctCountTooltips(data);

        const string Filter = "1% FDR: precursor and protein-group q-values at or below 0.01";
        Assert.Contains($"Counts are from the data as loaded ({Filter}), every run of the project", caption);
        Assert.Contains("the plate bar and the Explorer's cutoffs do not apply here", caption);
        Assert.Contains(Filter, proteins);
        Assert.Contains("every run of this plate", proteins);
        Assert.Contains(Filter, peptides);
        Assert.DoesNotContain("same filtering as the Explorer", proteins);
    }
}
