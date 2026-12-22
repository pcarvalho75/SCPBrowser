using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.Load;
using SCPBrowser.Tests.Views;

namespace SCPBrowser.Tests.Orion;

/// <summary>
/// The project says what it holds: the Project Browser's Plate Data summary names each import with its search engine
/// and version, its runs, the search's q limit and the identifications Parallax added, for example
/// "cells.orn: Orion 1.0.0.7, 3 runs, q 1%, 1 ID added by Parallax (included)"; a DIA-NN import says "DIA-NN".
/// </summary>
public sealed class ProjectImportsTests : IDisposable
{
    private readonly ScratchFolder _scratch = TestData.Scratch("projectimports");

    public void Dispose() => _scratch.Dispose();

    /// <summary>A project in <paramref name="name"/> with one import of <paramref name="file"/>, written by the import write; returns it and the data its load reads.</summary>
    private async Task<(string Project, ProteomicsData Loaded)> ProjectAsync(string name, string file, string engine, IReadOnlyList<string> runs,
        ImportOptions? options = null)
    {
        string folder = Path.Combine(_scratch.Path, name);
        Directory.CreateDirectory(folder);
        string project = Path.Combine(folder, "project.db");
        await new ProjectDatabaseService(project).CreateProjectAsync(name, "");
        int plate = await new PlateService(project).CreatePlateAsync(new PlateInfo { PlateName = "Plate 1" });
        var service = new ParquetDataService(project);
        await service.WriteImportAsync(new ParquetImportInfo
            {
                PlateId = plate, FileName = Path.GetFileName(file), FileHash = name, ImportTimestamp = DateTime.Now, CellCount = runs.Count,
                Engine = engine, ImportOptionsJson = options?.ToJson(),
                ColumnMappingJson = engine == SearchEngines.Orion ? "{}" : JsonSerializer.Serialize(ColumnMapping.CreateDiannDefault()),
            },
            runs.Select(run => new RawFileInfo { RawFileName = run, PlateId = plate, BiologicalCondition = "A" }).ToList(), file, replacedImportId: null);
        var loaded = await service.LoadMultipleParquetFilesAsync([file], ColumnMapping.CreateDiannDefault());
        SqlitePools.Release(project);
        return (project, loaded);
    }

    private string Orn(string name, Action<string> write)
    {
        string path = Path.Combine(_scratch.Path, name);
        write(path);
        return path;
    }

    private async Task<string> DiannReportAsync()
    {
        string path = Path.Combine(_scratch.Path, "report.parquet");
        await SyntheticReport.WriteAsync(path, [new("Cell_01", "P1", "PEPTIDEK", 100), new("Cell_02", "P1", "PEPTIDEK", 120)]);
        return path;
    }

    [Fact]
    public async Task EachImportIsDescribedWithItsEngineRunsQLimitAndParallaxCounts()
    {
        string cells = Orn("cells.orn", p => OrnFixture.Write(p)), twin = Orn("twin.orn", OrnFixture.WriteTwin);
        var (orion, orionData) = await ProjectAsync("orion", cells, SearchEngines.Orion, OrnFixture.Runs);
        var (excluded, excludedData) = await ProjectAsync("excluded", cells, SearchEngines.Orion, OrnFixture.Runs,
            new ImportOptions { ProteinQuantity = ImportOptions.ProteinGroupQuantity, ExcludeParallaxAdded = true, SearchQLimit = 0.01 });
        var (plain, plainData) = await ProjectAsync("twin", twin, SearchEngines.Orion, OrnFixture.Runs);
        var (diann, diannData) = await ProjectAsync("diann", await DiannReportAsync(), SearchEngines.DiaNn, ["Cell_01", "Cell_02"]);

        Assert.Equal(["cells.orn: Orion 1.0.0.7, 3 runs, q 1%, 1 ID added by Parallax (included)"],
            await LinesAsync(orion, orionData));
        Assert.Equal(["cells.orn: Orion 1.0.0.7, 3 runs, q 1%, 1 ID added by Parallax (excluded)"],
            await LinesAsync(excluded, excludedData));
        Assert.Equal(["twin.orn: Orion 1.0.0.7, 3 runs, q 1%"], await LinesAsync(plain, plainData));
        Assert.Equal(["report.parquet: DIA-NN, 2 runs"], await LinesAsync(diann, diannData));
        // Without the loaded data the Parallax count is not known and not claimed.
        Assert.Equal(["cells.orn: Orion 1.0.0.7, 3 runs, q 1%"], await LinesAsync(orion, null));
        SqlitePools.Release(orion, excluded, plain, diann);
    }

