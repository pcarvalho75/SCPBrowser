using SCPBrowser.Models;
using SCPBrowser.Tests.Infrastructure;
using Xunit.Abstractions;

namespace SCPBrowser.Tests.Scenarios;

/// <summary>
/// The sync scenarios: user switches on GroundTruth2 through the application's windowless script runner, each followed
/// by a dump of every view, with the equalities between the views checked on each dump. Today's failures are the red
/// list in the scenario file; the end-to-end run must fail exactly those, so a fix shows as a line to remove and a new
/// desync as a line that appears.
/// </summary>
public class SyncScenarioTests(ITestOutputHelper output)
{
    private static readonly string[] Verbs =
    [
        "open", "switchProject", "setProteinCutoff", "setUpperProteinCutoff", "setContaminantCutoff", "tickPlate",
        "untickPlate", "excludeRun", "restoreRun", "reclassify", "showTab", "setView", "setColour", "openProjectBrowser",
        "openExportPanel", "wait",
    ];

    [Fact]
    public void ScenarioFileNamesOnlyKnownActionsAndChecks()
    {
        var file = SyncScenarioFile.Read(SyncScenarioFile.DefaultPath());

        Assert.True(file.Scenarios.Count(s => s.Actions.All(a => a.Do != "open")) >= 12, "fewer than twelve user switches");
        Assert.Equal("open", file.Scenarios[0].Actions[0].Do);
        Assert.Equal(file.Scenarios.Count, file.Scenarios.Select(s => s.Name).Distinct().Count());
        Assert.All(file.Scenarios.SelectMany(s => s.Actions), a => Assert.Contains(a.Do, Verbs));
        Assert.All(file.Scenarios.SelectMany(s => s.Checks), c => Assert.True(SyncChecks.IsKnown(c), c));
        Assert.All(file.RedList, line => Assert.Contains(file.Scenarios, s => line.StartsWith(s.Name + " | ", StringComparison.Ordinal)));
    }

    private static ViewState View(string name, IEnumerable<string> shown, IEnumerable<string>? greyed = null,
        IEnumerable<string>? byHand = null, IDictionary<string, string>? plates = null, IDictionary<string, string>? facts = null,
        IEnumerable<string>? selected = null)
    {
        var v = new ViewState
        {
            View = name, HasData = true, RunsShown = ViewState.Sorted(shown), RunsExcluded = ViewState.Sorted(greyed),
            RunsSelected = ViewState.Sorted(selected),
        };
        if (byHand != null) v.RunSets["excludedByHand"] = ViewState.Sorted(byHand);
        foreach (var (run, plate) in plates ?? new Dictionary<string, string>()) v.PlateOfRun[run] = plate;
        foreach (var (key, value) in facts ?? new Dictionary<string, string>()) v.Facts[key] = value;
        return v;
    }

    [Fact]
    public void ChecksPassOnViewsThatAgree()
    {
        var plates = new Dictionary<string, string> { ["r1"] = "P1", ["r2"] = "P1", ["r3"] = "P2" };
        var views = new List<ViewState>
        {
            View("Explorer", ["r1", "r2", "r3"], greyed: ["r3"], byHand: ["r3"], plates: plates, selected: ["r1", "r3"],
                facts: new Dictionary<string, string> { ["viewMode"] = "UMAP", ["colourMode"] = "Plate" }),
            View("Protein Groups", ["r1", "r2", "r3", "r4"], greyed: ["r3", "r4"], byHand: ["r3"], plates: plates,
                facts: new Dictionary<string, string> { ["proteinCutoff"] = "800", ["proteinCutoffBox"] = "800", ["upperProteinCutoff"] = "99999", ["upperProteinCutoffBox"] = "99999" }),
            View("Protein Matrix", ["r1", "r2"]),
            View("Export", ["r9"], facts: new Dictionary<string, string> { ["open"] = "False" }),
        };
        foreach (var check in new[] { "included", "excludedByHand", "plates", "cutoffs", "selection", "greyed:r3", "cutoffValue:800", "view:UMAP", "colour:Plate" })
            Assert.Empty(SyncChecks.Evaluate("s", check, views));
    }

