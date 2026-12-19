using System.Reflection;
using System.Windows.Controls;
using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.Views;

namespace SCPBrowser.Tests.Orion;

/// <summary>
/// The PLP file names where its numbers came from. PatternLab's own reader reads the file's notes back: an export of
/// the fixture project carries the project's engine and the protein quantity label, and a DIA-NN export carries the
/// engine only.
/// </summary>
public sealed class PlpSourceNotesTests : IDisposable
{
    private readonly ScratchFolder _scratch = TestData.Scratch("plpsource");

    public void Dispose() => _scratch.Dispose();

    /// <summary>Reads the Description of a written .plp file with PatternLab's own reader.</summary>
    private static string ReadPlpDescription(string path)
    {
        var export = typeof(PLPExportService).GetMethod(nameof(PLPExportService.Export))!;
        object plp = Activator.CreateInstance(export.ReturnType, new FileInfo(path))!;
        return (string)export.ReturnType.GetProperty("Description")!.GetValue(plp)!;
    }

    /// <summary>
    /// Writes the PLP through the export and reads its notes with PatternLab's reader. The test project has no
    /// reference to PatternTools, so the reader is reached by reflection, as the class-name export test does.
    /// </summary>
    private string ExportAndRead(List<string> runs, ProteomicsData data, string? searchEngine, string? description = null)
    {
        foreach (string run in runs)
            data.BiologicalConditionPerFile[run] = "A";
        var options = new PLPExportOptions
        {
            PrimaryLabelMode = PLPLabelMode.BioCondition,
            SecondaryLabelMode = PLPLabelMode.BioCondition,
        };
        if (description != null)
            options.Description = description;
        // The engine the export records. Absent on a build that does not name its source, so the notes then lack it.
        typeof(PLPExportOptions).GetProperty("SearchEngine")?.SetValue(options, searchEngine);

        string path = Path.Combine(_scratch.Path, Guid.NewGuid().ToString("N") + ".plp");
        var export = typeof(PLPExportService).GetMethod(nameof(PLPExportService.Export))!;
        export.Invoke(null, new object?[] { runs, data, options, null, null, null, null, path, null });
        return ReadPlpDescription(path);
    }

    private async Task<(string ProjectPath, string Engine)> CreateProjectAsync(
        string name, string file, string engine, IReadOnlyList<string> runs)
    {
        string project = Path.Combine(_scratch.Path, name + ".db");
        await new ProjectDatabaseService(project).CreateProjectAsync(name, "");
        int plate = await new PlateService(project).CreatePlateAsync(new PlateInfo { PlateName = "Plate 1" });
        await new ParquetDataService(project).WriteImportAsync(
            new ParquetImportInfo
            {
                PlateId = plate, FileName = Path.GetFileName(file), FileHash = name, ImportTimestamp = DateTime.Now,
                CellCount = runs.Count, ColumnMappingJson = "{}", Engine = engine,
            },
            runs.Select(run => new RawFileInfo { RawFileName = run, PlateId = plate, BiologicalCondition = "A" }).ToList(),
            file, replacedImportId: null);
        string described = await new ParquetDataService(project).DescribeSearchEnginesAsync();
        SqlitePools.Release(project);
        return (project, described);
    }

    private async Task<string> ProjectAsync(string name, string file, string engine, IReadOnlyList<string> runs) =>
        (await CreateProjectAsync(name, file, engine, runs)).Engine;

    [Fact]
    public async Task TheFixtureProjectsExportNamesTheEngineAndTheProteinValues()
    {
        string orn = Path.Combine(_scratch.Path, "cells.orn");
        OrnFixture.Write(orn);
        string engine = await ProjectAsync("fixture", orn, SearchEngines.Orion, OrnFixture.Runs);
        var data = OrionResultReader.Read(orn);
        string caption = ProteinValues.Caption(data);

        string notes = ExportAndRead(data.RawFileNames.ToList(), data, engine);

        Assert.Equal("Orion 1.0.0.7", engine);
        Assert.StartsWith("Protein values: Orion protein-group quantity: ", caption);
        Assert.Contains("SCPBrowser Export", notes);
        Assert.Contains("Search engine: " + engine, notes);
        Assert.Contains(caption, notes);
    }

