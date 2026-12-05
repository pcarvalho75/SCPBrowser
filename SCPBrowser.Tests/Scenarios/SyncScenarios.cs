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
    public double TimeLimitMinutes { get; set; } = 10;
    public SecondProject SecondProject { get; set; } = new();
    public List<SyncScenario> Scenarios { get; set; } = new();
    /// <summary>The equalities that fail today, as <see cref="SyncChecks.Failure.Id"/> gives them.</summary>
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

/// <summary>How project B differs from project A, a second copy of GroundTruth2.</summary>
public sealed class SecondProject
{
    public string PlateName { get; set; } = "Second plate";
    public int ProteinCutoff { get; set; } = 2000;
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
/// line by line.
/// </summary>
public static class SyncChecks
{
    public sealed record Failure(string Scenario, string Check, string Where, string Detail)
    {
        public string Id => $"{Scenario} | {Check} | {Where}";
    }

    public static readonly string[] Known = ["included", "excludedByHand", "plates", "cutoffs", "selection", "view:", "colour:", "plateNamed:", "cutoffValue:", "greyed:"];

    public static bool IsKnown(string check) =>
        Known.Any(k => k.EndsWith(':') ? check.StartsWith(k, StringComparison.Ordinal) && check.Length > k.Length : check == k);

    private static ViewState? Find(IReadOnlyList<ViewState> views, string name) => views.FirstOrDefault(v => v.View == name);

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

    /// <summary>Every failing equality of <paramref name="check"/> on one dump.</summary>
    public static List<Failure> Evaluate(string scenario, string check, IReadOnlyList<ViewState> views)
    {
        var failures = new List<Failure>();
        void Fail(string where, string detail) => failures.Add(new Failure(scenario, check, where, detail));

        var explorer = Find(views, "Explorer");
        var groups = Find(views, "Protein Groups");

        if (check == "included")
        {
            if (explorer == null || !explorer.HasData) { Fail("Explorer", "the Explorer has no data"); return failures; }
            var reference = Included(explorer);
            foreach (var v in views.Where(v => v.View is "Protein Groups" or "Protein Matrix" or "Export" && v.HasData && Open(v)))
            {
                var other = Included(v);
                if (!other.SetEquals(reference))
                    Fail($"{v.View} vs Explorer", $"{other.Count} runs against {reference.Count}: {Differ(other, reference)}");
            }
        }
        else if (check == "excludedByHand")
        {
            var lists = views.Where(v => v.HasData && Open(v) && v.RunSets.ContainsKey("excludedByHand")).ToList();
            var first = lists.FirstOrDefault();
            foreach (var v in lists.Skip(1))
                if (!v.RunSets["excludedByHand"].SequenceEqual(first!.RunSets["excludedByHand"]))
                    Fail($"{v.View} vs {first.View}",
                        $"{v.RunSets["excludedByHand"].Count} against {first.RunSets["excludedByHand"].Count}: {Differ(v.RunSets["excludedByHand"], first.RunSets["excludedByHand"])}");
        }
        else if (check == "plates")
        {
            var withPlates = views.Where(v => v.HasData && Open(v) && v.PlateOfRun.Count > 0).ToList();
            for (int i = 0; i < withPlates.Count; i++)
                for (int j = i + 1; j < withPlates.Count; j++)
                {
                    var a = withPlates[i];
                    var b = withPlates[j];
                    var wrong = a.PlateOfRun.Where(kv => b.PlateOfRun.TryGetValue(kv.Key, out var name) && name != kv.Value)
                        .Select(kv => $"{kv.Key}: {kv.Value} / {b.PlateOfRun[kv.Key]}").ToList();
                    if (wrong.Count > 0)
                        Fail($"{a.View} vs {b.View}", $"{wrong.Count} runs named differently, e.g. {string.Join("; ", wrong.Take(2))}");
                }
        }
        else if (check == "cutoffs")
        {
            if (groups == null) { Fail("Protein Groups", "no Protein Groups view"); return failures; }
            foreach (var (histogram, box) in new[] { ("proteinCutoff", "proteinCutoffBox"), ("upperProteinCutoff", "upperProteinCutoffBox") })
            {
                groups.Facts.TryGetValue(histogram, out var h);
                groups.Facts.TryGetValue(box, out var s);
                if (h != s)
                    Fail($"Protein Groups {histogram} vs {box}", $"{h} against {s}");
            }
        }
        else if (check.StartsWith("cutoffValue:", StringComparison.Ordinal))
        {
            string want = check["cutoffValue:".Length..];
            if (groups == null || !groups.Facts.TryGetValue("proteinCutoffBox", out var box) || box != want)
                Fail("Protein Groups proteinCutoffBox", $"{(groups != null && groups.Facts.TryGetValue("proteinCutoffBox", out var b) ? b : "none")} against {want}");
        }
        else if (check.StartsWith("view:", StringComparison.Ordinal) || check.StartsWith("colour:", StringComparison.Ordinal))
        {
            bool view = check.StartsWith("view:", StringComparison.Ordinal);
            string want = check[(check.IndexOf(':') + 1)..];
            string fact = view ? "viewMode" : "colourMode";
            string? got = explorer != null && explorer.Facts.TryGetValue(fact, out var g) ? g : null;
            if (got != want)
                Fail($"Explorer {fact}", $"{got ?? "none"} against {want}");
        }
        else if (check == "selection")
        {
            foreach (var v in views.Where(v => v.HasData && Open(v)))
            {
                var hidden = v.RunsSelected.Except(v.RunsShown, StringComparer.Ordinal).ToList();
                if (hidden.Count > 0)
                    Fail(v.View, $"{hidden.Count} selected runs it does not show, e.g. {string.Join(", ", hidden.Take(2))}");
            }
        }
        else if (check.StartsWith("greyed:", StringComparison.Ordinal))
        {
            string run = check["greyed:".Length..];
            foreach (var v in views.Where(v => v.View is "Explorer" or "Protein Groups" && v.HasData))
                if (Included(v).Contains(run))
                    Fail(v.View, $"{run} is shown and not greyed out");
        }
        else if (check.StartsWith("plateNamed:", StringComparison.Ordinal))
        {
            string want = check["plateNamed:".Length..];
            foreach (var v in views.Where(v => v.HasData && Open(v) && v.PlateOfRun.Count > 0))
            {
                var other = v.PlateOfRun.Values.Where(n => n != want).Distinct().ToList();
                if (other.Count > 0)
                    Fail(v.View, $"names {string.Join(", ", other.Take(3))} instead of {want}");
            }
        }
        else
        {
            Fail("scenario file", "unknown check");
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

    /// <summary>Copies GroundTruth2 twice into <paramref name="folder"/>; the second copy gets its own plate name and cutoff.</summary>
    public static (string A, string B) PrepareProjects(string folder, SecondProject second)
    {
        string a = ProjectWindow.CopyGroundTruth2(Path.Combine(folder, "A"));
        string b = ProjectWindow.CopyGroundTruth2(Path.Combine(folder, "B"));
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
        SqliteConnection.ClearAllPools();
        return (a, b);
    }

    public static Outcome Run(SyncScenarioFile file, string folder)
    {
        var (a, b) = PrepareProjects(folder, file.SecondProject);
        var actions = new List<object>();
        foreach (var scenario in file.Scenarios)
        {
            foreach (var action in scenario.Actions)
            {
                if (action.Project == "$A") action.Project = a;
                else if (action.Project == "$B") action.Project = b;
                actions.Add(action);
            }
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
                failures.AddRange(SyncChecks.Evaluate(scenario.Name, check, dump.Views));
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
