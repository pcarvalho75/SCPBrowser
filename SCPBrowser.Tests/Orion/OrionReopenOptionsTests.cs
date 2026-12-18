using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.Load;
using SCPBrowser.Tests.State;

namespace SCPBrowser.Tests.Orion;

/// <summary>
/// A reopened Orion project is read with the options its import recorded: the project open and the coverage panel read
/// the .orn as the import did, so the Parallax counts, the exclusion choice and the filter sentence are what the import
/// showed; and a changed option changes the data, so the stored labels' input fingerprints (the K5 rule) no longer
/// match and the labels are not served.
/// </summary>
[Collection(TimingLogCollection.Name)] // serial with the other tests that open the main window
public sealed class OrionReopenOptionsTests : IDisposable
{
    private readonly ScratchFolder _scratch = TestData.Scratch("orionreopenoptions");

    public void Dispose() => _scratch.Dispose();

    private static readonly ImportOptions Excluding = new()
    {
        ProteinQuantity = ImportOptions.ProteinGroupQuantity, ExcludeParallaxAdded = true, PrecursorQ = 0.01, ProteinQ = 0.01, SearchQLimit = 0.01,
    };

    /// <summary>A project holding one import of the fixture, written by the import write with <paramref name="options"/>.</summary>
    private async Task<(string Project, string Orn)> ProjectAsync(ImportOptions options)
    {
        string folder = Path.Combine(_scratch.Path, "project");
        string imports = Path.Combine(folder, "imports");
        Directory.CreateDirectory(imports);
        string project = Path.Combine(folder, "project.db");
        await new ProjectDatabaseService(project).CreateProjectAsync("orion", "");
        int plate = await new PlateService(project).CreatePlateAsync(new PlateInfo { PlateName = "Plate 1" });
        string orn = Path.Combine(imports, "cells.orn");
        OrnFixture.Write(orn);
        await new ParquetDataService(project).WriteImportAsync(new ParquetImportInfo
            {
                PlateId = plate, FileName = "cells.orn", FileHash = "h", ImportTimestamp = DateTime.Now, CellCount = OrnFixture.Runs.Count,
                ColumnMappingJson = "{}", Engine = SearchEngines.Orion, ImportOptionsJson = options.ToJson(),
            },
            OrnFixture.Runs.Select(run => new RawFileInfo { RawFileName = run, PlateId = plate, BiologicalCondition = "A" }).ToList(),
            orn, replacedImportId: null);
        SqlitePools.Release(project);
        return (project, orn);
    }

    private static List<string> Facts(ProteomicsData data) =>
    [
        data.DescribeParallax(), data.IdentificationFilter, data.ProteinQuantityLabel,
        .. data.RawFileNames.Select(run =>
            $"{run}: {string.Join(",", data.ProteinsPerFile[run].Order())} | {string.Join(",", data.PeptidesPerFile[run].Order())} | {data.TotalIonCurrentPerFile[run]:R}"),
        .. data.ProteinQuantMatrix.OrderBy(kv => kv.Key, StringComparer.Ordinal)
            .Select(kv => kv.Key + ": " + string.Join(",", kv.Value.OrderBy(c => c.Key, StringComparer.Ordinal).Select(c => $"{c.Key}={c.Value:R}"))),
    ];

    [Fact]
    public async Task TheProjectOpensWithTheImportsExclusionCountsAndSentence()
    {
        var (project, orn) = await ProjectAsync(Excluding);
        var imported = Facts(OrionResultReader.Read(orn, Excluding));
        List<string>? opened = null;

        await Sta.RunAsync(async () =>
        {
            MainWindow window = ProjectWindow.Create();
            try
            {
                await LoadProject.OpenAsync(window, project);
                opened = Facts(ProjectWindow.Field<ProjectSession>(window, "_session").Filters.OriginalData);
            }
            finally
            {
                window.Close();
            }
        });
        SqlitePools.Release(project);

        Assert.Equal("1 ID added by Parallax (excluded)", imported[0]);
        Assert.Equal(imported, opened);
    }

    [Fact]
    public async Task TheCoveragePanelReadsTheOrionResultWithTheImportsOptions()
    {
        var (project, orn) = await ProjectAsync(Excluding);

        var withProject = new ProteinCoverageService { ProjectDatabasePath = project };
        var asImported = await withProject.GetPeptidesFromParquetAsync([orn], OrnFixture.GroupA, null);
        var withoutProject = await new ProteinCoverageService().GetPeptidesFromParquetAsync([orn], OrnFixture.GroupA, null);
        SqlitePools.Release(project);

        // LSDQWNPER in run 3 is the row Parallax added: left out as the import chose, kept by the reader's defaults.
        Assert.Equal((2000.0, 1), asImported["LSDQWNPER"]);
        Assert.Equal((3200.0, 2), withoutProject["LSDQWNPER"]);
    }

    [Fact]
    public void AChangedOptionChangesTheInputFingerprintsOfTheRunsItTouches()
    {
        string orn = Path.Combine(_scratch.Path, "cells.orn");
        OrnFixture.Write(orn);

        var kept = ClassificationInputs.RunFingerprints(OrionResultReader.Read(orn), OrnFixture.Runs, "parameters", "reference");
        var excluded = ClassificationInputs.RunFingerprints(OrionResultReader.Read(orn, Excluding), OrnFixture.Runs, "parameters", "reference");

        Assert.Equal(kept[OrnFixture.Run1], excluded[OrnFixture.Run1]);
        Assert.Equal(kept[OrnFixture.Run2], excluded[OrnFixture.Run2]);
        Assert.NotEqual(kept[OrnFixture.Run3], excluded[OrnFixture.Run3]);   // run 3's stored label is no longer served
    }
}
