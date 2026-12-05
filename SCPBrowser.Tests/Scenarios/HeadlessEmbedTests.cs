using System.Globalization;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.State;
using Xunit.Abstractions;

namespace SCPBrowser.Tests.Scenarios;

/// <summary>
/// HeadlessEmbed writes the embedding the Explorer stores: it opens the project through the application's own hidden
/// main window and reads the Explorer's stored UMAP, so its coordinates equal those of the Explorer of a window that opened
/// the same project, and the project file is not changed.
/// </summary>
public class HeadlessEmbedTests(ITestOutputHelper output)
{
    private static string HeadlessEmbedExe([CallerFilePath] string source = "")
    {
        string root = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(source)!, "..", ".."));
        string bin = Path.Combine(root, "HeadlessEmbed", "bin", "Release");
        return Directory.Exists(bin)
            ? Directory.GetFiles(bin, "HeadlessEmbed.exe", SearchOption.AllDirectories).FirstOrDefault()
              ?? throw new FileNotFoundException("HeadlessEmbed.exe is not built (Release).", bin)
            : throw new DirectoryNotFoundException(bin);
    }

    private static string Hash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));

    [Fact]
    public void EngineReportsTheInputsOfItsEmbeddingAsCopies()
    {
        var options = new ScatterPlotOptions { DimRedSettings = Models.DimensionReductionSettings.CreateDefaults(), UseUmapView = true };
        var engine = new EmbeddingEngine(options, ["P1", "P2"], hideUnselected: true);

        var copy = engine.Options;
        copy.DimRedSettings!.UmapNeighbors = 3;
        Assert.NotEqual(3, engine.Options.DimRedSettings!.UmapNeighbors);
        Assert.True(engine.Options.UseUmapView);
        Assert.Equal(["P1", "P2"], engine.HvpProteinIds.OrderBy(p => p));
        Assert.True(engine.HideUnselected);
    }

    /// <summary>GroundTruth2 through HeadlessEmbed.exe and through a hidden main window in this process: about a minute, opt-in.</summary>
    [BenchmarkFact]
    [Trait(TestCategory.Name, TestCategory.Slow)]
    public async Task CoordinatesAreTheOnesTheExplorerStored()
    {
        string folder = TestData.NewScratchFolder("headless");
        string project = ProjectWindow.CopyGroundTruth2(Path.Combine(folder, "gt2"));
        string before = Hash(project);
        string csv = Path.Combine(folder, "embedding.csv");

        var run = ChildProcess.Run(HeadlessEmbedExe(), [Path.GetDirectoryName(project)!, csv], TimeSpan.FromMinutes(10));
        output.WriteLine(run.Output);
        output.WriteLine(run.Errors);
        Assert.False(run.WindowSeen, "HeadlessEmbed showed a window");
        Assert.False(run.TimedOut);
        Assert.Equal(0, run.ExitCode);
        Assert.Equal(before, Hash(project));

        var written = File.ReadAllLines(csv).Skip(1)
            .Select(l => l.Split(','))
            .ToDictionary(p => p[0], p => (X: float.Parse(p[^2], CultureInfo.InvariantCulture), Y: float.Parse(p[^1], CultureInfo.InvariantCulture)));

        // The same project opened by a hidden main window, the Explorer shown in UMAP view, as a user does.
        string second = ProjectWindow.CopyGroundTruth2(Path.Combine(folder, "gt2-window"));
        Dictionary<string, (float X, float Y)> stored = [];
        await Sta.RunAsync(async () =>
        {
            MainWindow window = ProjectWindow.Create();
            try
            {
                await ProjectWindow.RunActionAsync(window, new ScriptAction { Do = "open", Project = second });
                await ProjectWindow.RunActionAsync(window, new ScriptAction { Do = "showTab", Tab = "Explorer" });
                await ProjectWindow.RunActionAsync(window, new ScriptAction { Do = "setView", Mode = "UMAP" });
                var explorer = ProjectWindow.Field<PeptideTicControl>(window, "PeptideTicTab");
                var plot = ProjectWindow.Field<ScatterPlotControl>(explorer, "ScatterPlot");
                var embedding = ProjectWindow.Field<EmbeddingEngine>(plot, "_embedding");
                for (int i = 0; i < embedding.DimRedRawFiles.Count; i++)
                    stored[embedding.DimRedRawFiles[i]] = (embedding.UmapResult![i][0], embedding.UmapResult[i][1]);
            }
            finally
            {
                window.Close();
            }
        });

        output.WriteLine($"{written.Count} cells written by HeadlessEmbed, {stored.Count} stored by the Explorer");
        Assert.True(stored.Count > 0);
        Assert.Equal(stored.Keys.OrderBy(k => k, StringComparer.Ordinal), written.Keys.OrderBy(k => k, StringComparer.Ordinal));
        foreach (var (cell, (x, y)) in stored)
        {
            Assert.Equal(x, written[cell].X, 1e-9);
            Assert.Equal(y, written[cell].Y, 1e-9);
        }
    }
}
