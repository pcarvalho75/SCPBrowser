using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Load;

/// <summary>
/// A second Excel matrix with samples the project has already is refused with their names, the import that holds them and
/// where to delete it, and the project and its imports folder stay as they were.
/// </summary>
public sealed class GeneMatrixRepeatedSampleTests : IDisposable
{
    private readonly ScratchFolder _scratch = TestData.Scratch("repeatedsamples");

    public void Dispose() => _scratch.Dispose();

    [Fact]
    public async Task TheSamplesAreNamed()
    {
        string project = Path.Combine(_scratch.Path, "project.db");
        var database = new ProjectDatabaseService(project);
        await database.CreateProjectAsync("samples", "");
        await database.EnsureCellenOneTablesExistAsync();   // what an open does: the index that allows a run once
        var service = new ParquetDataService(project);

        async Task ImportAsync(string name, params string[] samples)
        {
            string workbook = Path.Combine(_scratch.Path, name);
            GeneMatrixAnnotationTests.WriteMatrix(workbook, [["Genes", .. samples], ["KRT1", .. samples.Select((_, i) => (object?)(i + 1.5))]]);
            var data = XlsxGeneMatrixParser.Parse(workbook);
            await GeneMatrixImport.ImportAsync(service, _scratch.Path, workbook, data,
                data.RawFileNames.Select(run => new Models.RawFileInfo { RawFileName = run, BiologicalCondition = "A" }).ToList(), plateId: null);
        }

        await ImportAsync("first.xlsx", "c1", "c2", "c3");
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => ImportAsync("second.xlsx", "c9", "c3", "c2"));
        var runs = (await service.GetRawFilesAsync()).Select(run => run.RawFileName).Order(StringComparer.Ordinal);
        var plates = await new PlateService(project).GetPlatesAsync();
        SqlitePools.Release(project);

        Assert.Equal("2 run(s) in this file are already in this project (e.g. c2, c3, in first.xlsx). " +
                     "Delete that import first: " + ParquetDataService.DeleteImportPlace + ".", refused.Message);
        Assert.Equal(["c1", "c2", "c3"], runs);
        Assert.Single(plates);
        Assert.Equal(["first.xlsx"], Directory.GetFiles(Path.Combine(_scratch.Path, "imports")).Select(Path.GetFileName));
    }
}
