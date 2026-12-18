using System.Reflection;
using SCPBrowser.Controls;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.Load;
using SCPBrowser.Tests.State;
using SCPBrowser.Tests.Views;

namespace SCPBrowser.Tests.Plot;

/// <summary>
/// The analysis report says what actually ran beside what is set: which imports the last load read and which it did
/// not find, the engine the last UMAP layout ran on when it is not the one the settings ask for, and the stored options
/// that change the embedding (scaling and batch correction on measured values, fast PCA, classified labels only).
/// </summary>
[Collection(TimingLogCollection.Name)] // serial with the other tests that open the main window
public sealed class AnalysisReportOutcomeTests : IDisposable
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private const string Fallback = "uwot UMAP could not run here (no native library); the legacy UMAP engine was used instead.";
    private readonly string _folder = TestData.NewScratchFolder("reportoutcome");

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    /// <summary>
    /// The Explorer's embedding as it is after uwot failed and the legacy engine drew the layout: the state the engine
    /// records in that case, set on a fresh engine because a test cannot make the native library fail.
    /// </summary>
    private static void ShowFallbackLayout(MainWindow window)
    {
        var scatter = ProjectWindow.Field<ScatterPlotControl>(ProjectWindow.Field<PeptideTicControl>(window, "PeptideTicTab"), "ScatterPlot");
        var engine = new EmbeddingEngine(new ScatterPlotOptions(), null, false);
        typeof(EmbeddingEngine).GetField("_umapEngineUsed", Private)!.SetValue(engine, "legacy engine");
        typeof(EmbeddingEngine).GetField("_umapEngineWarning", Private)!.SetValue(engine, Fallback);
        typeof(ScatterPlotControl).GetField("_embedding", Private)!.SetValue(scatter, engine);
    }

    [Fact]
    public async Task AMissingImportAndAUmapFallback_BothAppearInTheReport()
    {
        string project = await LoadProject.CreateTwoPlateProjectAsync(_folder, withReference: false);
        string report = null!;

        await Sta.RunAsync(async () =>
        {
            MainWindow window = ProjectWindow.Create();
            try
            {
                await LoadProject.OpenAsync(window, project);

                // Two options on and two off (a new project starts with all four on), so each line of the report
                // shows its own stored value.
                var db = new ProjectDatabaseService(project);
                var stored = await Models.DimensionReductionSettings.LoadAsync(db);
                stored.ScaleOnObservedValues = true;
                stored.CombatOnObservedValues = false;
                stored.FastPca = true;
                stored.ClassifiedLabelsOnly = false;
                await stored.SaveAsync(db);

                // A second import the project records whose file is gone, as a load finds it. The imports folder goes
                // first: told of a missing import, the program offers to open that folder, and a test opens nothing.
                int plate = (await new PlateService(project).GetPlatesAsync()).First().PlateId;
                await SyntheticReport.StoreImportAsync(project, "gone.parquet", plate, new Dictionary<string, int> { ["gone01"] = plate });
                string imports = Path.Combine(_folder, "imports");
                Directory.Delete(imports, recursive: true);
                Assert.False(Directory.Exists(imports));
                typeof(MainWindow).GetMethod("ReportMissingImports", Private)!
                    .Invoke(window, [new List<string> { "gone.parquet" }, 2, 1]);

                await ProjectWindow.RunActionAsync(window, new ScriptAction { Do = "openExportPanel" });
                ShowFallbackLayout(window);

                var export = ProjectWindow.Field<ExportPLPControl>(window, "ExportPLPControl");
                string reportPath = Path.Combine(_folder, "report.txt");
                Assert.True(await export.ExportReportAsync(() => Task.FromResult(reportPath)));
                report = await File.ReadAllTextAsync(reportPath);
            }
            finally
            {
                window.Close();
            }
        });
        SqlitePools.Release(project);

        string[] lines = report.Split('\n').Select(l => l.TrimEnd('\r')).ToArray();
        string Line(string name, string value) => name.PadRight(30) + value;

        Assert.Contains(Line("Imported files", "2 (1 loaded, 1 not found at the last load)"), lines);
        Assert.Contains("    report.parquet    loaded", lines);
        Assert.Contains("    gone.parquet    not found at the last load: none of its runs is in this report", lines);

        Assert.Contains(Line("UMAP engine that ran", "legacy engine"), lines);
        Assert.Contains(Line("UMAP engine warning", Fallback), lines);

        Assert.Contains(Line("Scale on measured values", "True"), lines);
        Assert.Contains(Line("ComBat on measured values", "False"), lines);
        Assert.Contains(Line("Fast PCA", "True"), lines);
        Assert.Contains(Line("Classified labels only", "False"), lines);
    }

    [Fact]
    public async Task AProjectWithEveryImportLoadedAndNoUmap_SaysSo()
    {
        string project = await LoadProject.CreateTwoPlateProjectAsync(_folder, withReference: false);
        string report = null!;

        await Sta.RunAsync(async () =>
        {
            MainWindow window = ProjectWindow.Create();
            try
            {
                await LoadProject.OpenAsync(window, project);
                await ProjectWindow.RunActionAsync(window, new ScriptAction { Do = "openExportPanel" });
                var export = ProjectWindow.Field<ExportPLPControl>(window, "ExportPLPControl");
                report = await (Task<string>)typeof(ExportPLPControl).GetMethod("BuildAnalysisReportAsync", Private)!.Invoke(export, null)!;
            }
            finally
            {
                window.Close();
            }
        });
        SqlitePools.Release(project);

        string[] lines = report.Split('\n').Select(l => l.TrimEnd('\r')).ToArray();
        Assert.Contains("Imported files".PadRight(30) + "1 (1 loaded, 0 not found at the last load)", lines);
        Assert.Contains("    report.parquet    loaded", lines);
        Assert.Contains("UMAP engine that ran".PadRight(30) + "none (the Explorer's current embedding has no UMAP layout)", lines);
        Assert.DoesNotContain(lines, l => l.StartsWith("UMAP engine warning", StringComparison.Ordinal));
    }
}