    [Fact]
    public void ChecksNameEachViewThatDisagrees()
    {
        var views = new List<ViewState>
        {
            View("Explorer", ["r1", "r2"], byHand: ["r2"], greyed: ["r2"], plates: new Dictionary<string, string> { ["r1"] = "P1" }, selected: ["r1", "r7"],
                facts: new Dictionary<string, string> { ["viewMode"] = "PeptideTic" }),
            View("Protein Groups", ["r1", "r2"], byHand: [], plates: new Dictionary<string, string> { ["r1"] = "P2" },
                facts: new Dictionary<string, string> { ["proteinCutoff"] = "1500", ["proteinCutoffBox"] = "800" }),
            View("Protein Matrix", ["r1", "r2", "r3"]),
        };

        Assert.Equal(["s | included | Protein Groups vs Explorer", "s | included | Protein Matrix vs Explorer"],
            SyncChecks.Evaluate("s", "included", views).Select(f => f.Id));
        Assert.Equal(["s | excludedByHand | Protein Groups vs Explorer"], SyncChecks.Evaluate("s", "excludedByHand", views).Select(f => f.Id));
        Assert.Equal(["s | plates | Explorer vs Protein Groups"], SyncChecks.Evaluate("s", "plates", views).Select(f => f.Id));
        Assert.Equal(["s | cutoffs | Protein Groups proteinCutoff vs proteinCutoffBox"], SyncChecks.Evaluate("s", "cutoffs", views).Select(f => f.Id));
        Assert.Single(SyncChecks.Evaluate("s", "view:UMAP", views));
        Assert.Single(SyncChecks.Evaluate("s", "plateNamed:P1", views));
        Assert.Equal(["s | selection | Explorer"], SyncChecks.Evaluate("s", "selection", views).Select(f => f.Id));
        Assert.Equal(["s | greyed:r1 | Explorer", "s | greyed:r1 | Protein Groups"], SyncChecks.Evaluate("s", "greyed:r1", views).Select(f => f.Id));
    }

    /// <summary>
    /// The whole scenario file, end to end, through SCPBrowser.exe with its window hidden: about two minutes, so opt-in.
    /// Writes the report beside the dump and fails unless the failing equalities are exactly the red list.
    /// </summary>
    [BenchmarkFact]
    [Trait(TestCategory.Name, TestCategory.Slow)]
    public void ScenariosRunEndToEndAndFailExactlyTheRedList()
    {
        var file = SyncScenarioFile.Read(SyncScenarioFile.DefaultPath());
        string folder = TestData.NewScratchFolder("sync");
        var outcome = SyncScenarioRunner.Run(file, folder);
        output.WriteLine(outcome.ReportText);
        output.WriteLine("report: " + outcome.ReportPath);
        if (Environment.GetEnvironmentVariable("SCPBROWSER_SCENARIO_OUT") is string copyTo && copyTo.Length > 0)
            File.Copy(outcome.ReportPath, Path.Combine(copyTo, "sync_report.md"), overwrite: true);

        Assert.False(outcome.Process.WindowSeen, "the scripted run showed a window");
        Assert.False(outcome.Process.TimedOut, "the scripted run did not end in time");
        Assert.NotNull(outcome.Report);
        Assert.Empty(outcome.NotDumped);
        Assert.All(outcome.Report!.Steps, s => Assert.True(s.Ok, $"step {s.Index} ({s.Action.Do}): {s.Error}"));

        var failing = outcome.Failures.Select(f => f.Id).OrderBy(id => id, StringComparer.Ordinal).ToList();
        foreach (var id in failing) output.WriteLine("failing: " + id);
        Assert.Equal(file.RedList.OrderBy(id => id, StringComparer.Ordinal), failing);
    }
}
