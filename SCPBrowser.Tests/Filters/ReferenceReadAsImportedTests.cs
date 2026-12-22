using System.Windows.Controls;
using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.Views;
using Xunit.Abstractions;

namespace SCPBrowser.Tests.Filters;

/// <summary>
/// A reference built from a file the project has imported holds what the project's cells hold: the file is read with the
/// filters of that import, found by its contents, whatever its name or folder. Any other file is read without filters.
/// </summary>
public sealed class ReferenceReadAsImportedTests(ITestOutputHelper output) : IDisposable
{
    private readonly ScratchFolder _scratch = TestData.Scratch("referencefilters");

    public void Dispose() => _scratch.Dispose();

    /// <summary>A project that imported <paramref name="source"/> with <paramref name="options"/>; returns project.db.</summary>
    private async Task<string> ProjectAsync(string source, string engine, ImportOptions options)
    {
        string folder = Path.Combine(_scratch.Path, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(folder, "imports"));
        string project = Path.Combine(folder, "project.db"), target = Path.Combine(folder, "imports", "imported" + Path.GetExtension(source));
        File.Copy(source, target);
        await new ProjectDatabaseService(project).CreateProjectAsync("reference", "");
        int plate = await new PlateService(project).CreatePlateAsync(new PlateInfo { PlateName = "Plate 1" });
        var service = new ParquetDataService(project);
        var runs = (await service.ReadImportPreviewAsync(target, engine, options)).RawFileNames;
        await service.WriteImportAsync(new ParquetImportInfo
            {
                PlateId = plate, FileName = Path.GetFileName(target), FileHash = service.CalculateFileHash(target), ImportTimestamp = DateTime.Now,
                ColumnMappingJson = "{}", Engine = engine, ImportOptionsJson = options.ToJson(),
            },
            runs.Select(run => new RawFileInfo { RawFileName = run, PlateId = plate, BiologicalCondition = "A" }).ToList(), target, replacedImportId: null);
        SqlitePools.Release(project);
        return project;
    }

    /// <summary>The data and the line of the dialog that labels the runs of <paramref name="file"/> for a reference of <paramref name="project"/>.</summary>
    private static async Task<(ProteomicsData Data, string Info)> LabelAsync(string file, string? project)
    {
        var read = await Sta.RunAsync(async () =>
        {
            var dialog = new ParquetReferenceLabelDialog(file, project);
            await dialog.Loading;
            string info = ((TextBlock)dialog.FindName("FileInfoText")).Text;
            dialog.Close();
            return (dialog.LoadedData, info);
        });
        if (project != null)
            SqlitePools.Release(project);
        return read;
    }

    [Fact]
    public async Task AReportOfTheProjectIsReadWithTheFiltersOfItsImport()
    {
        string report = Path.Combine(_scratch.Path, "elsewhere.parquet");
        await SyntheticReport.WriteAsync(report,
        [
            new("run1", "P1", "PEPTIDEAK", 100), new("run1", "P1", "PEPTIDECK", 100), new("run1", "P2", "PEPTIDEDK", 100),   // P2: one peptide
        ]);
        string project = await ProjectAsync(report, SearchEngines.DiaNn, new ImportOptions { MinimumPeptides = 2 });

        var (data, info) = await LabelAsync(report, project);
        Assert.Equal(["P1"], data.ProteinQuantMatrix.Keys);
        Assert.Equal("elsewhere.parquet  |  1 run, 1 protein group, read with the filters of this project's import imported.parquet", info);

        // The same file for a project that did not import it, and another file for this one: no filter.
        string other = Path.Combine(_scratch.Path, "other.parquet");
        await SyntheticReport.WriteAsync(other, [new("run9", "P1", "PEPTIDEAK", 100), new("run9", "P2", "PEPTIDEDK", 100)]);
        Assert.Equal(["P1", "P2"], (await LabelAsync(report, null)).Data.ProteinQuantMatrix.Keys);
        var (unfiltered, plain) = await LabelAsync(other, project);
        Assert.Equal(["P1", "P2"], unfiltered.ProteinQuantMatrix.Keys);
        Assert.Equal("other.parquet  |  1 run, 2 protein groups", plain);
    }

    [Fact]
    public async Task AnOrionResultOfTheProjectIsReadWithoutTheIdsItsImportLeftOut()
    {
        string orn = Path.Combine(_scratch.Path, "cells.orn");
        OrnFixture.Write(orn);
        string project = await ProjectAsync(orn, SearchEngines.Orion, new ImportOptions { ExcludeParallaxAdded = true });

        var (data, _) = await LabelAsync(orn, project);

        // Group A is in Cell_03 only through the row Parallax added.
        Assert.DoesNotContain(OrnFixture.GroupA, data.ProteinsPerFile[OrnFixture.Run3]);
        Assert.Contains(OrnFixture.GroupA, OrionResultReader.Read(orn).ProteinsPerFile[OrnFixture.Run3]);
    }

    /// <summary>The numbers of the finding: diann-12743 at the defaults, and the 30 cells with 2 peptides and Parallax left out.</summary>
    [OrionDataTheory]
    [InlineData(OrionData.HelaDiaNn, SearchEngines.DiaNn, 1, false)]
    [InlineData(OrionData.HelaDiaNn, SearchEngines.DiaNn, 2, false)]
    [InlineData(OrionData.ThirtyCells, SearchEngines.Orion, 2, true)]
    [Trait(TestCategory.Name, TestCategory.Slow)]
    public async Task TheReferenceOfARealFileHoldsTheProjectsGroups(string file, string engine, int minimumPeptides, bool excludeParallax)
    {
        string path = OrionData.PathOf(file);
        var options = new ProteinFilterValues(0.01, minimumPeptides, 3).WriteTo(new ImportOptions { ExcludeParallaxAdded = excludeParallax }, engine);
        string project = await ProjectAsync(path, engine, options);
        var cells = await new ParquetDataService(project).LoadParquetFileAsync(
            Directory.GetFiles(Path.Combine(Path.GetDirectoryName(project)!, "imports"))[0], ColumnMapping.CreateDiannDefault());

        var reference = (await LabelAsync(path, project)).Data;
        int unfiltered = (await LabelAsync(path, null)).Data.TotalProteinGroups;

        output.WriteLine($"{file}, {minimumPeptides} peptides: cells {cells.TotalProteinGroups}, reference {reference.TotalProteinGroups}, without the import's filters {unfiltered}");
        Assert.Equal(cells.ProteinQuantMatrix.Keys.Order(StringComparer.Ordinal), reference.ProteinQuantMatrix.Keys.Order(StringComparer.Ordinal));
        Assert.True(unfiltered > reference.TotalProteinGroups);
    }
}
