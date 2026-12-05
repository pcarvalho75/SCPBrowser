using System.Reflection;
using SCPBrowser.Controls;
using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.State;

/// <summary>The analysis report states the cohort its runs come from, with the values the state dump holds.</summary>
[Collection(TimingLogCollection.Name)] // serial with the other tests that create the main window
public sealed class CohortReportTests : IDisposable
{
    private const string ByHand = "20230929_yzc_A549_4.raw.dia";
    private const string ByQc = "20230929_yzc_A549_5.raw.dia";
    private readonly string _folder = TestData.NewScratchFolder("cohortreport");

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    /// <summary>The report's own line format (label padded to 30, then the value).</summary>
    private static string Line(string label, string value) => label.PadRight(30) + value;

    /// <summary>
    /// A contaminant cutoff of 5 percent, Hide Grey Dots on, the one plate ticked, one run excluded by hand and one by
    /// cellenONE QC, then the export panel: the report holds the four lines with exactly the values of the dump's Cohort
    /// view, one line per excluded run with its reason, and no longer says the cutoff is not saved. GroundTruth2 in the
    /// real window, so opt-in; the report's lines are guarded always by the synthetic test below.
    /// </summary>
    [BenchmarkFact]
    [Trait(TestCategory.Name, TestCategory.Slow)]
    public async Task ReportStatesTheFourCohortLinesWithTheValuesOfTheDump()
    {
        string project = ProjectWindow.CopyGroundTruth2(_folder);
        Assert.True(await new ProjectDatabaseService(project).ExcludeRunAsync(ByQc, "cellenONE QC: discarded"));
        string report = null!;
        ViewState cohort = null!;

        await Sta.RunAsync(async () =>
        {
            MainWindow window = ProjectWindow.Create();
            try
            {
                await ProjectWindow.RunActionAsync(window, new ScriptAction { Do = "open", Project = project });
                await ProjectWindow.RunActionAsync(window, new ScriptAction { Do = "showTab", Tab = "Explorer" });
                await ProjectWindow.RunActionAsync(window, new ScriptAction { Do = "setView", Mode = "PeptideTic" });
                await ProjectWindow.RunActionAsync(window, new ScriptAction { Do = "setContaminantCutoff", Value = 5 });
                var explorer = ProjectWindow.Field<PeptideTicControl>(window, "PeptideTicTab");
                ProjectWindow.Field<System.Windows.Controls.CheckBox>(explorer, "HideGreyDotsCheckBox").IsChecked = true;
                await ProjectWindow.RunActionAsync(window, new ScriptAction { Do = "excludeRun", Run = ByHand, From = "histogram" });
                await ProjectWindow.RunActionAsync(window, new ScriptAction { Do = "openExportPanel" });

                cohort = window.DescribeViews().Single(v => v.View == "Cohort");
                var export = ProjectWindow.Field<ExportPLPControl>(window, "ExportPLPControl");
                report = await (Task<string>)typeof(ExportPLPControl)
                    .GetMethod("BuildAnalysisReportAsync", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(export, null)!;
            }
            finally
            {
                window.Close();
            }
        });

        // The values are the ones set above.
        Assert.StartsWith("0.05 or less (", cohort.Facts["contaminantCutoff"]);
        Assert.StartsWith("on", cohort.Facts["hideGreyDots"]);
        Assert.Equal("diann_result (1 of 1)", cohort.Facts["plates"]);
        Assert.Equal("2", cohort.Facts["excludedRuns"]);
        Assert.Equal([ByHand, ByQc], cohort.RunsExcluded);

        // And the report says the same, line for line.
        string[] lines = report.Split('\n').Select(l => l.TrimEnd('\r')).ToArray();
        Assert.Contains(Line("Contaminant ratio cutoff", cohort.Facts["contaminantCutoff"]), lines);
        Assert.Contains(Line("Hide Grey Dots", cohort.Facts["hideGreyDots"]), lines);
        Assert.Contains(Line("Plates in the plate bar", cohort.Facts["plates"]), lines);
        Assert.Contains(Line("Excluded runs", cohort.Facts["excludedRuns"]), lines);
        Assert.Contains($"    {ByHand}: {DataFilterService.ExcludedByHandReason}", lines);
        Assert.Contains($"    {ByQc}: cellenONE QC: discarded", lines);
        Assert.Equal(cohort.Facts["exclusions"], $"{ByHand}: {DataFilterService.ExcludedByHandReason}; {ByQc}: cellenONE QC: discarded");
        Assert.DoesNotContain("not persisted", report);
    }

    /// <summary>
    /// The export panel alone, over six synthetic runs, given a cohort: its report holds the four cohort lines in its own
    /// line format, one line per excluded run with its reason ("no reason recorded" when none), the sentence that only
    /// the lasso is not saved, and not the old one about the cutoff.
    /// </summary>
    [Fact]
    public async Task ReportPrintsTheCohortItWasGiven()
    {
        var data = SCPBrowser.Tests.Plot.SyntheticProject.Create(6, 10, seed: 5);
        var cohort = new AnalysisCohort(0.25, 2, true, ["P1"], 2,
            [new("run01", DataFilterService.ExcludedByHandReason), new("run03", "")]);
        string report = null!;
        await Sta.RunAsync(async () =>
        {
            var panel = new ExportPLPControl();
            panel.Initialize(data, new HashSet<string> { "run01", "run03" }, new Dictionary<string, CellTypePredictionResult>(),
                new Dictionary<string, int>(), new Dictionary<int, string>(), new Dictionary<string, FastaParserService.ProteinAnnotation>());
            typeof(ExportPLPControl).GetProperty("Cohort", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(panel, cohort);
            report = await (Task<string>)typeof(ExportPLPControl)
                .GetMethod("BuildAnalysisReportAsync", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(panel, null)!;
        });

        string[] lines = report.Split('\n').Select(l => l.TrimEnd('\r')).ToArray();
        Assert.Contains(Line("Contaminant ratio cutoff", "0.25 or less (2 runs above it)"), lines);
        Assert.Contains(Line("Hide Grey Dots", "on (unticked populations left out of the embedding)"), lines);
        Assert.Contains(Line("Plates in the plate bar", "P1 (1 of 2)"), lines);
        Assert.Contains(Line("Excluded runs", "2"), lines);
        Assert.Contains($"    run01: {DataFilterService.ExcludedByHandReason}", lines);
        Assert.Contains("    run03: no reason recorded", lines);
        Assert.Contains("lasso outline is session-only", report);
        Assert.DoesNotContain("not persisted", report);
    }

    /// <summary>The cohort's texts for the edge values: no cutoff, grey dots shown, no plate ticked, no exclusion, no reason.</summary>
    [Fact]
    public void CohortTextsForTheEdgeValues()
    {
        var none = new AnalysisCohort(1.0, 0, false, [], 2, []);
        Assert.Equal("not filtered", none.ContaminantText);
        Assert.Equal("off", none.HideGreyDotsText);
        Assert.Equal("none (0 of 2)", none.PlatesText);
        Assert.Equal("0", none.ExclusionsText);
        Assert.Empty(none.ExclusionLines());

        var some = new AnalysisCohort(0.123456789, 4, true, ["P1", "P2"], 3, [new("run1", "")]);
        Assert.Equal("0.123456789 or less (4 runs above it)", some.ContaminantText);
        Assert.Equal("P1, P2 (2 of 3)", some.PlatesText);
        Assert.Equal(["run1: no reason recorded"], some.ExclusionLines());
        Assert.Equal(["Contaminant ratio cutoff", "Hide Grey Dots", "Plates in the plate bar", "Excluded runs"],
            some.ReportLines().Select(l => l.Label));
    }
}
