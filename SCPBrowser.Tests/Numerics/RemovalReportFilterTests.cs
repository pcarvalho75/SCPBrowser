using System.Reflection;
using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Numerics;

/// <summary>
/// The analysis report says what the background removal was applied to in the words of the data's own reader: a gene matrix,
/// or a report without q-values, had no 1% FDR filter and is never said to have had one.
/// </summary>
public class RemovalReportFilterTests
{
    private static string Report(Action<ProteomicsData> kind) => Sta.Run(() =>
    {
        var data = new ProteomicsData { RawFileNames = ["blank1", "blank2", "cell1", "cell2"] };
        foreach (string run in data.RawFileNames)
        {
            bool blank = run.StartsWith("blank", StringComparison.Ordinal);
            data.BiologicalConditionPerFile[run] = blank ? "Blank" : "Cell";
            data.ProteinsPerFile[run] = blank ? ["P1"] : ["P1", "P2"];
            data.PeptidesPerFile[run] = [];
        }
        data.ProteinQuantMatrix["P1"] = data.RawFileNames.ToDictionary(run => run, _ => 10.0);
        data.ProteinQuantMatrix["P2"] = new() { ["cell1"] = 5, ["cell2"] = 6 };
        kind(data);
        var plan = BackgroundRemovalService.BuildPlan(data, new NegativeControlSettings { Conditions = ["Blank"], RemovalEnabled = true, PerPlate = false }, null, null);
        var removal = BackgroundRemovalService.Apply(data, plan);
        var panel = new ExportPLPControl();
        panel.Initialize(data, new(), null, null, null, null, selectedRunNames: ["cell1", "cell2"], backgroundRemoval: removal);
        var report = (Task<string>)typeof(ExportPLPControl).GetMethod("BuildAnalysisReportAsync", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(panel, null)!;
        return report.GetAwaiter().GetResult();
    });

    [Fact]
    public void AGeneMatrixIsNotSaidToHaveAnFdrFilter()
    {
        string report = Report(data => data.IsGeneMatrix = true);

        Assert.Contains("Background removal            on", report);
        Assert.DoesNotContain("FDR", report);
        Assert.Contains("Applied to the data as loaded (values as exported in the gene matrix", report);
        Assert.DoesNotContain("the peptides seen only under a removed protein", report);
    }

    [Theory]
    [InlineData("no q-value filter (the report has no q-value column)")]
    [InlineData("1% FDR: precursor and protein-group q-values at or below 0.01")]
    public void AReportNamesTheFilterItsReaderRecorded(string filter)
    {
        string report = Report(data => data.IdentificationFilter = filter);

        Assert.Contains($"Applied to the data as loaded ({filter}),", report);
        Assert.Equal(filter.Contains("FDR"), report.Contains("1% FDR"));
        Assert.Contains("the peptides seen only under a removed protein are removed with it", report);
    }
}
