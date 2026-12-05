using System.Globalization;
using System.Text;
using System.Text.Json;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.State;
using Xunit.Abstractions;

namespace SCPBrowser.Tests.Scenarios;

/// <summary>
/// Baseline timings: the application opens GroundTruth2 and a generated project of 3,000 runs by 5,000 proteins through
/// its windowless script runner with the timing log on, shows the Explorer, computes PCA and UMAP, and closes. The table
/// of the logged stages is the reference later speed changes are measured against.
/// </summary>
public class BaselineTimingTests(ITestOutputHelper output)
{
    private sealed record Timed(string Name, string Detail, ChildProcess.Result Process, ScriptReport? Report, List<(string Stage, double Ms, string Detail)> Lines);

    private static List<(string Stage, double Ms, string Detail)> ReadPerfLog(string path)
    {
        var lines = new List<(string, double, string)>();
        if (!File.Exists(path))
            return lines;
        foreach (string line in File.ReadAllLines(path))
        {
            var parts = line.Split('\t');
            if (parts.Length >= 3 && double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out double ms))
                lines.Add((parts[1], ms, parts.Length > 3 ? parts[3] : string.Empty));
        }
        return lines;
    }

    private static Timed Time(string name, string detail, string project, string folder)
    {
        string script = Path.Combine(folder, $"{name}.script.json");
        File.WriteAllText(script, JsonSerializer.Serialize(new
        {
            timeLimitMinutes = 40,
            actions = new object[]
            {
                new { @do = "open", project },
                new { @do = "showTab", tab = "Explorer" },
                new { @do = "setView", mode = "PCA" },
                new { @do = "setView", mode = "UMAP" },
            },
        }));
        string dump = Path.Combine(folder, $"{name}.state.json");
        string perf = Path.Combine(folder, $"{name}.perf.log");
        var process = ChildProcess.Run(Path.Combine(AppContext.BaseDirectory, "SCPBrowser.exe"),
            ["--script", script, "--dump", dump, "--perf", perf], TimeSpan.FromMinutes(45));
        var report = File.Exists(dump)
            ? JsonSerializer.Deserialize<ScriptReport>(File.ReadAllText(dump), new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
            : null;
        return new Timed(name, detail, process, report, ReadPerfLog(perf));
    }

    private static string Cell(Timed t, string stage)
    {
        var lines = t.Lines.Where(l => l.Stage == stage).ToList();
        if (lines.Count == 0) return "";
        double sum = lines.Sum(l => l.Ms);
        return lines.Count == 1
            ? sum.ToString("N0", CultureInfo.InvariantCulture)
            : $"{sum.ToString("N0", CultureInfo.InvariantCulture)} ({lines.Count} passes, longest {lines.Max(l => l.Ms).ToString("N0", CultureInfo.InvariantCulture)})";
    }

    private static string Step(Timed t, int index) =>
        t.Report?.Steps.FirstOrDefault(s => s.Index == index) is { } s
            ? s.Milliseconds.ToString("N0", CultureInfo.InvariantCulture) + (s.Ok ? "" : " (failed)")
            : "";

    [BenchmarkFact]
    [Trait(TestCategory.Name, TestCategory.Slow)]
    public async Task BaselineTimingsForGroundTruth2AndALargeProject()
    {
        string folder = TestData.NewScratchFolder("baseline");
        string gt2 = ProjectWindow.CopyGroundTruth2(Path.Combine(folder, "gt2"));
        var small = Time("gt2", "GroundTruth2 (113 runs, 3,008 genes)", gt2, folder);

        var watch = System.Diagnostics.Stopwatch.StartNew();
        var (large, rows) = await LargeProject.CreateAsync(Path.Combine(folder, "large"));
        await new ProjectDatabaseService(large).SetSettingAsync("dimred.ShowPcaView", "True");
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        output.WriteLine($"generated the large project in {watch.Elapsed.TotalSeconds:0} s: {rows:N0} precursor rows");
        var big = Time("large", $"generated, 3,000 runs by 5,000 proteins on 8 plates, {rows:N0} rows", large, folder);

        var runs = new[] { small, big };
        var stages = runs.SelectMany(t => t.Lines.Select(l => l.Stage)).Distinct().ToList();
        var text = new StringBuilder();
        text.AppendLine("# Baseline timings");
        text.AppendLine();
        text.AppendLine($"Measured {DateTime.Now:yyyy-MM-dd HH:mm} on this machine with other work running, through `SCPBrowser.exe --script --perf` (window hidden): open the project, show the Explorer, PCA view, UMAP view, close. Milliseconds from the app's timing log; a stage logged several times is summed. New projects carry the new-project embedding settings (measured-value scaling, 20% detection floor); GroundTruth2 keeps its stored ones.");
        text.AppendLine();
        text.AppendLine("| Stage | " + string.Join(" | ", runs.Select(t => t.Detail)) + " |");
        text.AppendLine("|---|" + string.Join("|", runs.Select(_ => "---:")) + "|");
        foreach (string stage in stages)
            text.AppendLine($"| {stage} | " + string.Join(" | ", runs.Select(t => Cell(t, stage))) + " |");
        text.AppendLine("| script step: open | " + string.Join(" | ", runs.Select(t => Step(t, 0))) + " |");
        text.AppendLine("| script step: show Explorer | " + string.Join(" | ", runs.Select(t => Step(t, 1))) + " |");
        text.AppendLine("| script step: PCA view | " + string.Join(" | ", runs.Select(t => Step(t, 2))) + " |");
        text.AppendLine("| script step: UMAP view | " + string.Join(" | ", runs.Select(t => Step(t, 3))) + " |");
        text.AppendLine("| whole process | " + string.Join(" | ", runs.Select(t => t.Process.Elapsed.TotalMilliseconds.ToString("N0", CultureInfo.InvariantCulture))) + " |");
        text.AppendLine();
        foreach (var t in runs)
            text.AppendLine($"{t.Name}: runner exit {t.Report?.ExitCode.ToString() ?? "none"}, window seen {t.Process.WindowSeen}, timed out {t.Process.TimedOut}" +
                            (t.Report?.Error is string e && e.Length > 0 ? $", error: {e}" : ""));
        output.WriteLine(text.ToString());

        string outFolder = Environment.GetEnvironmentVariable("SCPBROWSER_PERF_OUT") is string o && o.Length > 0 ? o : folder;
        File.WriteAllText(Path.Combine(outFolder, "perf-baseline.md"), text.ToString());
        foreach (var t in runs)
            if (File.Exists(Path.Combine(folder, $"{t.Name}.perf.log")))
                File.Copy(Path.Combine(folder, $"{t.Name}.perf.log"), Path.Combine(outFolder, $"perf-baseline-{t.Name}.log"), overwrite: true);

        Assert.All(runs, t =>
        {
            Assert.False(t.Process.WindowSeen, $"{t.Name}: a window was shown");
            Assert.False(t.Process.TimedOut, $"{t.Name}: did not end in time");
            Assert.NotNull(t.Report);
            Assert.All(t.Report!.Steps, s => Assert.True(s.Ok, $"{t.Name} step {s.Index}: {s.Error}"));
            Assert.Contains(t.Lines, l => l.Stage == "pca");
            Assert.Contains(t.Lines, l => l.Stage == "umap");
        });
    }

    [Fact]
    public async Task LargeProjectGeneratorWritesAProjectTheReaderOpens()
    {
        // The generator at a size a test can afford: the reader sees every run, plate and condition it wrote.
        string folder = TestData.NewScratchFolder("large-small");
        var (project, rows) = await LargeProject.CreateAsync(folder, runs: 40, proteins: 60, seed: 7);
        var data = await new ParquetDataService(project).LoadParquetFileAsync(Path.Combine(folder, "imports", "report.parquet"), Views.SyntheticReport.Mapping);
        var stored = await new ParquetDataService(project).GetRawFilesAsync();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();

        Assert.Equal(40, data.RawFileNames.Count);
        Assert.Equal(rows, data.ProteinCountPerFile.Values.Sum());
        Assert.Equal(40, stored.Count);
        Assert.Equal(LargeProject.Plates, stored.Select(r => r.PlateId).Distinct().Count());
        Assert.Equal(LargeProject.Conditions.Length, stored.Select(r => r.BiologicalCondition).Distinct().Count());
    }
}