    [Fact]
    public async Task ADiannExportNamesTheEngineAndNotAProteinQuantity()
    {
        string report = Path.Combine(_scratch.Path, "report.parquet");
        await SyntheticReport.WriteAsync(report, [new("r1", "P1", "PEPTIDEA", 100), new("r2", "P1", "PEPTIDEA", 200)]);
        var runs = new List<string> { "r1", "r2" };
        string engine = await ProjectAsync("diann", report, SearchEngines.DiaNn, runs);
        var data = await new ParquetDataService().LoadParquetFileAsync(report, ColumnMapping.CreateDiannDefault());

        string notes = ExportAndRead(data.RawFileNames.ToList(), data, engine);

        Assert.Equal("DIA-NN", engine);
        Assert.Equal("", data.ProteinQuantityLabel);
        Assert.Contains("SCPBrowser Export", notes);
        Assert.Contains("Search engine: " + engine, notes);
        Assert.DoesNotContain("Protein values", notes);
    }

    [Theory]
    [InlineData("HeLa::Batch1")]
    [InlineData("HeLa:|:Batch1")]
    [InlineData("Line 1\nLine 2")]
    [InlineData("|")]
    public void ADescriptionWithDoubleColonPipeOrLineBreakStillKeepsTheEngineAndProteinValues(string description)
    {
        string orn = Path.Combine(_scratch.Path, Guid.NewGuid().ToString("N") + ".orn");
        OrnFixture.Write(orn);
        var data = OrionResultReader.Read(orn);
        string caption = ProteinValues.Caption(data);

        string notes = ExportAndRead(data.RawFileNames.ToList(), data, "Orion 1.0.0.7", description);

        Assert.Contains("Search engine: Orion 1.0.0.7", notes);
        Assert.Contains(caption, notes);
        Assert.False(notes.StartsWith("\u00b7", StringComparison.Ordinal));
        Assert.False(notes.StartsWith(" ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TheExportPanelWritesTheProjectsEngineAndProteinValuesIntoThePlpFile()
    {
        string orn = Path.Combine(_scratch.Path, "panel-cells.orn");
        OrnFixture.Write(orn);
        var (orionProject, _) = await CreateProjectAsync("panel-orion", orn, SearchEngines.Orion, OrnFixture.Runs);
        var orionData = OrionResultReader.Read(orn);
        foreach (string run in orionData.RawFileNames)
            orionData.BiologicalConditionPerFile[run] = "A";

        string report = Path.Combine(_scratch.Path, "panel-report.parquet");
        await SyntheticReport.WriteAsync(report, [new("r1", "P1", "PEPTIDEA", 100), new("r2", "P1", "PEPTIDEA", 200)]);
        var (diannProject, _) = await CreateProjectAsync("panel-diann", report, SearchEngines.DiaNn, ["r1", "r2"]);
        var diannData = await new ParquetDataService().LoadParquetFileAsync(report, ColumnMapping.CreateDiannDefault());
        foreach (string run in diannData.RawFileNames)
            diannData.BiologicalConditionPerFile[run] = "A";

        string orionPlp = Path.Combine(_scratch.Path, "panel-orion.plp");
        string diannPlp = Path.Combine(_scratch.Path, "panel-diann.plp");

        try
        {
            Assert.True(await ExportFromPanelAsync(orionProject, orionData, orionPlp));
            Assert.True(await ExportFromPanelAsync(diannProject, diannData, diannPlp));
        }
        finally
        {
            SqlitePools.Release(orionProject);
            SqlitePools.Release(diannProject);
        }

        string orionNotes = ReadPlpDescription(orionPlp);
        Assert.Contains("Search engine: Orion 1.0.0.7", orionNotes);
        Assert.Contains(ProteinValues.Caption(orionData), orionNotes);

        string diannNotes = ReadPlpDescription(diannPlp);
        Assert.Contains("Search engine: DIA-NN", diannNotes);
        Assert.DoesNotContain("Protein values", diannNotes);
    }

    private static Task<bool> ExportFromPanelAsync(string projectPath, ProteomicsData data, string outputPath) =>
        Sta.RunAsync(async () =>
        {
            var session = new ProjectSession(projectPath);
            var panel = new ExportPLPControl();
            var content = new ExportPanelContent(
                data, new HashSet<string>(), new Dictionary<string, CellTypePredictionResult>(),
                new Dictionary<string, int>(), new Dictionary<int, string>(), new(),
                new HashSet<string>(), new HashSet<string>(), new HashSet<string>(),
                data.RawFileNames.ToList(), new Dictionary<string, string>(), null!, null);
            panel.FollowSession(session, () => Task.FromResult(content));
            Assert.True(await panel.RebuildNowAsync());
            ((ComboBox)panel.FindName("PrimaryLabelComboBox")).SelectedItem = panel.FindName("PrimaryBioConditionItem");
            ((ComboBox)panel.FindName("SecondaryLabelComboBox")).SelectedItem = panel.FindName("SecondaryBioConditionItem");
            return await panel.ExportPlpAsync(() => Task.FromResult(outputPath));
        });
}
