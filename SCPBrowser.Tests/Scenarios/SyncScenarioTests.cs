using SCPBrowser.Models;
using SCPBrowser.Tests.Infrastructure;
using Xunit.Abstractions;

namespace SCPBrowser.Tests.Scenarios;

/// <summary>
/// The sync scenarios: user switches on GroundTruth2 through the application's windowless script runner, each followed
/// by a dump of every view, with the equalities between the views checked on each dump. Today's failures are the red
/// list in the scenario file, kept as a ratchet: a failure outside the list fails the run as new, and an entry that
/// passes fails it as fixed until its line is removed, in the commit of the fix. The list only shrinks; it is empty when
/// every view agrees.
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
        Assert.Equal(file.RedList.Count, file.RedList.Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public void TheRedListIsARatchet()
    {
        string[] red = ["s | included | Protein Groups vs Explorer", "s | plates | Explorer vs Project Browser"];
        var same = SyncRedList.Compare(red, red.Reverse());
        Assert.True(same.Holds);
        Assert.Equal("", same.Message);

        // A failure outside the list is new.
        var worse = SyncRedList.Compare(red, [.. red, "s | selection | Explorer"]);
        Assert.False(worse.Holds);
        Assert.Equal(["s | selection | Explorer"], worse.NewFailures);
        Assert.Empty(worse.Fixed);
        Assert.Equal("new failing equality: s | selection | Explorer", worse.Message);

        // An entry of the list that passes fails too, until its line is removed.
        var better = SyncRedList.Compare(red, [red[0]]);
        Assert.False(better.Holds);
        Assert.Empty(better.NewFailures);
        Assert.Equal([red[1]], better.Fixed);
        Assert.Equal("fixed: remove it from the list: s | plates | Explorer vs Project Browser", better.Message);

        // Both at once are both named.
        var both = SyncRedList.Compare(red, [red[0], "s | selection | Explorer"]);
        Assert.Equal(["new failing equality: s | selection | Explorer", "fixed: remove it from the list: " + red[1]],
            both.Message.Split(Environment.NewLine));

        // When every view agrees, the list is empty and holds.
        Assert.True(SyncRedList.Compare([], []).Holds);
        Assert.Equal(["s | selection | Explorer"], SyncRedList.Compare([], ["s | selection | Explorer"]).NewFailures);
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

    private static ViewState Closed(string name) => new() { View = name, Facts = { ["open"] = "False" } };

    // Five views that agree, and the filter pass's cohort: r3 excluded by hand and greyed, r4 outside the protein range,
    // so left out by the filter pass and greyed in Protein Groups.
    private static List<ViewState> Agreeing()
    {
        var plates = new Dictionary<string, string> { ["r1"] = "P1", ["r2"] = "P1", ["r3"] = "P2", ["r4"] = "P2" };
        return
        [
            View("Explorer", ["r1", "r2", "r3"], greyed: ["r3"], byHand: ["r3"], plates: plates, selected: ["r1", "r3"],
                facts: new Dictionary<string, string> { ["viewMode"] = "UMAP", ["colourMode"] = "Plate" }),
            View("Protein Groups", ["r1", "r2", "r3", "r4"], greyed: ["r3", "r4"], byHand: ["r3"], plates: plates,
                facts: new Dictionary<string, string> { ["proteinCutoff"] = "800", ["proteinCutoffBox"] = "800", ["upperProteinCutoff"] = "99999", ["upperProteinCutoffBox"] = "99999" }),
            View("Protein Matrix", ["r1", "r2"]),
            Closed("Project Browser"),
            Closed("Export"),
            View("Cohort", ["r1", "r2"]),
        ];
    }

    [Fact]
    public void ChecksPassOnViewsThatAgree()
    {
        var views = Agreeing();
        foreach (var check in new[] { "included", "excludedByHand", "plates", "cutoffs", "selection", "greyed:r3", "kept:r1", "notShown:r9",
                                      "inSet:Explorer:excludedByHand:r3", "cutoffValue:800", "upperCutoffValue:99999", "view:UMAP", "colour:Plate" })
            Assert.Empty(SyncChecks.Evaluate("s", check, views));

        // The export holds the Explorer's selection, r1 and r3, less r3 excluded by hand.
        views[4] = View("Export", ["r1"], byHand: ["r3"], plates: new Dictionary<string, string> { ["r1"] = "P1" },
            facts: new Dictionary<string, string> { ["open"] = "True" }, selected: ["r1"]);
        foreach (var check in new[] { "included", "excludedByHand", "plates", "selection", "open:Export" })
            Assert.Empty(SyncChecks.Evaluate("s", check, views));
    }

    [Fact]
    public void ChecksNameEachViewThatDisagrees()
    {
        var views = new List<ViewState>
        {
            View("Explorer", ["r1", "r2"], byHand: ["r2"], greyed: ["r2"], plates: new Dictionary<string, string> { ["r1"] = "P1", ["r2"] = "P1" },
                selected: ["r1", "r7"], facts: new Dictionary<string, string> { ["viewMode"] = "PeptideTic", ["colourMode"] = "Plate" }),
            View("Protein Groups", ["r1", "r2"], byHand: [], plates: new Dictionary<string, string> { ["r1"] = "P2", ["r2"] = "P1" },
                facts: new Dictionary<string, string> { ["proteinCutoff"] = "1500", ["proteinCutoffBox"] = "800", ["upperProteinCutoff"] = "99999", ["upperProteinCutoffBox"] = "99999" }),
            View("Protein Matrix", ["r1", "r2", "r3"]),
            Closed("Project Browser"),
            Closed("Export"),
            View("Cohort", ["r1"]),
        };

        string[] Ids(string check) => SyncChecks.Evaluate("s", check, views).Select(f => f.Id).ToArray();
        Assert.Equal(["s | included | Protein Groups vs Explorer", "s | included | Protein Matrix vs Explorer"], Ids("included"));
        Assert.Equal(["s | excludedByHand | Protein Groups vs Explorer"], Ids("excludedByHand"));
        Assert.Equal(["s | plates | Explorer vs Protein Groups"], Ids("plates"));
        Assert.Equal(["s | cutoffs | Protein Groups proteinCutoff vs proteinCutoffBox"], Ids("cutoffs"));
        Assert.Equal(["s | cutoffValue:1500 | Protein Groups proteinCutoffBox"], Ids("cutoffValue:1500"));
        Assert.Equal(["s | view:UMAP | Explorer viewMode"], Ids("view:UMAP"));
        Assert.Equal(["s | plateNamed:P1 | Protein Groups"], Ids("plateNamed:P1"));
        Assert.Equal(["s | selection | Explorer"], Ids("selection"));
        Assert.Equal(["s | greyed:r1 | Explorer", "s | greyed:r1 | Protein Groups"], Ids("greyed:r1"));
        Assert.Equal(["s | kept:r2 | Explorer"], Ids("kept:r2"));
        Assert.Equal(["s | notShown:r1 | Explorer", "s | notShown:r1 | Protein Groups"], Ids("notShown:r1"));
        Assert.Equal(["s | inSet:Explorer:excludedByHand:r1 | Explorer excludedByHand"], Ids("inSet:Explorer:excludedByHand:r1"));
        Assert.Equal(["s | open:Export | Export"], Ids("open:Export"));
    }

    [Fact]
    public void TheMatrixViewsFollowTheFilterPassAndTheExportFollowsTheSelection()
    {
        // The Explorer shows r1 to r4: r2 greyed by its legend only, r3 by the contaminant ratio, r4 by hand. It selects
        // r1 and r4, so it hands r1 to the export. The filter pass kept r1 and r2.
        var explorer = View("Explorer", ["r1", "r2", "r3", "r4"], greyed: ["r2", "r3", "r4"], byHand: ["r4"], selected: ["r1", "r4"]);
        List<ViewState> Views(IEnumerable<string> matrixRuns, IEnumerable<string> exported, IEnumerable<string> exportSelection,
            IEnumerable<string> cohort) =>
        [
            explorer,
            View("Protein Groups", matrixRuns),
            View("Protein Matrix", matrixRuns),
            Closed("Project Browser"),
            View("Export", exported, facts: new Dictionary<string, string> { ["open"] = "True" }, selected: exportSelection),
            View("Cohort", cohort),
        ];
        string[] Ids(List<ViewState> views) => SyncChecks.Evaluate("s", "included", views).Select(f => f.Id).ToArray();
        string[] matrixViews = ["s | included | Protein Groups vs Explorer", "s | included | Protein Matrix vs Explorer"];

        // The legend's grey run stays in the matrix views; the export holds the selection less the hand exclusion.
        Assert.Empty(Ids(Views(["r1", "r2"], ["r1"], ["r1"], ["r1", "r2"])));
        Assert.Equal(matrixViews, Ids(Views(["r1"], ["r1"], ["r1"], ["r1", "r2"])));

        // A filter pass that kept r5 which no view received: every view agrees with the others, and all are stale.
        Assert.Equal(matrixViews, Ids(Views(["r1", "r2"], ["r1"], ["r1"], ["r1", "r2", "r5"])));

        // The export showing what the Explorer leaves ungreyed is not enough: r2 is visible but not selected.
        Assert.Equal(["s | included | Export vs Explorer"], Ids(Views(["r1", "r2"], ["r1", "r2"], ["r1", "r2"], ["r1", "r2"])));

        // An export that derived its runs itself while the Explorer has a selection fails even when the runs agree.
        Assert.Equal(["s | included | Export vs Explorer"], Ids(Views(["r1", "r2"], ["r1"], [], ["r1", "r2"])));

        // With nothing selected the Explorer hands over nothing: the export derives its runs, and must not keep an old selection.
        explorer.RunsSelected = [];
        Assert.Empty(Ids(Views(["r1", "r2"], ["r1"], [], ["r1", "r2"])));
        Assert.Equal(["s | included | Export vs Explorer"], Ids(Views(["r1", "r2"], ["r1"], ["r1"], ["r1", "r2"])));

        // Without the filter pass's cohort the matrix comparisons fail rather than pass.
        var noCohort = Views(["r1", "r2"], ["r1"], [], ["r1", "r2"]).Where(v => v.View != "Cohort").ToList();
        Assert.Equal(["s | included | Cohort missing"], Ids(noCohort));
    }

    [Fact]
    public void AViewBehindTheDataIsComparedOnlyOnceShown()
    {
        string[] Ids(List<ViewState> views, IReadOnlySet<string>? shown = null) =>
            SyncChecks.Evaluate("s", "included", views, shown).Select(f => f.Id).ToArray();
        List<ViewState> WithMatrix(string behind)
        {
            var views = Agreeing();
            views[2] = View("Protein Matrix", ["r1", "r2", "r9"], facts: new Dictionary<string, string> { ["behind"] = behind });
            return views;
        }

        // Behind and not shown: it says it is out of date, so it is not compared.
        Assert.Empty(Ids(WithMatrix("true")));
        Assert.Empty(Ids(WithMatrix("true"), new HashSet<string> { "Explorer" }));

        // Shown during the scenario and still behind: it did not catch up.
        Assert.Equal(["s | included | Protein Matrix behind"], Ids(WithMatrix("true"), new HashSet<string> { "Explorer", "Protein Matrix" }));

        // Not behind: compared, and its old run r9 fails it, shown or not.
        Assert.Equal(["s | included | Protein Matrix vs Explorer"], Ids(WithMatrix("false")));
        Assert.Equal(["s | included | Protein Matrix vs Explorer"], Ids(WithMatrix("false"), new HashSet<string> { "Protein Matrix" }));
    }

    [Fact]
    public void AMissingViewOrFieldIsAFailureNotASkip()
    {
        // No Explorer at all.
        var noExplorer = Agreeing().Where(v => v.View != "Explorer").ToList();
        Assert.Contains("s | included | Explorer missing", SyncChecks.Evaluate("s", "included", noExplorer).Select(f => f.Id));
        Assert.Contains("s | greyed:r3 | Explorer missing", SyncChecks.Evaluate("s", "greyed:r3", noExplorer).Select(f => f.Id));
        Assert.Contains("s | view:UMAP | Explorer missing", SyncChecks.Evaluate("s", "view:UMAP", noExplorer).Select(f => f.Id));

        // The Protein Matrix holds no data.
        var emptyMatrix = Agreeing();
        emptyMatrix[2] = new ViewState { View = "Protein Matrix", HasData = false };
        Assert.Contains("s | included | Protein Matrix missing", SyncChecks.Evaluate("s", "included", emptyMatrix).Select(f => f.Id));

        // Protein Groups without its hand-excluded list, and without its cutoff facts.
        var bare = Agreeing();
        bare[1].RunSets.Remove("excludedByHand");
        bare[1].Facts.Clear();
        Assert.Contains("s | excludedByHand | Protein Groups excludedByHand missing", SyncChecks.Evaluate("s", "excludedByHand", bare).Select(f => f.Id));
        Assert.Equal(["s | cutoffs | Protein Groups proteinCutoff missing", "s | cutoffs | Protein Groups proteinCutoffBox missing",
                      "s | cutoffs | Protein Groups upperProteinCutoff missing", "s | cutoffs | Protein Groups upperProteinCutoffBox missing"],
            SyncChecks.Evaluate("s", "cutoffs", bare).Select(f => f.Id));
        Assert.NotEmpty(SyncChecks.Evaluate("s", "cutoffValue:800", bare));

        // An open Project Browser that lost every plate name: both plate checks fail on it, none passes by skipping it.
        var noPlates = Agreeing();
        noPlates[3] = View("Project Browser", ["r1", "r2"], byHand: ["r3"], facts: new Dictionary<string, string> { ["open"] = "True" });
        Assert.Contains("s | plates | Project Browser plates missing", SyncChecks.Evaluate("s", "plates", noPlates).Select(f => f.Id));
        Assert.Contains("s | plateNamed:P1 | Project Browser plates missing", SyncChecks.Evaluate("s", "plateNamed:P1", noPlates).Select(f => f.Id));

        // An open export panel with no data, and a view missing from the dump.
        var openEmpty = Agreeing();
        openEmpty[4] = new ViewState { View = "Export", HasData = false, Facts = { ["open"] = "True" } };
        Assert.Contains("s | included | Export missing", SyncChecks.Evaluate("s", "included", openEmpty).Select(f => f.Id));
        Assert.Contains("s | open:Export | Export", SyncChecks.Evaluate("s", "open:Export", openEmpty).Select(f => f.Id));
        var noBrowser = Agreeing().Where(v => v.View != "Project Browser").ToList();
        Assert.Contains("s | excludedByHand | Project Browser missing", SyncChecks.Evaluate("s", "excludedByHand", noBrowser).Select(f => f.Id));

        // A run set that is not in the dump.
        Assert.Equal(["s | inSet:Explorer:checkedPlates:r1 | Explorer checkedPlates missing"],
            SyncChecks.Evaluate("s", "inSet:Explorer:checkedPlates:r1", Agreeing()).Select(f => f.Id));
    }

    /// <summary>
    /// The whole scenario file, end to end, through SCPBrowser.exe with its window hidden: about two minutes, so opt-in.
    /// Writes the report beside the dump. Fails on an equality that fails outside the red list, and on a red-list entry
    /// that passes ("fixed: remove it from the list").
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
        var ratchet = SyncRedList.Compare(file.RedList, failing);
        Assert.True(ratchet.Holds, ratchet.Message);
    }
}
