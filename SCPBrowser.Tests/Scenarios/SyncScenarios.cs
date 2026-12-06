using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.State;

namespace SCPBrowser.Tests.Scenarios;

/// <summary>The scenario file: user switches, each followed by a dump, and the equalities checked on that dump.</summary>
public sealed class SyncScenarioFile
{
    public double TimeLimitMinutes { get; set; } = 40;
    public ScenarioProjects Projects { get; set; } = new();
    public List<SyncScenario> Scenarios { get; set; } = new();
    /// <summary>
    /// The equalities that fail today, as <see cref="SyncChecks.Failure.Id"/> gives them; a ratchet (see
    /// <see cref="SyncRedList"/>) that only shrinks and is empty when every view agrees.
    /// </summary>
    public List<string> RedList { get; set; } = new();

    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    /// <summary>The scenario file kept beside this source file.</summary>
    public static string DefaultPath([CallerFilePath] string source = "") =>
        Path.Combine(Path.GetDirectoryName(source)!, "sync_scenarios.json");

    public static SyncScenarioFile Read(string path) =>
        JsonSerializer.Deserialize<SyncScenarioFile>(File.ReadAllText(path), Options)
        ?? throw new InvalidOperationException($"{path} is empty.");
}

/// <summary>
/// The red list as a ratchet: an equality that fails outside the list fails the run as new, and an entry of the list
/// that passes fails the run as fixed, so a fix removes its line in its own commit and the list only shrinks.
/// </summary>
public static class SyncRedList
{
    public sealed record Outcome(IReadOnlyList<string> NewFailures, IReadOnlyList<string> Fixed)
    {
        public bool Holds => NewFailures.Count == 0 && Fixed.Count == 0;

        /// <summary>One line per new failure, then one per fixed entry; empty when the list holds.</summary>
        public string Message => string.Join(Environment.NewLine,
            NewFailures.Select(id => "new failing equality: " + id)
                .Concat(Fixed.Select(id => "fixed: remove it from the list: " + id)));
    }

    public static Outcome Compare(IEnumerable<string> redList, IEnumerable<string> failing)
    {
        var red = new HashSet<string>(redList, StringComparer.Ordinal);
        var now = new HashSet<string>(failing, StringComparer.Ordinal);
        return new Outcome(
            now.Where(id => !red.Contains(id)).OrderBy(id => id, StringComparer.Ordinal).ToList(),
            red.Where(id => !now.Contains(id)).OrderBy(id => id, StringComparer.Ordinal).ToList());
    }
}

/// <summary>The two copies of GroundTruth2: the contaminants flagged in A, and how B differs from A.</summary>
public sealed class ScenarioProjects
{
    public string PlateName { get; set; } = "Second plate";
    public int ProteinCutoff { get; set; } = 2000;
    /// <summary>Protein groups flagged as contaminants in project A before it is opened (gene names in GroundTruth2).</summary>
    public List<string> ContaminantsOfA { get; set; } = new();
}

public sealed class SyncScenario
{
    public string Name { get; set; } = string.Empty;
    /// <summary>Script actions; "$A" and "$B" in a project stand for the two copies.</summary>
    public List<ScriptAction> Actions { get; set; } = new();
    public List<string> Checks { get; set; } = new();
}

/// <summary>
/// The equalities a dump of every view must satisfy after a user switch. Each failing equality is named by scenario,
/// check and the two views (or the view and the value) that disagree, so a report and a red list can be compared
/// line by line. A check never passes by skipping: a view it needs that is missing from the dump, has no data, or lacks
/// the field the check reads is a failure of its own ("... | missing").
/// </summary>
public static class SyncChecks
{
    public sealed record Failure(string Scenario, string Check, string Where, string Detail)
    {
        public string Id => $"{Scenario} | {Check} | {Where}";
    }

