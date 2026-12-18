using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Classification;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Orion;

/// <summary>
/// The exports name the search engine without changing what they hold: a CSV export of an Orion project is suggested
/// under a name with "_Orion" (a DIA-NN project's names are today's), and the HTML reports (the evaluation report, the
/// confidence map, the benchmark page) say "Search engine: Orion 1.0.0.7" in their subtitle.
/// </summary>
public sealed class ExportSearchEngineTests : IDisposable
{
    private readonly ScratchFolder _scratch = TestData.Scratch("exportengine");

    public void Dispose() => _scratch.Dispose();

    [Theory]
    [InlineData("protein_matrix.csv", "Orion 1.0.0.7", "protein_matrix_Orion.csv")]
    [InlineData("protein_matrix.csv", "Orion 1.0.0.7 and 1.0.0.9", "protein_matrix_Orion.csv")]
    [InlineData("negative_control_proteins.csv", "DIA-NN; Orion 1.0.0.9", "negative_control_proteins_Orion.csv")]
    [InlineData("protein_matrix.csv", "DIA-NN", "protein_matrix.csv")]
    [InlineData("protein_matrix.csv", "", "protein_matrix.csv")]
    [InlineData("protein_matrix.csv", null, "protein_matrix.csv")]
    [InlineData("Cell_01_proteins.csv", "Orion", "Cell_01_proteins_Orion.csv")]
    public void AnOrionProjectsExportIsSuggestedUnderANameThatSaysSo(string name, string? engines, string suggested)
    {
        Assert.Equal(suggested, SearchEngines.SuggestedFileName(name, engines));
    }

    private async Task<(string Project, int Plate)> ProjectAsync(string name)
    {
        string project = Path.Combine(_scratch.Path, name + ".db");
        await new ProjectDatabaseService(project).CreateProjectAsync(name, "");
        int plate = await new PlateService(project).CreatePlateAsync(new PlateInfo { PlateName = "Plate 1" });
        return (project, plate);
    }

    private static Task Import(string project, int plate, string file, string engine, string? version) =>
        new ParquetDataService(project).InsertParquetImportAsync(new ParquetImportInfo
        {
            PlateId = plate, FileName = file, FileHash = file, ImportTimestamp = DateTime.Now, ColumnMappingJson = "{}",
            Engine = engine, EngineVersion = version,
        });

    [Fact]
    public async Task TheProjectsEnginesAreDescribedFromItsImportRecords()
    {
        var (empty, _) = await ProjectAsync("empty");
        var (orion, orionPlate) = await ProjectAsync("orion");
        await Import(orion, orionPlate, "a.orn", SearchEngines.Orion, "1.0.0.7");
        await Import(orion, orionPlate, "b.orn", SearchEngines.Orion, "1.0.0.9");
        await Import(orion, orionPlate, "c.orn", SearchEngines.Orion, "1.0.0.7");
        var (diann, diannPlate) = await ProjectAsync("diann");
        await Import(diann, diannPlate, "report.parquet", SearchEngines.DiaNn, null);
        var (mixed, mixedPlate) = await ProjectAsync("mixed");
        await Import(mixed, mixedPlate, "a.orn", SearchEngines.Orion, "1.0.0.7");
        await Import(mixed, mixedPlate, "report.parquet", SearchEngines.DiaNn, null);

        Assert.Equal("", await new ParquetDataService(empty).DescribeSearchEnginesAsync());
        Assert.Equal("Orion 1.0.0.7 and 1.0.0.9", await new ParquetDataService(orion).DescribeSearchEnginesAsync());
        Assert.Equal("DIA-NN", await new ParquetDataService(diann).DescribeSearchEnginesAsync());
        Assert.Equal("Orion 1.0.0.7; DIA-NN", await SearchEngines.DescribeForExportAsync(mixed));
        Assert.Equal("", await SearchEngines.DescribeForExportAsync(null));
        string nowhere = Path.Combine(_scratch.Path, "no such project.db");
        Assert.Equal("", await SearchEngines.DescribeForExportAsync(nowhere));
        Assert.False(File.Exists(nowhere));                                   // asking created no database
        SqlitePools.Release(empty, orion, diann, mixed);
    }

    [Fact]
    public void TheHtmlReportsNameTheEngineInTheirSubtitleAndOnlyWhenGivenOne()
    {
        var data = TestProjects.ClassData(classes: 2, cellsPerClass: 6, genes: 60, seed: 41);
        var report = ClassifierEvaluationService.Run(data, new ClassifierEvaluationService.Options
        {
            Folds = 2, Repeats = 1, RunLoocv = false, LearningCurveSizes = [], RunSubsetStability = false,
        });
        var map = ConfidenceMapBuilder.Compute(data, ClassifierMethods.Profile);
        var rows = new List<ClassifierBenchmark.Row>
        {
            new() { Scorer = ClassifierBenchmark.Scorer.QScore, Regime = new ClassifierBenchmark.Regime("all"), Predictions = 4, Correct = 3 },
        };
        string withEngine = Path.Combine(_scratch.Path, "benchmark-orion.html"), without = Path.Combine(_scratch.Path, "benchmark.html");
        ClassifierBenchmark.WriteHtml(rows, [], withEngine, "Cells", "Orion 1.0.0.7");
        ClassifierBenchmark.WriteHtml(rows, [], without, "Cells");

        const string Named = "Search engine: Orion 1.0.0.7 · ";
        Assert.Contains("<p class=\"sub\">Project · " + Named, EvaluationReportBuilder.Build(report, "Project", "Orion 1.0.0.7"));
        Assert.Contains("<p class=\"sub\">Project · " + Named, ConfidenceMapBuilder.BuildHtml(map, "Project", "Orion 1.0.0.7"));
        Assert.Contains("<p>" + Named + "Cells</p>", File.ReadAllText(withEngine));
        Assert.Equal(EvaluationReportBuilder.Build(report, "Project"), EvaluationReportBuilder.Build(report, "Project", ""));
        Assert.DoesNotContain("Search engine", EvaluationReportBuilder.Build(report, "Project"));
        Assert.DoesNotContain("Search engine", ConfidenceMapBuilder.BuildHtml(map, "Project"));
        Assert.Contains("<p>Cells</p>", File.ReadAllText(without));
    }
}
