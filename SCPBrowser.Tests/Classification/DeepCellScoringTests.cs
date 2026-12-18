using SCPBrowser.Services;
using static SCPBrowser.Services.ClassifierEvaluationService;

namespace SCPBrowser.Tests.Classification;

/// <summary>
/// The evaluation scores a cell that detects more genes than its reference holds, as the app does: the Standard
/// scorer's hypergeometric test counts only the detected genes the reference holds, so nothing has to be skipped.
/// </summary>
public sealed class DeepCellScoringTests
{
    private const int Genes = 150, ExtraGenes = 300;

    /// <summary>Three classes of 6 cells; the first cell also detects <see cref="ExtraGenes"/> genes no other cell has.</summary>
    private static (ProteomicsData Data, string Deep) Data()
    {
        var data = TestProjects.ClassData(classes: 3, cellsPerClass: 6, genes: Genes, seed: 23);
        string deep = data.RawFileNames[0];
        for (int g = Genes; g < Genes + ExtraGenes; g++)
        {
            string protein = $"P{g:D4}";
            data.ProteinToGeneMap[protein] = TestProjects.Gene(g);
            data.ProteinQuantMatrix[protein] = new Dictionary<string, double> { [deep] = 500.0 + g };
        }
        return (data, deep);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ACellWithMoreGenesThanItsReferenceIsScoredInLeaveOneOut(bool quantitative)
    {
        var (data, deep) = Data();
        var report = Run(data, new Options
        {
            Folds = 2, Repeats = 1, RunLoocv = true, LearningCurveSizes = [], RunSubsetStability = false,
            UseQuantitativeScorer = quantitative,
        });

        // Its reference (the other 17 cells) holds the first 150 genes; the cell detects about 435.
        Assert.Contains(deep, report.LoocvPerCell.Select(p => p.RunName));
        Assert.Equal(data.RawFileNames.Count, report.LoocvPerCell.Count);
    }
}
