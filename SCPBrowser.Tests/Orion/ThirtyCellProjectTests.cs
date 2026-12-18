using System.Text.Json;
using SCPBrowser.Controls;
using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.Load;
using SCPBrowser.Tests.State;
using Xunit.Abstractions;

namespace SCPBrowser.Tests.Orion;

/// <summary>
/// The 30-cell Orion project reads every cell, and that is all (no biology): imported as the import dialog writes it,
/// with the search database the result carries, the program itself opens it in its windowless script mode and draws
/// every main view (the QC plot, PCA and UMAP, the protein list, the plate and run views, the export panel) with no
/// error and no window; a hidden main window in this process shows each of the 30 cells with the counts the Orion reader
/// gives, and writes the analysis report. The pictures, the dump and the report go to SCPBROWSER_L5_OUT (or the test's
/// scratch folder).
/// </summary>
[Collection(TimingLogCollection.Name)] // serial with the other tests that open the main window
public sealed class ThirtyCellProjectTests(ITestOutputHelper output) : IDisposable
{
    private readonly ScratchFolder _scratch = TestData.Scratch("thirtycells");

    public void Dispose() => _scratch.Dispose();

    private async Task<string> ProjectAsync(string orn)
    {
        string folder = Path.Combine(_scratch.Path, "project");
        string imports = Path.Combine(folder, "imports");
        Directory.CreateDirectory(imports);
        string project = Path.Combine(folder, "project.db");
        await new ProjectDatabaseService(project).CreateProjectAsync("30 MCF-7 cells (Orion)", "");
        int plate = await new PlateService(project).CreatePlateAsync(new PlateInfo { PlateName = "Plate 1" });
        string target = Path.Combine(imports, Path.GetFileName(orn));
        File.Copy(orn, target);
        var runs = OrionResultReader.Describe(target).Runs;
        var service = new ParquetDataService(project);
        await service.WriteImportAsync(new ParquetImportInfo
            {
                PlateId = plate, FileName = Path.GetFileName(target), FileHash = service.CalculateFileHash(target), ImportTimestamp = DateTime.Now,
                CellCount = runs.Count, ColumnMappingJson = "{}", Engine = SearchEngines.Orion,
            },
            runs.Select(run => new RawFileInfo { RawFileName = run, PlateId = plate, BiologicalCondition = "MCF-7" }).ToList(),
            target, replacedImportId: null);
        var fasta = await EmbeddedFasta.ImportAsync(project, target);
        output.WriteLine($"search database: {fasta.Result}, {fasta.Message}");
        SqlitePools.Release(project);
        return project;
    }

    [OrionDataFact]
    [Trait(TestCategory.Name, TestCategory.Slow)]
    public async Task TheThirtyCellProjectReadsEveryCellDrawsEveryViewAndWritesTheReport()
    {
        string outFolder = Environment.GetEnvironmentVariable("SCPBROWSER_L5_OUT") is { Length: > 0 } o ? o : Path.Combine(_scratch.Path, "l5");
        Directory.CreateDirectory(outFolder);
        string orn = OrionData.PathOf(OrionData.ThirtyCells);
        string project = await ProjectAsync(orn);
        var expected = OrionResultReader.Read(Path.Combine(Path.GetDirectoryName(project)!, "imports", Path.GetFileName(orn)));

        // The program itself, windowless: every main view drawn and pictured.
        string script = Path.Combine(outFolder, "l5.script.json");
        File.WriteAllText(script, JsonSerializer.Serialize(new
        {
            timeLimitMinutes = 20,
            actions = new object[]
            {
                new { @do = "open", project },
                new { @do = "showTab", tab = "Explorer" },
                new { @do = "setView", mode = "PeptideTic" },
                new { @do = "setView", mode = "PCA" },
                new { @do = "setView", mode = "UMAP" },
                new { @do = "openProjectBrowser" },
                new { @do = "openExportPanel" },
                new { @do = "dump", label = "after every view" },
            },
        }));
        string dump = Path.Combine(outFolder, "l5.state.json");
        var run = ChildProcess.Run(Path.Combine(AppContext.BaseDirectory, "SCPBrowser.exe"), ["--script", script, "--dump", dump],
            TimeSpan.FromMinutes(25));
        var report = JsonSerializer.Deserialize<ScriptReport>(File.ReadAllText(dump), new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        output.WriteLine($"scripted run: exit {report.ExitCode}, {run.Elapsed.TotalSeconds:0} s, window seen {run.WindowSeen}, " +
                         $"{report.Pictures.Count} pictures, picture errors: {string.Join(" | ", report.PictureErrors)}, " +
                         $"messages: {string.Join(" | ", report.MessageBoxes.Select(m => $"{m.Title}: {m.Text}"))}");
        foreach (string picture in report.Pictures)
            output.WriteLine("  " + picture);

        // A hidden main window here: each cell and its counts, then the analysis report.
        string reportPath = Path.Combine(outFolder, "l5-analysis-report.html");
        ProteomicsData? opened = null;
        bool written = false;
        await Sta.RunAsync(async () =>
        {
            MainWindow window = ProjectWindow.Create();
            try
            {
                await LoadProject.OpenAsync(window, project);
                opened = ProjectWindow.Field<ProjectSession>(window, "_session").Filters.OriginalData;
                await ProjectWindow.RunActionAsync(window, new ScriptAction { Do = "openExportPanel" });
                var export = ProjectWindow.Field<ExportPLPControl>(window, "ExportPLPControl");
                written = await export.ExportReportAsync(() => Task.FromResult(reportPath));
            }
            finally
            {
                window.Close();
            }
        });
        SqlitePools.Release(project);

        Assert.False(run.WindowSeen, "the scripted run showed a window");
        Assert.False(run.TimedOut);
        Assert.Equal(0, report.ExitCode);
        Assert.All(report.Steps, step => Assert.True(step.Ok, step.Error));
        Assert.Empty(report.PictureErrors);
        Assert.NotEmpty(report.Pictures);
        Assert.Empty(report.MessageBoxes);

        Assert.NotNull(opened);
        Assert.Equal(30, opened!.RawFileNames.Count);
        foreach (string cell in expected.RawFileNames)
        {
            Assert.Equal(expected.ProteinCountPerFile[cell], opened.ProteinCountPerFile[cell]);
            Assert.Equal(expected.PeptideCountPerFile[cell], opened.PeptideCountPerFile[cell]);
        }
        Assert.True(written, "the analysis report was not written");
        string html = File.ReadAllText(reportPath);
        output.WriteLine($"analysis report: {reportPath}, {html.Length:N0} characters");
        Assert.Contains("Orion", html);
    }
}