    /// <summary>The lines that describe the project's imports.</summary>
    private static async Task<string[]> LinesAsync(string project, ProteomicsData? loaded) =>
        (await new ParquetDataService(project).DescribeImportsAsync(loaded)).Select(import => import.Text).ToArray();

    /// <summary>The Plate Data summary of <paramref name="project"/>, its imports' line and a picture of it.</summary>
    private static async Task<(string Imports, bool Shown, string Picture)> PlateDataAsync(string project, ProteomicsData? loaded, string picture)
    {
        var seen = await Sta.RunAsync(async () =>
        {
            var browser = new PlateBrowserControl { LoadedDataSource = () => loaded };
            await browser.LoadDataAsync(project);
            var imports = ((ItemsControl)browser.FindName("ImportsList")).Items.Cast<PlateBrowserControl.ImportItem>();
            string path = await Renders.SaveAsync(browser, picture, 900, 600);
            return (string.Join(Environment.NewLine, imports.Select(import => import.Text)),
                ((ScrollViewer)browser.FindName("ImportsArea")).Visibility == Visibility.Visible, path);
        });
        SqlitePools.Release(project);
        return seen;
    }

    [Fact]
    public async Task ThePlateDataSummaryShowsTheLineForAnOrionAndADiannProject()
    {
        var (orion, orionData) = await ProjectAsync("orion", Orn("cells.orn", p => OrnFixture.Write(p)), SearchEngines.Orion, OrnFixture.Runs);
        var (diann, diannData) = await ProjectAsync("diann", await DiannReportAsync(), SearchEngines.DiaNn, ["Cell_01", "Cell_02"]);

        var orionSeen = await PlateDataAsync(orion, orionData, "e5-plate-data-orion");
        var diannSeen = await PlateDataAsync(diann, diannData, "e5-plate-data-diann");

        Assert.Equal(("cells.orn: Orion 1.0.0.7, 3 runs, q 1%, 1 ID added by Parallax (included)", true), (orionSeen.Imports, orionSeen.Shown));
        Assert.Equal(("report.parquet: DIA-NN, 2 runs", true), (diannSeen.Imports, diannSeen.Shown));
        Assert.True(File.Exists(orionSeen.Picture));
        Assert.True(File.Exists(diannSeen.Picture));
    }

    [Theory]
    [InlineData(SearchEngines.Orion, ".orn", "Orion 1.0.0.7, 1 run, q 1%", ", at least 3 fragments")]
    [InlineData(SearchEngines.DiaNn, ".parquet", "DIA-NN, 1 run", "")]
    public async Task TheProjectBrowserAppendsStoredFiltersAndKeepsTheOldImportLine(string engine, string extension,
        string baseDescription, string fragmentDescription)
    {
        string project = Path.Combine(_scratch.Path, engine + ".db");
        await new ProjectDatabaseService(project).CreateProjectAsync("Protein filters", "");
        int plate = await new PlateService(project).CreatePlateAsync(new PlateInfo { PlateName = "Plate 1" });
        var service = new ParquetDataService(project);
        bool orion = engine == SearchEngines.Orion;
        var engineOptions = new ImportOptions { SearchQLimit = orion ? 0.01 : null };
        var filters = new ProteinFilterValues(0.01, 2, 3);
        string legacy = "legacy" + extension;
        string filtered = "filtered" + extension;
        await AddImportAsync(legacy, "old-run", engineOptions, new DateTime(2026, 1, 1));
        await AddImportAsync(filtered, "new-run", filters.WriteTo(engineOptions, engine), new DateTime(2026, 1, 2));

        var loaded = new ProteomicsData { RawFileNames = ["old-run", "new-run"] };
        var seen = await PlateDataAsync(project, loaded, "project-browser-protein-filters-" + engine);
        Assert.True(seen.Shown);
        Assert.Equal(new[]
        {
            $"{legacy}: {baseDescription}",
            $"{filtered}: {baseDescription}, protein q 0.01, at least 2 peptides{fragmentDescription}",
        }, seen.Imports.Split(Environment.NewLine));
        Assert.True(File.Exists(seen.Picture));

        async Task AddImportAsync(string file, string run, ImportOptions options, DateTime timestamp)
        {
            int id = await service.InsertParquetImportAsync(new ParquetImportInfo
            {
                PlateId = plate, FileName = file, FileHash = file, ImportTimestamp = timestamp, CellCount = 1,
                ColumnMappingJson = "{}", Engine = engine, EngineVersion = orion ? "1.0.0.7" : null,
                ImportOptionsJson = options.ToJson(),
            });
            await service.InsertRawFilesAsync(id,
                [new RawFileInfo { RawFileName = run, PlateId = plate, BiologicalCondition = "A" }]);
        }
    }

