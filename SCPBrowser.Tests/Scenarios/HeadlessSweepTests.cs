using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using SCPBrowser.Models;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.State;

namespace SCPBrowser.Tests.Scenarios;

/// <summary>
/// HeadlessEmbed's sweep says what it did: a uwot fit that fell back to the legacy engine is named so in its file name and
/// in the sweep manifest, a fit that failed is in the manifest with its reason and makes the exit code nonzero, and every
/// fit's parameters and engine are recorded. Its private copy of the project is taken inside the scope that removes it,
/// so a copy that fails leaves no folder.
/// </summary>
public class HeadlessSweepTests
{
    private static Type Program([CallerFilePath] string source = "")
    {
        string root = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(source)!, "..", ".."));
        string dll = Directory.GetFiles(Path.Combine(root, "HeadlessEmbed", "bin", "Release"), "HeadlessEmbed.dll", SearchOption.AllDirectories)
            .FirstOrDefault() ?? throw new FileNotFoundException("HeadlessEmbed is not built (Release).");
        return Assembly.LoadFrom(dll).GetType("HeadlessEmbed.Program") ?? throw new InvalidOperationException("HeadlessEmbed has no Program.");
    }

    private static string Exe([CallerFilePath] string source = "")
    {
        string root = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(source)!, "..", ".."));
        return Directory.GetFiles(Path.Combine(root, "HeadlessEmbed", "bin", "Release"), "HeadlessEmbed.exe", SearchOption.AllDirectories)
            .FirstOrDefault() ?? throw new FileNotFoundException("HeadlessEmbed.exe is not built (Release).");
    }

    private delegate (float[][] Layout, string EngineUsed, string Warning, string Failure) Fit(UmapEngineKind engine, double minDist, double spread, int neighbors);

    /// <summary>Runs the sweep into <paramref name="dir"/> with <paramref name="fit"/> in place of the application's UMAP.</summary>
    private static int Sweep(string dir, Fit fit, Action<string, float[][]>? writeFit = null)
    {
        var sweep = Program().GetMethod("Sweep", BindingFlags.Static | BindingFlags.NonPublic)!;
        Func<UmapEngineKind, double, double, int, (float[][], string, string, string)> fitter = (e, md, sp, nn) => fit(e, md, sp, nn);
        Action<string, float[][]> write = writeFit ?? ((path, layout) => File.WriteAllText(path, $"cells,{layout.Length}"));
        return (int)sweep.Invoke(null, [dir, DimensionReductionSettings.CreateDefaults(), fitter, write, null, null, null])!;
    }

    private static readonly float[][] Layout = [[0f, 1f], [1f, 0f]];

    [Fact]
    public void AFallbackIsNamedInTheFileAndTheManifestAndAFailedFitMakesTheExitNonzero()
    {
        string scratch = TestData.NewScratchFolder("sweep");
        const string fallbackWarning = "uwot UMAP could not run here (test); the legacy UMAP engine was used instead.";

        int exit = Sweep(scratch, (engine, md, sp, nn) =>
            engine == UmapEngineKind.Uwot && md == 0.1 && sp == 1.0 && nn == 10 ? (Layout, "legacy engine", fallbackWarning, null!)
            : engine == UmapEngineKind.Uwot && md == 0.25 && sp == 1.0 && nn == 15 ? (null!, null!, null!, "UMAP failed: test")
            : (Layout, engine == UmapEngineKind.Uwot ? "uwot (native)" : "legacy engine", null!, null!));

        Assert.Equal(3, exit);
        Assert.True(File.Exists(Path.Combine(scratch, "uwot_md0.1_sp1_nn10_ran_legacy.csv")));
        Assert.False(File.Exists(Path.Combine(scratch, "uwot_md0.1_sp1_nn10.csv")));
        Assert.False(File.Exists(Path.Combine(scratch, "uwot_md0.25_sp1_nn15.csv")));
        Assert.True(File.Exists(Path.Combine(scratch, "legacy_nn10.csv")));

        using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(scratch, "sweep_manifest.json")));
        var root = manifest.RootElement;
        var fits = root.GetProperty("fits").EnumerateArray().ToList();
        Assert.Equal(fits.Count, root.GetProperty("requested").GetInt32());
        Assert.Equal(fits.Count - 1, root.GetProperty("written").GetInt32());
        Assert.Equal(1, root.GetProperty("failed").GetInt32());
        Assert.Equal(1, root.GetProperty("fellBack").GetInt32());
        Assert.Equal(DimensionReductionSettings.CreateDefaults().UmapSeed, root.GetProperty("seed").GetInt32());

        var fallback = fits.Single(f => f.GetProperty("FellBack").GetBoolean());
        Assert.Equal("Uwot", fallback.GetProperty("RequestedEngine").GetString());
        Assert.Equal("legacy engine", fallback.GetProperty("EngineUsed").GetString());
        Assert.Equal("uwot_md0.1_sp1_nn10_ran_legacy.csv", fallback.GetProperty("File").GetString());
        Assert.Equal(fallbackWarning, fallback.GetProperty("Warning").GetString());

        var failed = fits.Single(f => f.GetProperty("Failure").ValueKind == JsonValueKind.String);
        Assert.Equal("UMAP failed: test", failed.GetProperty("Failure").GetString());
        Assert.Equal(JsonValueKind.Null, failed.GetProperty("File").ValueKind);
        Assert.Equal(0.25, failed.GetProperty("MinDist").GetDouble());
        Assert.Equal(1.0, failed.GetProperty("Spread").GetDouble());
        Assert.Equal(15, failed.GetProperty("Neighbors").GetInt32());
    }

    [Fact]
    public void ACompleteSweepExitsZeroAndAFitThatThrowsIsRecordedAsFailed()
    {
        string complete = TestData.NewScratchFolder("sweep-complete");
        Assert.Equal(0, Sweep(complete, (engine, md, sp, nn) => (Layout, engine.ToString(), null!, null!)));

        string throwing = TestData.NewScratchFolder("sweep-throwing");
        int exit = Sweep(throwing, (engine, md, sp, nn) => nn == 50 && engine == UmapEngineKind.Legacy
            ? throw new InvalidOperationException("out of memory in test")
            : (Layout, engine.ToString(), null!, null!));

        Assert.Equal(3, exit);
        using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(throwing, "sweep_manifest.json")));
        Assert.Contains(manifest.RootElement.GetProperty("fits").EnumerateArray(),
            f => f.GetProperty("Failure").ValueKind == JsonValueKind.String && f.GetProperty("Failure").GetString() == "out of memory in test");
    }

    [Fact]
    public void TheManifestRecordsTheNeighborsActuallyUsed()
    {
        string scratch = TestData.NewScratchFolder("sweep-neighbors");
        float[][] layout = Enumerable.Range(0, 20).Select(i => new[] { (float)i, (float)i }).ToArray();
        Assert.Equal(0, Sweep(scratch, (engine, _, _, _) =>
            (layout, engine == UmapEngineKind.Legacy ? "legacy engine" : "uwot", null!, null!)));

        using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(scratch, "sweep_manifest.json")));
        var fit = manifest.RootElement.GetProperty("fits").EnumerateArray()
            .First(record => record.GetProperty("Neighbors").GetInt32() == 50);
        Assert.Equal(19, fit.GetProperty("EffectiveNeighbors").GetInt32());
        Assert.Equal(JsonValueKind.Null, fit.GetProperty("EffectiveMinDist").ValueKind);
    }

    [Fact]
    public void AFailedWritePublishesNoPartialCsv()
    {
        string scratch = TestData.NewScratchFolder("sweep-partial");
        int writes = 0;
        Assert.Equal(3, Sweep(scratch, (engine, _, _, _) => (Layout, engine.ToString(), null!, null!),
            (path, _) =>
            {
                File.WriteAllText(path, "layout");
                if (++writes == 1)
                    throw new IOException("write interrupted");
            }));

        Assert.False(File.Exists(Path.Combine(scratch, "legacy_nn10.csv")));
        Assert.Empty(Directory.EnumerateFiles(scratch, "*.tmp"));
        using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(scratch, "sweep_manifest.json")));
        var failed = manifest.RootElement.GetProperty("fits").EnumerateArray().First();
        Assert.Equal("write interrupted", failed.GetProperty("Failure").GetString());
        Assert.Equal(JsonValueKind.Null, failed.GetProperty("File").ValueKind);
    }

    [Fact]
    public void ARepeatSweepDoesNotOverwriteThePreviousFits()
    {
        string scratch = TestData.NewScratchFolder("sweep-repeat");
        string oldFit = Path.Combine(scratch, "legacy_nn10.csv");
        File.WriteAllText(oldFit, "a previous layout");

        Assert.Equal(0, Sweep(scratch, (engine, _, _, _) => (Layout, engine.ToString(), null!, null!)));
        using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(scratch, "sweep_manifest.json")));
        string current = manifest.RootElement.GetProperty("fits").EnumerateArray().First().GetProperty("File").GetString()!;
        Assert.Equal("a previous layout", File.ReadAllText(oldFit));
        Assert.NotEqual("legacy_nn10.csv", current);
        Assert.True(File.Exists(Path.Combine(scratch, current)));
    }

    [Fact]
    public void APrivateCopyThatFailsLeavesNoWorkFolder()
    {
        string scratch = TestData.NewScratchFolder("headless-copy");
        string project = Path.Combine(scratch, "project");
        string imports = Path.Combine(project, "imports");
        Directory.CreateDirectory(imports);
        File.WriteAllText(Path.Combine(project, "project.db"), "not a database");
        string report = Path.Combine(imports, "report.parquet");
        File.WriteAllText(report, "x");
        string temp = Path.Combine(scratch, "temp");
        Directory.CreateDirectory(temp);

        // project.db held open with no sharing, so the copy fails after its folder was made.
        ChildProcess.Result run;
        using (new FileStream(Path.Combine(project, "project.db"), FileMode.Open, FileAccess.Read, FileShare.None))
            run = ChildProcess.Run(Exe(), [project, Path.Combine(scratch, "out.csv")], TimeSpan.FromMinutes(5),
                new Dictionary<string, string> { ["TEMP"] = temp, ["TMP"] = temp });

        Assert.False(run.WindowSeen, "HeadlessEmbed showed a window");
        Assert.Equal(1, run.ExitCode);
        string work = Path.Combine(temp, "HeadlessEmbed");
        Assert.True(!Directory.Exists(work) || Directory.GetFileSystemEntries(work).Length == 0,
            $"HeadlessEmbed left {string.Join(", ", Directory.Exists(work) ? Directory.GetFileSystemEntries(work) : [])}");
    }
}
