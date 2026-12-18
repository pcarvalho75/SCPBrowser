using System.Reflection;
using System.Windows;
using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.Load;

namespace SCPBrowser.Tests.Orion;

/// <summary>
/// Several Orion results in one project: two results with different runs import and load together, each import keeps
/// its own Orion version and q limit, a result that shares a run with one already imported gets the existing refusal,
/// and a result searched at another q limit is imported with a warning that names both limits. Imports go through the
/// import dialog, built and never shown; its messages are answered Yes.
/// </summary>
public sealed class SeveralOrionResultsTests
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    private sealed record Project(string Folder, string Path);

    private static async Task<Project> ProjectAsync()
    {
        string folder = TestData.NewScratchFolder("several-orion");
        string path = System.IO.Path.Combine(folder, "project.db");
        await new ProjectDatabaseService(path).CreateProjectAsync("several orion", "");
        await new PlateService(path).CreatePlateAsync(new PlateInfo { PlateName = "Plate 1" });
        SqlitePools.Release(path);
        return new Project(folder, path);
    }

    /// <summary>The standard fixture, its runs renamed Cell_1x when <paramref name="otherRuns"/>, at <paramref name="q"/> by <paramref name="version"/>.</summary>
    private static string Result(string name, bool otherRuns, double q = 0.01, string version = "1.0.0.7")
    {
        string path = System.IO.Path.Combine(TestData.NewScratchFolder("several-orion-file"), name);
        OrnFixture.Write(path, new OrnFixture.Options
        {
            Rows = otherRuns ? OrnFixture.Rows.Select(r => r with { Run = r.Run.Replace("Cell_0", "Cell_1") }).ToList() : null,
            IdentificationQ = q,
            OrionVersion = version,
        });
        return path;
    }

    /// <summary>Picks <paramref name="file"/> and writes its import; whether it was written, and the messages as (caption, text).</summary>
    private static async Task<(bool Written, List<(string Caption, string Text)> Messages)> ImportAsync(Project p, string file)
    {
        var messages = new List<(string, string)>();
        bool written = await Sta.RunAsync(async () =>
        {
            var dialog = new ImportParquetDialog(new ParquetDataService(p.Path), new PlateService(p.Path), p.Folder);
            try
            {
                dialog.ShowMessage = (text, caption, _, _) => { messages.Add((caption, text)); return MessageBoxResult.Yes; };
                await dialog.Loading;
                Assert.True(await LoadProject.UntilAsync(() => dialog.SelectedPlate != null), "The dialog did not load its plates.");
                await (Task)typeof(ImportParquetDialog).GetMethod("ValidateAndLoadParquetFileAsync", Private)!.Invoke(dialog, [file])!;
                foreach (var run in dialog.RawFiles)
                    run.BiologicalCondition = "A";
                return await (Task<bool>)typeof(ImportParquetDialog).GetMethod("WriteImportAsync", Private)!.Invoke(dialog, [])!;
            }
            finally
            {
                dialog.Close();
            }
        });
        SqlitePools.Release(p.Path);
        return (written, messages);
    }

    private static async Task<List<ParquetImportInfo>> RecordsAsync(Project p)
    {
        var records = await new ParquetDataService(p.Path).GetImportRecordsAsync();
        SqlitePools.Release(p.Path);
        return records;
    }

    [Fact]
    public async Task TwoResultsWithDifferentRunsImportAndLoadTogetherEachWithItsVersionAndLimit()
    {
        var project = await ProjectAsync();
        var first = await ImportAsync(project, Result("cells-a.orn", otherRuns: false));
        var second = await ImportAsync(project, Result("cells-b.orn", otherRuns: true, version: "1.0.0.8"));

        Assert.True(first.Written, string.Join(" | ", first.Messages));
        Assert.True(second.Written, string.Join(" | ", second.Messages));
        Assert.DoesNotContain(second.Messages, m => m.Caption == "Different q Limits");
        var records = await RecordsAsync(project);
        Assert.Equal([("cells-a.orn", SearchEngines.Orion, "1.0.0.7", 0.01), ("cells-b.orn", SearchEngines.Orion, "1.0.0.8", 0.01)],
            records.Select(r => (r.FileName, r.Engine, r.EngineVersion, ImportOptions.FromJson(r.ImportOptionsJson)!.SearchQLimit!.Value)));

        // The project's two files load together: the six runs, three from each.
        string imports = Path.Combine(project.Folder, "imports");
        var service = new ParquetDataService(project.Path);
        var data = await service.LoadMultipleParquetFilesAsync(
            [Path.Combine(imports, "cells-a.orn"), Path.Combine(imports, "cells-b.orn")], ColumnMapping.CreateDiannDefault());
        SqlitePools.Release(project.Path);
        Assert.Equal(["Cell_01", "Cell_02", "Cell_03", "Cell_11", "Cell_12", "Cell_13"], data.RawFileNames.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task AResultThatSharesARunWithAnImportedOneGetsTheExistingRefusal()
    {
        var project = await ProjectAsync();
        Assert.True((await ImportAsync(project, Result("cells-a.orn", otherRuns: false))).Written);

        // Another search of the same three runs (another Orion version, so other contents).
        var again = await ImportAsync(project, Result("cells-again.orn", otherRuns: false, version: "1.0.0.8"));

        Assert.False(again.Written);
        Assert.Contains(again.Messages, m => m.Caption == "Duplicate Run Names"
            && m.Text.StartsWith("3 run(s) in this file are already registered in this project, starting with 'Cell_0", StringComparison.Ordinal));
        Assert.Single(await RecordsAsync(project));
    }

    [Fact]
    public async Task AResultSearchedAtAnotherLimitIsImportedWithAWarningNamingBoth()
    {
        var project = await ProjectAsync();
        Assert.True((await ImportAsync(project, Result("cells-a.orn", otherRuns: false))).Written);

        var looser = await ImportAsync(project, Result("cells-b.orn", otherRuns: true, q: 0.05));

        Assert.True(looser.Written, string.Join(" | ", looser.Messages));
        var (_, warning) = Assert.Single(looser.Messages, m => m.Caption == "Different q Limits");
        Assert.Equal("cells-b.orn was searched with a q limit of 5%, and this project's other Orion results with 1% (cells-a.orn).\n\n" +
            "Identifications from searches with different limits are not equally strict, and protein values from separate Orion " +
            "searches are not normalised together. The import goes on.", warning);
        var records = await RecordsAsync(project);
        Assert.Equal([0.01, 0.05], records.Select(r => ImportOptions.FromJson(r.ImportOptionsJson)!.SearchQLimit!.Value));
    }
}