    /// <summary>
    /// Check names; the ones ending in ':' take a value. included, excludedByHand, plates, cutoffs and selection compare
    /// views; cutoffValue, upperCutoffValue, view, colour, plateNamed, open, greyed, kept, notShown and inSet
    /// (view:set:run) check that a switch reached the views it should.
    /// </summary>
    public static readonly string[] Known =
    [
        "included", "excludedByHand", "plates", "cutoffs", "selection", "view:", "colour:", "plateNamed:", "cutoffValue:",
        "upperCutoffValue:", "greyed:", "kept:", "notShown:", "inSet:", "open:",
    ];

    // Views that always hold the project's data once it is open; the other two hold it once opened.
    private static readonly string[] Always = ["Explorer", "Protein Groups", "Protein Matrix"];

    public static bool IsKnown(string check) =>
        Known.Any(k => k.EndsWith(':') ? check.StartsWith(k, StringComparison.Ordinal) && check.Length > k.Length : check == k);

    private static bool Open(ViewState v) => !v.Facts.TryGetValue("open", out var open) || open == "True";

    // Runs a view shows and does not grey out.
    private static SortedSet<string> Included(ViewState v) =>
        new(v.RunsShown.Except(v.RunsExcluded, StringComparer.Ordinal), StringComparer.Ordinal);

    private static string Differ(IEnumerable<string> a, IEnumerable<string> b)
    {
        var onlyA = a.Except(b, StringComparer.Ordinal).ToList();
        var onlyB = b.Except(a, StringComparer.Ordinal).ToList();
        string Sample(List<string> s) => s.Count == 0 ? "none" : string.Join(", ", s.Take(3)) + (s.Count > 3 ? $" and {s.Count - 3} more" : "");
        return $"{onlyA.Count} only in the first ({Sample(onlyA)}), {onlyB.Count} only in the second ({Sample(onlyB)})";
    }

