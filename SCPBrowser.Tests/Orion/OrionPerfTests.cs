using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.State;
using SCPBrowser.Tests.Views;
using Xunit.Abstractions;

namespace SCPBrowser.Tests.Orion;

/// <summary>
/// Speed and memory of an Orion project: the 30-cell Parallax result is imported into a new project (in this process,
/// its working set read every 20 ms) and the project is reopened by the program itself (SCPBrowser.exe with a script and
/// the timing log, window hidden), beside a DIA-NN report that holds the same identified rows, imported and reopened the
/// same way on the same machine. The table goes to SCPBROWSER_PERF_OUT (or the test's scratch folder) as orion-perf.md.
/// </summary>
public sealed class OrionPerfTests(ITestOutputHelper output)
{
    private sealed record Measured(TimeSpan Wall, TimeSpan Processor, long PeakAbove);

    /// <summary>Runs <paramref name="work"/> and reads its wall time, this process's processor time and its working set's peak above the start.</summary>
    private static async Task<Measured> MeasureAsync(Func<Task> work)
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        using var self = Process.GetCurrentProcess();
        self.Refresh();
        long before = self.WorkingSet64, peak = before;
        var processor = self.TotalProcessorTime;
        using var stop = new CancellationTokenSource();
        var sampler = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                lock (self)
                {
                    self.Refresh();
                    peak = Math.Max(peak, self.WorkingSet64);
                }
                try { await Task.Delay(20, stop.Token); } catch (OperationCanceledException) { }
            }
        });
        var watch = Stopwatch.StartNew();
        await work();
        watch.Stop();
        stop.Cancel();
        await sampler;
        lock (self)
        {
            self.Refresh();
            peak = Math.Max(peak, self.WorkingSet64);
            return new Measured(watch.Elapsed, self.TotalProcessorTime - processor, peak - before);
        }
    }

    /// <summary>
    /// The rows SCPBrowser's Orion reader counts, as DIA-NN report rows: run, the group they count toward, cleaned peptide,
    /// precursor amount (a missing one as 0, which adds nothing, as a DIA-NN report has no missing quantity) and genes.
    /// </summary>
    private static List<ReportRow> CountedRows(string orn)
    {
        var rows = new List<ReportRow>();
        OrionResultReader.ReadCountedRows(orn, null, row => rows.Add(new ReportRow(row.Run, row.ProteinGroup, row.Peptide,
            double.IsFinite(row.PrecursorAmount) ? row.PrecursorAmount : 0, Genes: row.ProteinGroup.Length > 0 ? row.Genes : "")));
        return rows;
    }

    private sealed record Project(string Path, string Imports, int Plate);

    private static async Task<Project> NewProjectAsync(string folder)
    {
        string imports = Path.Combine(folder, "imports");
        Directory.CreateDirectory(imports);
        string project = Path.Combine(folder, "project.db");
        await new ProjectDatabaseService(project).CreateProjectAsync(Path.GetFileName(folder), "");
        int plate = await new PlateService(project).CreatePlateAsync(new PlateInfo { PlateName = "Plate 1" });
        SqlitePools.Release(project);
        return new Project(project, imports, plate);
    }

    /// <summary>The import dialog's write: the copy staged in the imports folder, read and recorded, put in place before the commit.</summary>
    private static async Task ImportAsync(Project project, string source, string engine, IReadOnlyList<string> runs)
    {
        string target = Path.Combine(project.Imports, Path.GetFileName(source));
        string staged = SearchResultFormat.FreeSiblingPath(target, ".importing");
        File.Copy(source, staged);
        var service = new ParquetDataService(project.Path);
        var record = new ParquetImportInfo
        {
            PlateId = project.Plate, FileName = Path.GetFileName(source), FileHash = service.CalculateFileHash(staged),
            ImportTimestamp = DateTime.Now, CellCount = runs.Count, ColumnMappingJson = engine == SearchEngines.Orion ? "{}"
                : JsonSerializer.Serialize(ColumnMapping.CreateDiannDefault()), Engine = engine,
        };
        var runInfos = runs.Select(r => new RawFileInfo { RawFileName = r, PlateId = project.Plate, BiologicalCondition = "MCF-7" }).ToList();
        await service.WriteImportAsync(record, runInfos, staged, replacedImportId: null, beforeCommit: () =>
        {
            File.Move(staged, target);
            return Task.CompletedTask;
        });
        SqlitePools.Release(project.Path);
    }

    private sealed record Reopened(ChildProcess.Result Process, ScriptReport? Report, Dictionary<string, double> Stages);

    /// <summary>Opens the project in the program itself, window hidden, with the timing log on.</summary>
    private static Reopened Reopen(string name, Project project, string folder)
    {
        string script = Path.Combine(folder, $"{name}.script.json");
        File.WriteAllText(script, JsonSerializer.Serialize(new { timeLimitMinutes = 20, actions = new object[] { new { @do = "open", project = project.Path } } }));
        string dump = Path.Combine(folder, $"{name}.state.json"), perf = Path.Combine(folder, $"{name}.perf.log");
        var process = ChildProcess.Run(Path.Combine(AppContext.BaseDirectory, "SCPBrowser.exe"), ["--script", script, "--dump", dump, "--perf", perf],
            TimeSpan.FromMinutes(25));
        var report = File.Exists(dump)
            ? JsonSerializer.Deserialize<ScriptReport>(File.ReadAllText(dump), new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
            : null;
        var stages = new Dictionary<string, double>(StringComparer.Ordinal);
        if (File.Exists(perf))
            foreach (var parts in File.ReadAllLines(perf).Select(l => l.Split('\t')).Where(p => p.Length >= 3))
                if (double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out double ms))
                    stages[parts[1]] = stages.GetValueOrDefault(parts[1]) + ms;
        return new Reopened(process, report, stages);
    }

    private static string Seconds(TimeSpan t) => t.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture);
    private static string Megabytes(long bytes) => (bytes / 1048576.0).ToString("N0", CultureInfo.InvariantCulture);

    [OrionDataFact]
    [Trait(TestCategory.Name, TestCategory.Slow)]
    public async Task TheThirtyCellResultImportsAndReopensBesideADiannReportOfItsRows()
    {
        string orn = OrionData.PathOf(OrionData.ThirtyCells);
        string folder = TestData.NewScratchFolder("orionperf");
        var runs = OrionResultReader.Describe(orn).Runs;
        var rows = CountedRows(orn);
        string report = Path.Combine(folder, "p669-as-diann-report.parquet");
        await SyntheticReport.WriteAsync(report, rows);

        var orionProject = await NewProjectAsync(Path.Combine(folder, "orion"));
        var diannProject = await NewProjectAsync(Path.Combine(folder, "diann"));
        var diannImport = await MeasureAsync(() => ImportAsync(diannProject, report, SearchEngines.DiaNn, runs));
        var orionImport = await MeasureAsync(() => ImportAsync(orionProject, orn, SearchEngines.Orion, runs));
        var diannOpen = Reopen("diann", diannProject, folder);
        var orionOpen = Reopen("orion", orionProject, folder);

        var text = new StringBuilder();
        text.AppendLine($"Measured {DateTime.Now:yyyy-MM-dd HH:mm} on {Environment.MachineName} ({Environment.ProcessorCount} logical processors), other work running.");
        text.AppendLine($"Orion: {OrionData.ThirtyCells}, {new FileInfo(orn).Length:N0} bytes, {runs.Count} runs, {rows.Count:N0} rows SCPBrowser reads (OrionMS.OrnReader 3.1.0's matrix rules).");
        text.AppendLine($"DIA-NN: the same rows written as a DIA-NN report (Run, Protein.Group, Stripped.Sequence, Precursor.Quantity, Genes, q-values 0.001), {new FileInfo(report).Length:N0} bytes, read by the DIA-NN reader.");
        text.AppendLine();
        text.AppendLine("| | Orion | DIA-NN |");
        text.AppendLine("|---|---:|---:|");
        text.AppendLine($"| import: wall s | {Seconds(orionImport.Wall)} | {Seconds(diannImport.Wall)} |");
        text.AppendLine($"| import: processor s | {Seconds(orionImport.Processor)} | {Seconds(diannImport.Processor)} |");
        text.AppendLine($"| import: working set peak above start, MB | {Megabytes(orionImport.PeakAbove)} | {Megabytes(diannImport.PeakAbove)} |");
        text.AppendLine($"| reopen: whole process wall s | {Seconds(orionOpen.Process.Elapsed)} | {Seconds(diannOpen.Process.Elapsed)} |");
        text.AppendLine($"| reopen: processor s | {Seconds(orionOpen.Process.ProcessorTime)} | {Seconds(diannOpen.Process.ProcessorTime)} |");
        text.AppendLine($"| reopen: peak working set, MB | {Megabytes(orionOpen.Process.PeakWorkingSet)} | {Megabytes(diannOpen.Process.PeakWorkingSet)} |");
        foreach (string stage in orionOpen.Stages.Keys.Union(diannOpen.Stages.Keys))
            text.AppendLine($"| reopen: {stage} stage ms | {orionOpen.Stages.GetValueOrDefault(stage):N0} | {diannOpen.Stages.GetValueOrDefault(stage):N0} |");
        text.AppendLine();
        foreach (var (name, open) in new[] { ("orion", orionOpen), ("diann", diannOpen) })
            text.AppendLine($"{name}: exit {open.Report?.ExitCode.ToString(CultureInfo.InvariantCulture) ?? "none"}, window seen {open.Process.WindowSeen}, " +
                            $"timed out {open.Process.TimedOut}, message boxes {open.Report?.MessageBoxes.Count ?? 0}" +
                            (open.Report?.Error is string e && e.Length > 0 ? $", error: {e}" : ""));
        output.WriteLine(text.ToString());
        string outFolder = Environment.GetEnvironmentVariable("SCPBROWSER_PERF_OUT") is string o && o.Length > 0 ? o : folder;
        File.WriteAllText(Path.Combine(outFolder, "orion-perf.md"), text.ToString());
        foreach (string file in new[] { "orion.perf.log", "diann.perf.log", "orion.state.json", "diann.state.json" })
            if (File.Exists(Path.Combine(folder, file)))
                File.Copy(Path.Combine(folder, file), Path.Combine(outFolder, "orion-perf-" + file), overwrite: true);

        foreach (var open in new[] { orionOpen, diannOpen })
        {
            Assert.False(open.Process.WindowSeen, "a window was shown");
            Assert.False(open.Process.TimedOut, "the reopen did not end in time");
            Assert.NotNull(open.Report);
            Assert.All(open.Report!.Steps, s => Assert.True(s.Ok, s.Error));
        }
    }
}
