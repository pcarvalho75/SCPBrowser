using System.Globalization;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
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

    // Only for a run that hangs: a run takes under a minute alone and a few minutes on a machine running many suites.
    private static readonly TimeSpan ChildCeiling = TimeSpan.FromMinutes(30);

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

    private const string ExcludedRun = "20230929_yzc_A549_1.raw.dia";

    /// <summary>
    /// Saves into a GroundTruth2 copy the switches of the sync scenarios: protein cutoff 1500, upper cutoff 2600, KRT1
    /// flagged as a contaminant with a 30% contaminant cutoff, the R67 runs on a second plate that is unticked in the
    /// Explorer with Hide Grey Dots on, and one run excluded by hand.
    /// </summary>
    private static async Task SaveSwitchesAsync(string project)
    {
        var db = new ProjectDatabaseService(project);
        await db.SetSettingAsync("ProteinCutoff", "1500");
        await db.SetSettingAsync("UpperProteinCutoff", "2600");
        await db.SetSettingAsync("ContaminantRatioCutoff", 0.3.ToString("R", CultureInfo.InvariantCulture));
        await db.EnsureProteinContaminantsTableExistsAsync();
        await db.SaveContaminantsAsync(new HashSet<string>(["KRT1"], StringComparer.OrdinalIgnoreCase));

        int second = await new PlateService(project).CreatePlateAsync(new Models.PlateInfo { PlateName = "Second plate" });
        using (var connection = new SqliteConnection($"Data Source={project}"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE raw_files SET plate_id = $plate WHERE raw_file_name LIKE '%\\_R67\\_%' ESCAPE '\\'";
            command.Parameters.AddWithValue("$plate", second);
            Assert.Equal(18, command.ExecuteNonQuery());
        }
        await db.SetSettingAsync(PeptideTicControl.UntickedPlatesKey, Uri.EscapeDataString("Second plate"));
        await db.SetSettingAsync("HideGreyDots", "True");

        var parquet = new ParquetDataService(project);
        var run = (await parquet.GetRawFilesAsync()).First(r => r.RawFileName == ExcludedRun);
        await parquet.ExcludeRunsAsync([run.RawFileId], "excluded by hand");
        SqlitePools.Release(project);
    }

    private sealed record Compared(IReadOnlyDictionary<string, (float X, float Y)> Written, IReadOnlyDictionary<string, (float X, float Y)> Stored);

    /// <summary>
    /// The project in <paramref name="folder"/> (prepared by <paramref name="prepare"/>) through HeadlessEmbed.exe and
    /// through a hidden main window in this process that opens a second identical copy and shows the Explorer in UMAP
    /// view: the coordinates of both, and the project file left unchanged by HeadlessEmbed.
    /// </summary>
    private async Task<Compared> CompareAsync(string folder, Func<string, Task> prepare)
    {
        string project = ProjectWindow.CopyGroundTruth2(Path.Combine(folder, "gt2"));
        await prepare(project);
        string before = Hash(project);
        string csv = Path.Combine(folder, "embedding.csv");

        var headless = ChildProcess.Run(HeadlessEmbedExe(), [Path.GetDirectoryName(project)!, csv], ChildCeiling);
        output.WriteLine(headless.Output);
        output.WriteLine(headless.Errors);
        Assert.False(headless.WindowSeen, "HeadlessEmbed showed a window");
        Assert.False(headless.TimedOut);
        Assert.Equal(0, headless.ExitCode);
        Assert.Equal(before, Hash(project));

        var written = File.ReadAllLines(csv).Skip(1)
            .Select(l => l.Split(','))
            .ToDictionary(p => p[0], p => (X: float.Parse(p[^2], CultureInfo.InvariantCulture), Y: float.Parse(p[^1], CultureInfo.InvariantCulture)));

        string second = ProjectWindow.CopyGroundTruth2(Path.Combine(folder, "gt2-window"));
        await prepare(second);
        var stored = new Dictionary<string, (float X, float Y)>();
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
        return new Compared(written, stored);
    }

    /// <summary>
    /// GroundTruth2 through HeadlessEmbed.exe on the settings a new project starts with: the settings file it writes is
    /// those settings and names the UMAP engine that ran, the PCA file holds every cell of the coordinates file in the same order with every component,
    /// and the project file is not changed. About half a minute, opt-in.
    /// </summary>
    [BenchmarkFact]
    [Trait(TestCategory.Name, TestCategory.Slow)]
    public void NewProjectSettingsRunWritesItsSettingsAndPcaScores()
    {
        using var scratch = TestData.Scratch("headless-new-defaults");
        string folder = scratch.Path;
        string project = ProjectWindow.CopyGroundTruth2(Path.Combine(folder, "gt2"));
        string before = Hash(project);
        string csv = Path.Combine(folder, "embedding.csv"), pca = Path.Combine(folder, "pca.csv"), settings = Path.Combine(folder, "settings.json");

        var run = ChildProcess.Run(HeadlessEmbedExe(),
            [Path.GetDirectoryName(project)!, csv, "--new-project-defaults", "--pca-out", pca, "--settings-out", settings], ChildCeiling);
        output.WriteLine(run.Output);
        Assert.False(run.WindowSeen, "HeadlessEmbed showed a window");
        Assert.Equal(0, run.ExitCode);
        Assert.Equal(before, Hash(project));

        var used = System.Text.Json.JsonSerializer.Deserialize<Models.DimensionReductionSettings>(File.ReadAllText(settings),
            new System.Text.Json.JsonSerializerOptions { Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() } })!;
        Assert.False(Models.DimensionReductionSettings.NewProjectDefaults().DiffersFrom(used));
        // Written once the embedding ran, the file also names the UMAP engine that made it.
        using (var written = System.Text.Json.JsonDocument.Parse(File.ReadAllText(settings)))
            Assert.False(string.IsNullOrEmpty(written.RootElement.GetProperty("UmapEngineUsed").GetString()));

        var cells = File.ReadAllLines(csv).Skip(1).Select(l => l.Split(',')[0]).ToList();
        var pcaLines = File.ReadAllLines(pca);
        int components = pcaLines[0].Split(',').Length - 1;
        Assert.Equal(used.NumPcaComponents, components);
        Assert.StartsWith("variance_explained,", pcaLines[1]);
        Assert.Equal(cells, pcaLines.Skip(2).Select(l => l.Split(',')[0]));
        Assert.All(pcaLines.Skip(2), l => Assert.Equal(components + 1, l.Split(',').Length));
    }

    /// <summary>
    /// GroundTruth2 on its stored settings, through HeadlessEmbed.exe, gives the coordinates of the release before these
    /// changes to the last digit: a stored project keeps NIPALS and every other figure-moving change is for new projects
    /// only. The hash is of the lines "run,umap1,umap2" as written, from the same command at the release's commit
    /// (93ad975). About half a minute, opt-in.
    /// </summary>
    [BenchmarkFact]
    [Trait(TestCategory.Name, TestCategory.Slow)]
    public void StoredGroundTruth2KeepsTheReleasesCoordinates()
    {
        using var scratch = TestData.Scratch("headless-release");
        string folder = scratch.Path;
        string project = ProjectWindow.CopyGroundTruth2(Path.Combine(folder, "gt2"));
        string csv = Path.Combine(folder, "embedding.csv");

        var run = ChildProcess.Run(HeadlessEmbedExe(), [Path.GetDirectoryName(project)!, csv], ChildCeiling);
        output.WriteLine(run.Output);
        Assert.False(run.WindowSeen, "HeadlessEmbed showed a window");
        Assert.Equal(0, run.ExitCode);

        var lines = File.ReadAllLines(csv).Skip(1).Select(l => l.Split(',')).Select(p => $"{p[0]},{p[^2]},{p[^1]}");
        string hash = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(string.Join('\n', lines))))[..16];
        Assert.Equal("6EAFA691F01210C0", hash);
    }

    /// <summary>GroundTruth2 as stored, through HeadlessEmbed.exe and through a hidden main window: about a minute, opt-in.</summary>
    [BenchmarkFact]
    [Trait(TestCategory.Name, TestCategory.Slow)]
    public async Task CoordinatesAreTheOnesTheExplorerStored()
    {
        using var scratch = TestData.Scratch("headless");
        var compared = await CompareAsync(scratch.Path, _ => Task.CompletedTask);
        Assert.Equal(113, compared.Stored.Count);
    }

    /// <summary>
    /// GroundTruth2 saved with the switches of the sync scenarios, through HeadlessEmbed.exe and through a hidden main
    /// window: the cohort follows every saved switch and the coordinates are the Explorer's. About a minute, opt-in.
    /// </summary>
    [BenchmarkFact]
    [Trait(TestCategory.Name, TestCategory.Slow)]
    public async Task SavedSwitchesAreFollowedAndTheCoordinatesAreTheExplorers()
    {
        using var scratch = TestData.Scratch("headless-switches");
        var compared = await CompareAsync(scratch.Path, SaveSwitchesAsync);
        var cohort = compared.Written.Keys.ToHashSet(StringComparer.Ordinal);

        // The run excluded by hand is saved in the project and opened by both; whether the embedding leaves it out is
        // the application's rule, and both sides follow it (the coordinates above are equal either way).
        Assert.DoesNotContain("20230929_yzc_A549_2.raw.dia", cohort);                // 847 proteins, under 1500
        Assert.DoesNotContain("20230929_yzc_H1975_15.raw.dia", cohort);              // 2,721 proteins, over 2600
        Assert.DoesNotContain("20230929_yzc_Hela_9.raw.dia", cohort);                // contaminant ratio 33%, over 30%
        Assert.DoesNotContain(cohort, r => r.Contains("_R67_", StringComparison.Ordinal)); // the unticked plate, hidden
        Assert.Contains("20230929_yzc_H1975_2.raw.dia", cohort);                     // 1,664 proteins, kept
        Assert.True(cohort.Count < 90, $"{cohort.Count} cells in the embedding");
    }
}