    /// <summary>
    /// Every failing equality of <paramref name="check"/> on one dump. <paramref name="shownViews"/> names the views whose
    /// tab was shown during the scenario (the one selected when it began included): a view that follows the session
    /// only when shown must have caught up by then.
    /// </summary>
    public static List<Failure> Evaluate(string scenario, string check, IReadOnlyList<ViewState> views,
        IReadOnlySet<string>? shownViews = null)
    {
        var failures = new List<Failure>();
        void Fail(string where, string detail) => failures.Add(new Failure(scenario, check, where, detail));

        // The view, with data; a failure "<view> missing" when the dump lacks it or it holds no data.
        ViewState? Need(string name)
        {
            var v = views.FirstOrDefault(x => x.View == name);
            if (v == null) { Fail($"{name} missing", "the view is not in the dump"); return null; }
            if (!v.HasData) { Fail($"{name} missing", "the view holds no data"); return null; }
            return v;
        }

        // The views a comparison reads: the three that always hold data, and the Project Browser and the export panel
        // when they are open (open with no data is a failure). The Project Browser takes part only where asked.
        List<ViewState> Compared(bool withProjectBrowser)
        {
            var list = new List<ViewState>();
            foreach (string name in Always)
                if (Need(name) is { } v) list.Add(v);
            foreach (string name in withProjectBrowser ? new[] { "Project Browser", "Export" } : new[] { "Export" })
            {
                var v = views.FirstOrDefault(x => x.View == name);
                if (v == null) { Fail($"{name} missing", "the view is not in the dump"); continue; }
                if (v.Facts.TryGetValue("open", out var open) && open == "True")
                {
                    if (!v.HasData) Fail($"{name} missing", "open, but it holds no data");
                    else list.Add(v);
                }
            }
            return list;
        }

        string? Fact(ViewState v, string key)
        {
            if (v.Facts.TryGetValue(key, out var value)) return value;
            Fail($"{v.View} {key} missing", "the dump has no such fact");
            return null;
        }

        string[] Args(int n)
        {
            var parts = check[(check.IndexOf(':') + 1)..].Split(':', n);
            return parts.Length == n ? parts : [];
        }

        string name = check.Contains(':') ? check[..(check.IndexOf(':') + 1)] : check;
        switch (name)
        {
            case "included":
            {
                // The Protein Groups and the Protein Matrix follow the project's filtered data, whatever the Explorer's
                // legend or lasso greys: the runs the filter pass kept, as the dump's Cohort view reads them from the
                // filter service (not the Explorer's own copies, which a refresh that did not run would leave stale).
                // The export panel follows the Explorer's selection: its selected runs less those excluded by hand, as
                // the Explorer hands them over; with none selected the Explorer hands over nothing and the export
                // derives its runs itself, from the populations ticked, which the Explorer shows ungreyed.
                var compared = Compared(withProjectBrowser: false);
                var explorer = compared.FirstOrDefault(v => v.View == "Explorer");
                if (explorer == null) break;
                SortedSet<string>? filtered = null;
                if (compared.Any(v => v.View is "Protein Groups" or "Protein Matrix") && Need("Cohort") is { } cohort)
                    filtered = new SortedSet<string>(cohort.RunsShown, StringComparer.Ordinal);
                foreach (var v in compared.Where(v => v != explorer))
                {
                    // A view that follows the session only when it is shown says behind=true while it has not been
                    // shown since the data changed; it is compared once shown. Shown during the scenario and still
                    // behind, it did not catch up.
                    if (v.Facts.TryGetValue("behind", out var behind) && behind == "true")
                    {
                        if (shownViews?.Contains(v.View) == true)
                            Fail($"{v.View} behind", "shown during the scenario, yet still behind the data");
                        continue;
                    }
                    SortedSet<string>? reference = filtered;
                    if (v.View == "Export")
                    {
                        if (!explorer.RunSets.TryGetValue("excludedByHand", out var byHand))
                        {
                            Fail("Explorer excludedByHand missing", "the dump has no such run set");
                            continue;
                        }
                        var selection = new SortedSet<string>(explorer.RunsSelected.Except(byHand, StringComparer.Ordinal), StringComparer.Ordinal);
                        bool exportTookSelection = v.RunsSelected.Count > 0;
                        if (selection.Count > 0 && !exportTookSelection)
                        {
                            Fail($"{v.View} vs Explorer", $"the export derived its runs itself although the Explorer selects {selection.Count}");
                            continue;
                        }
                        if (selection.Count == 0 && exportTookSelection)
                        {
                            Fail($"{v.View} vs Explorer", $"the export keeps a selection of {v.RunsSelected.Count} the Explorer no longer has");
                            continue;
                        }
                        reference = selection.Count > 0 ? selection : Included(explorer);
                    }
                    if (reference == null) continue;
                    var other = Included(v);
                    if (!other.SetEquals(reference))
                        Fail($"{v.View} vs Explorer", $"{other.Count} runs against {reference.Count}: {Differ(other, reference)}");
                }
                break;
            }
            case "excludedByHand":
            {
                var lists = new List<ViewState>();
                foreach (var v in Compared(withProjectBrowser: true).Where(v => v.View != "Protein Matrix"))
                {
                    if (v.RunSets.ContainsKey("excludedByHand")) lists.Add(v);
                    else Fail($"{v.View} excludedByHand missing", "the view lists no hand exclusions");
                }
                foreach (var v in lists.Skip(1))
                    if (!v.RunSets["excludedByHand"].SequenceEqual(lists[0].RunSets["excludedByHand"]))
                        Fail($"{v.View} vs {lists[0].View}",
                            $"{v.RunSets["excludedByHand"].Count} against {lists[0].RunSets["excludedByHand"].Count}: {Differ(v.RunSets["excludedByHand"], lists[0].RunSets["excludedByHand"])}");
                break;
            }
            case "plates":
            case "plateNamed:":
            {
                // Every view that names plates must name the plate of each run it shows.
                var withPlates = new List<ViewState>();
                foreach (var v in Compared(withProjectBrowser: true).Where(v => v.View != "Protein Matrix"))
                {
                    var unnamed = v.RunsShown.Where(r => !v.PlateOfRun.ContainsKey(r)).ToList();
                    if (unnamed.Count > 0)
                        Fail($"{v.View} plates missing", $"{unnamed.Count} shown runs have no plate name, e.g. {string.Join(", ", unnamed.Take(2))}");
                    withPlates.Add(v);
                }
                if (name == "plateNamed:")
                {
                    string want = check["plateNamed:".Length..];
                    foreach (var v in withPlates)
                    {
                        var other = v.PlateOfRun.Values.Where(n => n != want).Distinct().ToList();
                        if (other.Count > 0)
                            Fail(v.View, $"names {string.Join(", ", other.Take(3))} instead of {want}");
                    }
                    break;
                }
                for (int i = 0; i < withPlates.Count; i++)
                    for (int j = i + 1; j < withPlates.Count; j++)
                    {
                        var a = withPlates[i];
                        var b = withPlates[j];
                        var wrong = a.PlateOfRun.Where(kv => b.PlateOfRun.TryGetValue(kv.Key, out var n) && n != kv.Value)
                            .Select(kv => $"{kv.Key}: {kv.Value} / {b.PlateOfRun[kv.Key]}").ToList();
                        if (wrong.Count > 0)
                            Fail($"{a.View} vs {b.View}", $"{wrong.Count} runs named differently, e.g. {string.Join("; ", wrong.Take(2))}");
                    }
                break;
            }
            case "cutoffs":
            {
                if (Need("Protein Groups") is not { } groups) break;
                foreach (var (histogram, box) in new[] { ("proteinCutoff", "proteinCutoffBox"), ("upperProteinCutoff", "upperProteinCutoffBox") })
                {
                    string? h = Fact(groups, histogram);
                    string? s = Fact(groups, box);
                    if (h != null && s != null && h != s)
                        Fail($"Protein Groups {histogram} vs {box}", $"{h} against {s}");
                }
                break;
            }
            case "cutoffValue:":
            case "upperCutoffValue:":
            {
                if (Need("Protein Groups") is not { } groups) break;
                string want = check[name.Length..];
                foreach (string key in name == "cutoffValue:" ? new[] { "proteinCutoff", "proteinCutoffBox" } : new[] { "upperProteinCutoff", "upperProteinCutoffBox" })
                    if (Fact(groups, key) is string got && got != want)
                        Fail($"Protein Groups {key}", $"{got} against {want}");
                break;
            }
            case "selection":
            {
                foreach (var v in Compared(withProjectBrowser: true))
                {
                    var hidden = v.RunsSelected.Except(v.RunsShown, StringComparer.Ordinal).ToList();
                    if (hidden.Count > 0)
                        Fail(v.View, $"{hidden.Count} selected runs it does not show, e.g. {string.Join(", ", hidden.Take(2))}");
                }
                break;
            }
            case "greyed:":
            case "kept:":
            case "notShown:":
            {
                string run = check[name.Length..];
                foreach (string view in new[] { "Explorer", "Protein Groups" })
                {
                    if (Need(view) is not { } v) continue;
                    bool shown = v.RunsShown.Contains(run);
                    bool kept = Included(v).Contains(run);
                    if (name == "greyed:" && kept) Fail(view, $"{run} is shown and not greyed out");
                    if (name == "kept:" && !kept) Fail(view, $"{run} is {(shown ? "greyed out" : "not shown")}");
                    if (name == "notShown:" && shown) Fail(view, $"{run} is shown");
                }
                break;
            }
            case "inSet:":
            {
                var a = Args(3);
                if (a.Length == 0) { Fail("scenario file", "inSet needs view:set:run"); break; }
                if (Need(a[0]) is not { } v) break;
                if (!v.RunSets.TryGetValue(a[1], out var set)) Fail($"{a[0]} {a[1]} missing", "the view has no such run set");
                else if (!set.Contains(a[2])) Fail($"{a[0]} {a[1]}", $"{a[2]} is not in it ({set.Count} runs are)");
                break;
            }
            case "open:":
            {
                string view = check[name.Length..];
                var v = views.FirstOrDefault(x => x.View == view);
                if (v == null) { Fail($"{view} missing", "the view is not in the dump"); break; }
                if (Fact(v, "open") is string open && open != "True") Fail(view, "not open");
                else if (!v.HasData) Fail(view, "open, but it holds no data");
                break;
            }
            case "view:":
            case "colour:":
            {
                if (Need("Explorer") is not { } explorer) break;
                string want = check[name.Length..];
                string fact = name == "view:" ? "viewMode" : "colourMode";
                if (Fact(explorer, fact) is string got && got != want)
                    Fail($"Explorer {fact}", $"{got} against {want}");
                break;
            }
            default:
                Fail("scenario file", "unknown check");
                break;
        }
        return failures;
    }
}

