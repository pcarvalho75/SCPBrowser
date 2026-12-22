using System.Reflection;
using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.Orion;
using SCPBrowser.Tests.Views;

namespace SCPBrowser.Tests.Load;

/// <summary>
/// The rows of a DIA-NN report have one reader: what the protein coverage adds up is, to the bit, the protein matrix the
/// load builds, at any cutoffs and protein filters, and no other file of the program decodes a row group.
/// </summary>
public sealed class DiannRowSourceTests : IDisposable
{
    private readonly ScratchFolder _scratch = TestData.Scratch("rowsource");

    public void Dispose() => _scratch.Dispose();

    /// <summary>The matrix the coverage's rows add up to, in the order the rows come.</summary>
    private static async Task<Dictionary<string, Dictionary<string, double>>> FromCoverageAsync(string report, ImportOptions? options)
    {
        var read = typeof(ProteinCoverageService).GetMethod("ReadRowsAsync", BindingFlags.Static | BindingFlags.NonPublic)!;
        var matrix = new Dictionary<string, Dictionary<string, double>>();
        await (Task)read.Invoke(null, [report, ParquetDataService.DefaultQValueThreshold, ParquetDataService.DefaultQValueThreshold,
            new Action<string, string, string, double>((run, protein, _, quantity) =>
            {
                if (!matrix.TryGetValue(protein, out var row))
                    matrix[protein] = row = [];
                row[run] = row.GetValueOrDefault(run) + quantity;
            }), options])!;
        return matrix;
    }

    private static async Task AssertSameRowsAsync(string report, ImportOptions? options)
    {
        var service = new ParquetDataService();
        var loaded = options == null
            ? await service.LoadParquetFileAsync(report, ColumnMapping.CreateDiannDefault())
            : await service.ReadImportPreviewAsync(report, SearchEngines.DiaNn, options);

        var coverage = await FromCoverageAsync(report, options);

        Assert.NotEmpty(coverage);
        Assert.Equal(loaded.ProteinQuantMatrix.Keys, coverage.Keys);
        foreach (var (protein, row) in loaded.ProteinQuantMatrix)
            Assert.Equal(row.Select(cell => (cell.Key, BitConverter.DoubleToInt64Bits(cell.Value))),
                coverage[protein].Select(cell => (cell.Key, BitConverter.DoubleToInt64Bits(cell.Value))));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task TheCoverageAddsUpToTheLoadedMatrix(int minimumPeptides)
    {
        string report = Path.Combine(_scratch.Path, $"report{minimumPeptides}.parquet");
        await SyntheticReport.WriteAsync(report,
        [
            new("run1", "P1", "PEPTIDEAK", 0.1), new("run1", "P1", "PEPTIDECK", 0.2), new("run2", "P1", "PEPTIDEAK", 0.7),
            new("run1", "P2", "PEPTIDEDK", 3), new("run2", "P2", "PEPTIDEDK", 1e9), new("run2", "P2", "PEPTIDEEK", 5, QValue: 0.02f),
            new("run2", "P3", "PEPTIDEFK", 7, ProteinQValue: 0.02f), new("run3", "P3", "PEPTIDEFK", 9, QValue: float.NaN),
        ]);

        await AssertSameRowsAsync(report, minimumPeptides == 1 ? null : new ImportOptions { MinimumPeptides = minimumPeptides });
    }

    [OrionDataTheory]
    [InlineData(OrionData.HelaDiaNn, 1)]
    [InlineData(OrionData.HelaDiaNn, 2)]
    [Trait(TestCategory.Name, TestCategory.Slow)]
    public Task TheCoverageOfARealReportAddsUpToTheLoadedMatrix(string file, int minimumPeptides) =>
        AssertSameRowsAsync(OrionData.PathOf(file), minimumPeptides == 1 ? null : new ImportOptions { MinimumPeptides = minimumPeptides, ProteinGroupQ = 0.01 });

    [Fact]
    public void NoOtherFileOfTheProgramDecodesARowGroup()
    {
        string root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "SCPBrowser.sln")))
            root = Path.GetDirectoryName(root) ?? throw new DirectoryNotFoundException("SCPBrowser.sln not found above the tests.");
        var readers = Directory.EnumerateFiles(Path.Combine(root, "SCPBrowser"), "*.cs", SearchOption.AllDirectories)
            .Where(file => !file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}"))
            .Where(file => File.ReadAllText(file).Contains("OpenRowGroupReader("))
            .Select(Path.GetFileName);

        Assert.Equal(["DiannReportRows.cs"], readers);
    }
}
