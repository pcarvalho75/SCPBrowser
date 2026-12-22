using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Load;

/// <summary>
/// A gene with two rows in an Excel gene matrix: the values of its rows are added, in the matrix and in each sample's
/// summed intensity alike, the gene counts once among a sample's detected genes, and the import names the gene.
/// </summary>
public sealed class GeneMatrixDuplicateTests
{
    /// <summary>GENE1 has two rows (10 then 100 in run1, only the second in run2); GENE2 one row.</summary>
    private static string MatrixWithARepeatedGene()
    {
        string path = Path.Combine(TestData.NewScratchFolder("genematrixdup"), "matrix.xlsx");
        GeneMatrixAnnotationTests.WriteMatrix(path,
        [
            ["Genes", @"C:\data\A549\run1.raw", @"C:\data\A549\run2.raw"],
            ["GENE1", 10.0, null],
            ["GENE2", 5.0, 7.0],
            ["GENE1", 100.0, 3.0],
        ]);
        return path;
    }

    [Fact]
    public void TheRowsOfARepeatedGeneAreAddedInTheMatrixAndInTheSummedIntensityAlike()
    {
        ProteomicsData data = XlsxGeneMatrixParser.Parse(MatrixWithARepeatedGene());

        Assert.Equal(110.0, data.ProteinQuantMatrix["GENE1"]["run1.raw"]);
        Assert.Equal(3.0, data.ProteinQuantMatrix["GENE1"]["run2.raw"]);
        // The summed intensity of a run is the sum of its matrix values.
        foreach (string run in data.RawFileNames)
            Assert.Equal(data.ProteinQuantMatrix.Values.Sum(perRun => perRun.GetValueOrDefault(run)), data.TotalIonCurrentPerFile[run]);
        Assert.Equal(115.0, data.TotalIonCurrentPerFile["run1.raw"]);
        Assert.Equal(10.0, data.TotalIonCurrentPerFile["run2.raw"]);
        // GENE1 counts once among each run's detected genes.
        Assert.Equal(2, data.ProteinCountPerFile["run1.raw"]);
        Assert.Equal(2, data.ProteinCountPerFile["run2.raw"]);
        Assert.Equal(["GENE1", "GENE2"], data.ProteinsPerFile["run1.raw"].Order());
    }

    [Fact]
    public void TheTotalUsesTheFinalMatrixValuesAfterCombiningRows()
    {
        string path = Path.Combine(TestData.NewScratchFolder("genematrixdigits"), "matrix.xlsx");
        GeneMatrixAnnotationTests.WriteMatrix(path,
        [
            ["Genes", @"C:\data\A549\run1.raw"],
            ["GENE1", 10000000000000000.0],
            ["GENE2", 1.0],
            ["GENE2", 1.0],
        ]);

        var data = XlsxGeneMatrixParser.Parse(path);
        Assert.Equal(10000000000000002.0, data.TotalIonCurrentPerFile["run1.raw"]);
    }

    [Fact]
    public void AnnotationNumbersDoNotMakeAGeneRepeatInTheSampleMatrix()
    {
        string path = Path.Combine(TestData.NewScratchFolder("genematrixannotations"), "matrix.xlsx");
        GeneMatrixAnnotationTests.WriteMatrix(path,
        [
            ["Genes", "N.Sequences", @"C:\data\A549\run1.raw"],
            ["GENE1", 20.0, null],
            ["GENE1", 30.0, 10.0],
        ]);

        var notes = new GeneMatrixNotes();
        var data = XlsxGeneMatrixParser.Parse(path, notes);
        Assert.Empty(notes.RepeatedGenes);
        Assert.Equal(10.0, data.ProteinQuantMatrix["GENE1"]["run1.raw"]);
    }

    [Fact]
    public void TheImportNamesTheGenesWhoseRowsWereAdded()
    {
        var notes = new GeneMatrixNotes();
        XlsxGeneMatrixParser.Parse(MatrixWithARepeatedGene(), notes);

        Assert.Equal(["GENE1"], notes.RepeatedGenes);
        string message = ImportGeneMatrixDialog.MergedGenesMessage(notes.RepeatedGenes);
        Assert.StartsWith("1 gene(s) have more than one row", message);
        Assert.EndsWith("GENE1.", message);
    }
}