/// <summary>
/// Runs the scenario file through the application's windowless script runner on two copies of GroundTruth2 and
/// evaluates its equalities on the dumps.
/// </summary>
internal static class SyncScenarioRunner
{
    public sealed record Outcome(ChildProcess.Result Process, ScriptReport? Report, List<SyncChecks.Failure> Failures,
        List<string> NotDumped, string ReportText, string ReportPath);

    private static readonly JsonSerializerOptions ReadReport = new() { PropertyNameCaseInsensitive = true };

    /// <summary>
    /// Copies GroundTruth2 twice into <paramref name="folder"/>: A with the contaminants flagged, B with its own plate name
    /// and saved protein cutoff.
    /// </summary>
    public static (string A, string B) PrepareProjects(string folder, ScenarioProjects second)
    {
        string a = ProjectWindow.CopyGroundTruth2(Path.Combine(folder, "A"));
        string b = ProjectWindow.CopyGroundTruth2(Path.Combine(folder, "B"));
        if (second.ContaminantsOfA.Count > 0)
        {
            var db = new ProjectDatabaseService(a);
            db.EnsureProteinContaminantsTableExistsAsync().GetAwaiter().GetResult();
            db.SaveContaminantsAsync(new HashSet<string>(second.ContaminantsOfA, StringComparer.OrdinalIgnoreCase)).GetAwaiter().GetResult();
        }
        using (var connection = new SqliteConnection($"Data Source={b}"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE plates SET plate_name = $name; " +
                                  "INSERT INTO project_settings (setting_key, setting_value) VALUES ('ProteinCutoff', $cutoff) " +
                                  "ON CONFLICT(setting_key) DO UPDATE SET setting_value = $cutoff;";
            command.Parameters.AddWithValue("$name", second.PlateName);
            command.Parameters.AddWithValue("$cutoff", second.ProteinCutoff.ToString(System.Globalization.CultureInfo.InvariantCulture));
            command.ExecuteNonQuery();
        }
        SqlitePools.Release(a, b);
        return (a, b);
    }

    public static Outcome Run(SyncScenarioFile file, string folder)
    {
        var (a, b) = PrepareProjects(folder, file.Projects);
        var actions = new List<object>();
        // The tabs each scenario showed: the one selected when it began, and every one it selected.
        var shownIn = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        string? selectedTab = null;
        foreach (var scenario in file.Scenarios)
        {
            var shown = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (selectedTab != null) shown.Add(selectedTab);
            foreach (var action in scenario.Actions)
            {
                if (action.Project == "$A") action.Project = a;
                else if (action.Project == "$B") action.Project = b;
                if (string.Equals(action.Do, "showTab", StringComparison.OrdinalIgnoreCase) && action.Tab != null)
                    shown.Add(selectedTab = action.Tab);
                actions.Add(action);
            }
            shownIn[scenario.Name] = shown;
            actions.Add(new ScriptAction { Do = "dump", Label = scenario.Name });
        }
        string scriptPath = Path.Combine(folder, "sync_scenarios.script.json");
        File.WriteAllText(scriptPath, JsonSerializer.Serialize(new { timeLimitMinutes = file.TimeLimitMinutes, actions },
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull, WriteIndented = true }));
        string dumpPath = Path.Combine(folder, "out", "state.json");

        var process = ChildProcess.Run(Path.Combine(AppContext.BaseDirectory, "SCPBrowser.exe"),
            ["--script", scriptPath, "--dump", dumpPath], TimeSpan.FromMinutes(file.TimeLimitMinutes + 2));

        ScriptReport? report = File.Exists(dumpPath)
            ? JsonSerializer.Deserialize<ScriptReport>(File.ReadAllText(dumpPath), ReadReport)
            : null;

        var failures = new List<SyncChecks.Failure>();
        var notDumped = new List<string>();
        foreach (var scenario in file.Scenarios)
        {
            var dump = report?.Dumps.FirstOrDefault(d => d.Label == scenario.Name);
            if (dump == null) { notDumped.Add(scenario.Name); continue; }
            foreach (var check in scenario.Checks)
                failures.AddRange(SyncChecks.Evaluate(scenario.Name, check, dump.Views, shownIn[scenario.Name]));
        }

        var text = new StringBuilder();
        text.AppendLine("# Sync scenarios on GroundTruth2");
        text.AppendLine();
        text.AppendLine($"Runner exit code {report?.ExitCode.ToString() ?? "none (no dump)"}, process exit {process.ExitCode}, {process.Elapsed.TotalSeconds:0} s, window seen: {process.WindowSeen}, timed out: {process.TimedOut}.");
        if (!string.IsNullOrEmpty(report?.Error)) text.AppendLine($"Runner error: {report.Error}");
        foreach (var step in report?.Steps.Where(s => !s.Ok) ?? [])
            text.AppendLine($"Step {step.Index} ({step.Action.Do}) failed: {step.Error}");
        foreach (var box in report?.MessageBoxes ?? [])
            text.AppendLine($"Message box at step {box.Step}: {box.Title}: {box.Text.Replace("\r", " ").Replace("\n", " ")} -> {box.Answer}");
        text.AppendLine();
        foreach (var scenario in file.Scenarios)
        {
            text.AppendLine($"## {scenario.Name}");
            if (notDumped.Contains(scenario.Name)) { text.AppendLine("- no dump: the run stopped before this point"); continue; }
            var dump = report!.Dumps.First(d => d.Label == scenario.Name);
            text.AppendLine($"- tabs shown: {string.Join(", ", shownIn[scenario.Name].Order(StringComparer.Ordinal))}");
            foreach (var v in dump.Views)
                text.AppendLine($"- {v.View}: {(v.HasData ? $"{v.RunsShown.Count} shown, {v.RunsExcluded.Count} greyed, {v.RunsSelected.Count} selected" : "no data")}" +
                                (v.Facts.Count > 0 ? "; " + string.Join(", ", v.Facts.Select(kv => $"{kv.Key}={kv.Value}")) : ""));
            var mine = failures.Where(f => f.Scenario == scenario.Name).ToList();
            if (mine.Count == 0) text.AppendLine("- every equality holds");
            foreach (var f in mine)
                text.AppendLine($"- FAILS {f.Check}, {f.Where}: {f.Detail}");
            text.AppendLine();
        }
        string reportPath = Path.Combine(folder, "sync_report.md");
        File.WriteAllText(reportPath, text.ToString());
        return new Outcome(process, report, failures, notDumped, text.ToString(), reportPath);
    }
}