    [Fact]
    public async Task MinimumOneFragmentUsesSingularAndExplicitOffKeepsTheOldLine()
    {
        string project = Path.Combine(_scratch.Path, "fragment-singular.db");
        await new ProjectDatabaseService(project).CreateProjectAsync("Fragment singular", "");
        int plate = await new PlateService(project).CreatePlateAsync(new PlateInfo { PlateName = "Plate 1" });
        var service = new ParquetDataService(project);
        var baseOptions = new ImportOptions { SearchQLimit = 0.01 };

        int oneId = await service.InsertParquetImportAsync(new ParquetImportInfo
        {
            PlateId = plate, FileName = "one.orn", FileHash = "one", ImportTimestamp = new DateTime(2026, 1, 1), CellCount = 1,
            ColumnMappingJson = "{}", Engine = SearchEngines.Orion, EngineVersion = "1.0.0.7",
            ImportOptionsJson = new ProteinFilterValues(0.01, 1, 1).WriteTo(baseOptions, SearchEngines.Orion).ToJson(),
        });
        await service.InsertRawFilesAsync(oneId,
            [new RawFileInfo { RawFileName = "run-1", PlateId = plate, BiologicalCondition = "A" }]);

        int offId = await service.InsertParquetImportAsync(new ParquetImportInfo
        {
            PlateId = plate, FileName = "off.orn", FileHash = "off", ImportTimestamp = new DateTime(2026, 1, 2), CellCount = 1,
            ColumnMappingJson = "{}", Engine = SearchEngines.Orion, EngineVersion = "1.0.0.7",
            ImportOptionsJson = ProteinFilterValues.Off.WriteTo(baseOptions, SearchEngines.Orion).ToJson(),
        });
        await service.InsertRawFilesAsync(offId,
            [new RawFileInfo { RawFileName = "run-2", PlateId = plate, BiologicalCondition = "A" }]);

        Assert.Equal(new[]
        {
            "one.orn: Orion 1.0.0.7, 1 run, q 1%, protein q 0.01, at least 1 fragment",
            "off.orn: Orion 1.0.0.7, 1 run, q 1%",
        }, await LinesAsync(project, null));
        SqlitePools.Release(project);
    }

    [Fact]
    public async Task OutOfRangeStoredFilterOptionsDoNotFailTheImportList()
    {
        string project = Path.Combine(_scratch.Path, "out-of-range-options.db");
        await new ProjectDatabaseService(project).CreateProjectAsync("Out of range options", "");
        int plate = await new PlateService(project).CreatePlateAsync(new PlateInfo { PlateName = "Plate 1" });
        var service = new ParquetDataService(project);

        int id = await service.InsertParquetImportAsync(new ParquetImportInfo
        {
            PlateId = plate, FileName = "future.orn", FileHash = "future", ImportTimestamp = new DateTime(2026, 1, 1), CellCount = 1,
            ColumnMappingJson = "{}", Engine = SearchEngines.Orion, EngineVersion = "1.0.0.7",
            ImportOptionsJson = "{\"search_q_limit\":0.01,\"protein_group_q\":2,\"minimum_fragments\":50}",
        });
        await service.InsertRawFilesAsync(id,
            [new RawFileInfo { RawFileName = "run-1", PlateId = plate, BiologicalCondition = "A" }]);

        Assert.Equal(
            ["future.orn: Orion 1.0.0.7, 1 run, q 1%"],
            await LinesAsync(project, null));
        SqlitePools.Release(project);
    }

    /// <summary>A project of the last release (its import recorded before the engine was) says DIA-NN.</summary>
    [ReleaseProjectsFact]
    public async Task AProjectOfTheLastReleaseSaysDiann()
    {
        string source = TestData.PathOf(ReleaseProjectsFactAttribute.Folder, "profile");
        string copy = Path.Combine(_scratch.Path, "release-profile");
        foreach (string file in Directory.GetFiles(source, "*", SearchOption.AllDirectories))
        {
            string target = Path.Combine(copy, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
        }

        var seen = await PlateDataAsync(Path.Combine(copy, "project.db"), null, "e5-plate-data-release-1.0.0.22");

        Assert.Equal(("diann_result.xlsx: DIA-NN, 113 runs", true), (seen.Imports, seen.Shown));
    }
}
