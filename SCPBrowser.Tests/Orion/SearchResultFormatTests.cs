using OrionMS.OrnReading;
using Parquet;
using Parquet.Schema;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.Views;

namespace SCPBrowser.Tests.Orion;

/// <summary>
/// One detector says what a picked file is: an Orion result when Orion's package opens it, a DIA-NN report when it is a
/// Parquet file with Run, Protein.Group and Precursor.Quantity, and otherwise a refusal that names the file and what it
/// is; an .orn file the package refuses is refused with the package's own message after the path.
/// </summary>
public sealed class SearchResultFormatTests : IDisposable
{
    private readonly ScratchFolder _scratch = TestData.Scratch("detect");

    public void Dispose() => _scratch.Dispose();

    private string PathOf(string name) => Path.Combine(_scratch.Path, name);

    /// <summary>What the package says when it refuses <paramref name="path"/>.</summary>
    private static string PackageRefusal(string path)
    {
        var refusal = Assert.ThrowsAny<Exception>(() => OrnFile.Open(path).Dispose());
        return refusal.Message;
    }

    [Fact]
    public void TheFixtureAndItsTwinAreOrionResults()
    {
        string standard = PathOf("standard.orn"), twin = PathOf("twin.orn");
        OrnFixture.Write(standard);
        OrnFixture.WriteTwin(twin);

        foreach (string path in new[] { standard, twin })
        {
            var format = SearchResultFormat.Detect(path);
            Assert.Equal(SearchEngines.Orion, format.Engine);
            Assert.True(format.IsOrion);
            Assert.False(format.IsDiaNn);
            Assert.Null(format.Refusal);
            Assert.Equal(path, format.Path);
        }
    }

    [Fact]
    public async Task TheDiannTestReportIsADiannReport()
    {
        string path = PathOf("report.parquet");
        await SyntheticReport.WriteAsync(path, [new("Cell_01", "P1", "PEPTIDEK", 100)], withQValues: false);

        var format = SearchResultFormat.Detect(path);

        Assert.Equal(SearchEngines.DiaNn, format.Engine);
        Assert.True(format.IsDiaNn);
        Assert.False(format.IsOrion);
        Assert.Null(format.Refusal);
    }

    [Fact]
    public void TheRefusedFixtureIsRefusedWithThePackagesMessageAfterThePath()
    {
        string path = PathOf("other-format.orn");
        OrnFixture.WriteRefused(path);

        var format = SearchResultFormat.Detect(path);

        Assert.Null(format.Engine);
        Assert.False(format.IsOrion || format.IsDiaNn);
        Assert.Equal($"{path}: {PackageRefusal(path)}", format.Refusal);
        Assert.Contains("unsupported result format", format.Refusal);
    }

    [Fact]
    public void ATextFileRenamedAsAResultIsRefused()
    {
        string parquet = PathOf("renamed.parquet"), orn = PathOf("renamed.orn");
        File.WriteAllText(parquet, "Run\tProtein.Group\tPrecursor.Quantity\nCell_01\tP1\t100\n");
        File.Copy(parquet, orn);

        Assert.Equal($"{parquet} is neither an Orion result nor a DIA-NN report: it is not a Parquet file.",
            SearchResultFormat.Detect(parquet).Refusal);
        // Named as an Orion result, it gets the package's word on why it is not one.
        Assert.Equal($"{orn}: {PackageRefusal(orn)}", SearchResultFormat.Detect(orn).Refusal);
        Assert.Null(SearchResultFormat.Detect(orn).Engine);
    }

    /// <summary>A report copied in part is a damaged report, not another kind of file: the user is not sent looking for one.</summary>
    [Theory]
    [InlineData(0.5)]
    [InlineData(0.01)]
    public async Task AReportCutShortIsSaidToBeDamaged(double kept)
    {
        string whole = PathOf("whole.parquet"), cut = PathOf("cut.parquet");
        await SyntheticReport.WriteAsync(whole, [new("Cell_01", "P1", "PEPTIDEK", 100)]);
        byte[] bytes = File.ReadAllBytes(whole);
        File.WriteAllBytes(cut, bytes[..Math.Max(8, (int)(bytes.Length * kept))]);

        var format = SearchResultFormat.Detect(cut);

        Assert.Null(format.Engine);
        Assert.StartsWith($"{cut} is a Parquet file that cannot be read, so it may be damaged or only part of it may have been copied. " +
                          "Copy it again, or write it again with the search engine. The reader says: ", format.Refusal);
        Assert.DoesNotContain("not a Parquet file", format.Refusal);
    }

    [Fact]
    public async Task AParquetFileWithoutDiannsColumnsIsRefusedWithWhatItHas()
    {
        string path = PathOf("genes.parquet");
        var run = new DataField<string>("Run");
        var genes = new DataField<string>("Genes");
        await using (var stream = File.Create(path))
        await using (var writer = await ParquetWriter.CreateAsync(new ParquetSchema(run, genes), stream))
        {
            using var group = writer.CreateRowGroup();
            await group.WriteAsync(run, new[] { "Cell_01" });
            await group.WriteAsync(genes, new[] { "KRT1" });
        }

        var format = SearchResultFormat.Detect(path);

        Assert.Null(format.Engine);
        Assert.Equal($"{path} is neither an Orion result nor a DIA-NN report: it is a Parquet file without DIA-NN's " +
                     "Protein.Group, Precursor.Quantity (its columns: Run, Genes).", format.Refusal);
    }

    [Fact]
    public void AFileThatIsNotThereIsAnErrorNotARefusal()
    {
        Assert.Throws<FileNotFoundException>(() => SearchResultFormat.Detect(PathOf("gone.orn")));
    }
}
