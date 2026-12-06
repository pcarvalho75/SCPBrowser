using System.Globalization;
using System.Reflection;
using System.Windows;
using Microsoft.Data.Sqlite;
using SCPBrowser.Controls;
using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.Views;

namespace SCPBrowser.Tests.Load;

/// <summary>
/// A run whose identifications all fail the FDR thresholds (an empty well, a failed injection) is still a run of the
/// report: it is read with no protein, no peptide and no signal, listed with 0 proteins when the report is imported,
/// drawn as a bar of 0 in the protein histogram, and counted among the blanks when its condition is a negative control.
/// </summary>
public sealed class EmptyRunTests
{
    private const string EmptyRun = "r_empty";

    /// <summary>
    /// Three runs of five proteins that pass the thresholds, and one run whose five rows all have a q-value of 0.5.
    /// </summary>
    private static async Task<string> WriteReportAsync(string folder)
    {
        var rows = new List<ReportRow>();
        foreach (string run in new[] { "r1", "r2", "r3" })
            for (int p = 0; p < 5; p++)
                rows.Add(new ReportRow(run, $"P{p}", $"PEP{p}K", 1000 + p));
        for (int p = 0; p < 5; p++)
            rows.Add(new ReportRow(EmptyRun, $"P{p}", $"PEP{p}K", 50, QValue: 0.5f));
        string path = Path.Combine(folder, "report.parquet");
        await SyntheticReport.WriteAsync(path, rows);
        return path;
    }

    [Fact]
    public async Task ARunWithNoPassingIdentificationIsReadWithZeroCountsAndDrawnAsABarOfZero()
    {
        string report = await WriteReportAsync(TestData.NewScratchFolder("emptyrun"));
        var reader = new ParquetDataService();
        ProteomicsData data = await reader.LoadParquetFileAsync(report, SyntheticReport.Mapping);

        Assert.Contains(EmptyRun, data.RawFileNames);
        Assert.Equal(4, data.TotalRawFiles);
        Assert.Equal(0, data.ProteinCountPerFile[EmptyRun]);
        Assert.Equal(0, data.PeptideCountPerFile[EmptyRun]);
        Assert.Equal(0.0, data.TotalIonCurrentPerFile[EmptyRun]);
        Assert.Empty(data.ProteinsPerFile[EmptyRun]);
        Assert.All(data.ProteinQuantMatrix.Values, perRun => Assert.False(perRun.ContainsKey(EmptyRun)));
        Assert.Equal(5, reader.RowsFilteredByQValue);
        Assert.Equal(5, data.ProteinCountPerFile["r1"]);

        string bar = Sta.Run(() =>
        {
            var saved = CultureInfo.CurrentCulture;
            CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
            try
            {
                var histogram = new ProteinHistogramControl();
                histogram.UpdateChart(data, cutoff: 0, rawFileToPlateId: data.RawFileNames.ToDictionary(r => r, _ => 1),
                    plateIdToName: new Dictionary<int, string> { [1] = "Plate 1" });
                // Bars are drawn by protein count, highest first, so the empty run is the last bar.
                return histogram.DescribeBar(data.RawFileNames.Count - 1);
            }
            finally { CultureInfo.CurrentCulture = saved; }
        });
        Assert.StartsWith(EmptyRun + "\nProteins: 0", bar);
    }

    [Fact]
    public async Task ARunWithNoPassingIdentificationIsListedWithZeroProteinsInTheImportGrid()
    {
        string folder = TestData.NewScratchFolder("emptyrunimport");
        string project = Path.Combine(folder, "project.db");
        await new ProjectDatabaseService(project).CreateProjectAsync("empty run", "");
        await new PlateService(project).CreatePlateAsync(new PlateInfo { PlateName = "Plate 1" });
        SqlitePools.Release(project);
        // In the project's imports folder, where the dialog reads a report without asking to copy it.
        string imports = Path.Combine(folder, "imports");
        Directory.CreateDirectory(imports);
        string report = await WriteReportAsync(imports);

        var listed = await Sta.RunAsync(async () =>
        {
            var dialog = new ImportParquetDialog(new ParquetDataService(project), new PlateService(project), folder);
            dialog.ShowMessage = (_, _, _, _) => MessageBoxResult.OK;
            Assert.True(await LoadProject.UntilAsync(() => dialog.SelectedPlate != null), "The import dialog's plates did not load.");
            // What Browse runs once a report is picked.
            var pick = typeof(ImportParquetDialog).GetMethod("ValidateAndLoadParquetFileAsync",
                BindingFlags.Instance | BindingFlags.NonPublic)!;
            await (Task)pick.Invoke(dialog, [report])!;
            return dialog.RawFiles.ToDictionary(r => r.RawFileName, r => r.ProteinCount);
        });

        Assert.Equal(4, listed.Count);
        Assert.Equal(0, listed[EmptyRun]);
        Assert.Equal(5, listed["r1"]);
    }

    [Fact]
    public async Task AnEmptyRunOfANegativeControlCountsAmongTheBlanks()
    {
        string report = await WriteReportAsync(TestData.NewScratchFolder("emptyrunblank"));
        ProteomicsData data = await new ParquetDataService().LoadParquetFileAsync(report, SyntheticReport.Mapping);
        foreach (string run in data.RawFileNames)
            data.BiologicalConditionPerFile[run] = run is "r3" or EmptyRun ? "Blank" : "Cells";
        var settings = new NegativeControlSettings { Conditions = ["Blank"] };

        var plan = BackgroundRemovalService.BuildPlan(data, settings, data.RawFileNames.ToDictionary(r => r, _ => 1),
            new Dictionary<int, string> { [1] = "Plate 1" });

        Assert.Equal(new[] { "r3", EmptyRun }, plan.BlankRuns.Order(StringComparer.Ordinal));
    }
}
