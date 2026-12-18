using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.State;
using Xunit.Abstractions;

namespace SCPBrowser.Tests.Orion;

/// <summary>
/// HeadlessEmbed on an Orion project: it opens the project through the application, as for a DIA-NN project (it reads no
/// result file itself), writes the embedding, and records each import's search engine and version in its settings file
/// and in the sweep manifest.
/// </summary>
public sealed class HeadlessEmbedOrionTests(ITestOutputHelper output) : IDisposable
{
    private readonly ScratchFolder _scratch = TestData.Scratch("headless-orion");

    public void Dispose() => _scratch.Dispose();

    private static string HeadlessEmbedBin([CallerFilePath] string source = "") =>
        Path.Combine(Path.GetFullPath(Path.Combine(Path.GetDirectoryName(source)!, "..", "..")), "HeadlessEmbed", "bin", "Release");

    private static string HeadlessEmbedFile(string name) =>
        Directory.GetFiles(HeadlessEmbedBin(), name, SearchOption.AllDirectories).FirstOrDefault()
        ?? throw new FileNotFoundException($"{name} is not built (Release).", HeadlessEmbedBin());

    private const int Runs = 16, Groups = 40;

    private static string Letters(int n) => new([(char)('A' + n / 20), (char)('A' + n % 20)]);

    /// <summary>
    /// A made-up Orion result large enough to embed: 16 runs in two halves, 40 protein groups of two peptides each, the
    /// first 20 groups higher in the first half and the others in the second, every row an identification.
    /// </summary>
    private static List<OrnFixture.Row> Rows()
    {
        var rows = new List<OrnFixture.Row>();
        for (int r = 0; r < Runs; r++)
            for (int g = 0; g < Groups; g++)
            {
                bool high = (r < Runs / 2) == (g < Groups / 2);
                float group = (high ? 8000f : 2000f) * (1 + 0.05f * ((r * 7 + g * 3) % 11));
                for (int p = 0; p < 2; p++)
                    rows.Add(new OrnFixture.Row($"Cell_{r + 1:D2}", "PEP" + Letters(g) + (p == 0 ? "AK" : "GR"), 2, $"Q9HE{g:D2}",
                        $"GENE{Letters(g)}", 0.001, group / 2 * (p + 1), 0.001, 0.001, group));
            }
        return rows;
    }

    private async Task<string> OrionProjectAsync()
    {
        string folder = Path.Combine(_scratch.Path, "project");
        string imports = Path.Combine(folder, "imports");
        Directory.CreateDirectory(imports);
        string project = Path.Combine(folder, "project.db");
        await new ProjectDatabaseService(project).CreateProjectAsync("orion embed", "");
        int plate = await new PlateService(project).CreatePlateAsync(new PlateInfo { PlateName = "Plate 1" });
        string orn = Path.Combine(imports, "cells.orn");
        OrnFixture.Write(orn, new OrnFixture.Options { Rows = Rows(), Provenance = false, EmbedFasta = false });
        await new ParquetDataService(project).WriteImportAsync(new ParquetImportInfo
            {
                PlateId = plate, FileName = "cells.orn", FileHash = "h", ImportTimestamp = DateTime.Now, CellCount = Runs,
                ColumnMappingJson = "{}", Engine = SearchEngines.Orion,
            },
            Enumerable.Range(1, Runs).Select(r => new RawFileInfo { RawFileName = $"Cell_{r:D2}", PlateId = plate, BiologicalCondition = r <= Runs / 2 ? "A" : "B" }).ToList(),
            orn, replacedImportId: null);
        await new ProjectDatabaseService(project).SetSettingAsync("ProteinCutoff", "10");   // the cells hold 40 groups each
        SqlitePools.Release(project);
        return project;
    }

    [Fact]
    [Trait(TestCategory.Name, TestCategory.Slow)]
    public async Task AnOrionProjectIsEmbeddedAndItsSettingsFileNamesTheEngine()
    {
        string project = await OrionProjectAsync();
        string before = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(project)));
        string csv = Path.Combine(_scratch.Path, "embedding.csv"), settings = Path.Combine(_scratch.Path, "settings.json");

        var run = ChildProcess.Run(HeadlessEmbedFile("HeadlessEmbed.exe"), [Path.GetDirectoryName(project)!, csv, "--settings-out", settings],
            TimeSpan.FromMinutes(20));
        output.WriteLine(run.Output);
        output.WriteLine(run.Errors);

        Assert.False(run.WindowSeen, "HeadlessEmbed showed a window");
        Assert.Equal(0, run.ExitCode);
        Assert.Contains("search engine  : Orion 1.0.0.7 (cells.orn)", run.Output);
        Assert.Equal(before, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(project))));   // the project is not changed
        Assert.Equal(Enumerable.Range(1, Runs).Select(r => $"Cell_{r:D2}"),
            File.ReadAllLines(csv).Skip(1).Select(l => l.Split(',')[0]).Order(StringComparer.Ordinal));
        using var written = JsonDocument.Parse(File.ReadAllText(settings));
        var import = Assert.Single(written.RootElement.GetProperty("Imports").EnumerateArray());
        Assert.Equal(("cells.orn", "Orion", "1.0.0.7"),
            (import.GetProperty("File").GetString(), import.GetProperty("Engine").GetString(), import.GetProperty("EngineVersion").GetString()));
    }

    [Fact]
    public void TheSweepManifestNamesEachImportsEngine()
    {
        var program = Assembly.LoadFrom(HeadlessEmbedFile("HeadlessEmbed.dll")).GetType("HeadlessEmbed.Program")!;
        var importType = program.GetNestedType("ImportedResult", BindingFlags.NonPublic)!;
        var imports = Array.CreateInstance(importType, 2);
        imports.SetValue(Activator.CreateInstance(importType, "cells.orn", "Orion", "1.0.0.7"), 0);
        imports.SetValue(Activator.CreateInstance(importType, "report.parquet", "DIA-NN", null), 1);
        Func<UmapEngineKind, double, double, int, (float[][], string, string, string)> fit =
            (engine, md, sp, nn) => ([[0f, 1f], [1f, 0f]], engine == UmapEngineKind.Legacy ? "legacy" : "uwot", null!, null!);
        Action<string, float[][]> write = (path, layout) => File.WriteAllText(path, $"cells,{layout.Length}");
        string dir = Path.Combine(_scratch.Path, "sweep");

        int code = (int)program.GetMethod("Sweep", BindingFlags.Static | BindingFlags.NonPublic)!
            .Invoke(null, [dir, DimensionReductionSettings.CreateDefaults(), fit, write, 2, null, imports])!;

        Assert.Equal(0, code);
        using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(dir, "sweep_manifest.json")));
        Assert.Equal(["cells.orn|Orion|1.0.0.7", "report.parquet|DIA-NN|"],
            manifest.RootElement.GetProperty("imports").EnumerateArray()
                .Select(i => $"{i.GetProperty("File").GetString()}|{i.GetProperty("Engine").GetString()}|{i.GetProperty("EngineVersion").GetString()}"));
    }
}
