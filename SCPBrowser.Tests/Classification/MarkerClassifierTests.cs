using SCPBrowser.Models;
using SCPBrowser.Services;

namespace SCPBrowser.Tests.Classification;

/// <summary>
/// The marker-only classifier ranks classes by how complete their panel is in the cell (a normalised score), judges
/// "high expression" on intensities relative to the cell's own level, and calls a cell ambiguous when the runner-up is
/// close.
/// </summary>
public class MarkerClassifierTests
{
    private static MarkerClass Panel(string name, string prefix, int size) =>
        new() { Name = name, Genes = Enumerable.Range(0, size).Select(i => $"{prefix}{i}").ToList() };

    private static Dictionary<string, HashSet<string>> Cell(params IEnumerable<string>[] genes) =>
        new() { ["cell"] = new HashSet<string>(genes.SelectMany(g => g), StringComparer.OrdinalIgnoreCase) };

    private static IEnumerable<string> First(string prefix, int count) => Enumerable.Range(0, count).Select(i => $"{prefix}{i}");

    [Fact]
    public void TheCompletePanelWinsOverHalfOfALongerOne()
    {
        // 10 of 20 markers of X against 4 of 4 of Y, all markers unique to their class.
        var classes = new List<MarkerClass> { Panel("X", "x", 20), Panel("Y", "y", 4) };

        var result = MarkerClassificationService.Classify(Cell(First("x", 10), First("y", 4)), classes, minMarkers: 2);

        Assert.Equal("Y", result["cell"].ClassName);
        Assert.Equal(1.0, result["cell"].Confidence, 12);
    }

    [Fact]
    public void AClassWithAllItsMarkersBeatsAClassWithFewer()
    {
        var classes = new List<MarkerClass> { Panel("X", "x", 4), Panel("Y", "y", 4) };

        var result = MarkerClassificationService.Classify(Cell(First("x", 4), First("y", 3)), classes, minMarkers: 2);

        Assert.Equal("X", result["cell"].ClassName);
    }

    [Fact]
    public void TwoCompletePanelsMakeTheCellAmbiguous()
    {
        var classes = new List<MarkerClass> { Panel("X", "x", 4), Panel("Y", "y", 4) };

        var result = MarkerClassificationService.Classify(Cell(First("x", 4), First("y", 4)), classes, minMarkers: 2);

        Assert.Equal(MarkerClassificationService.Ambiguous, result["cell"].ClassName);
        Assert.Equal(1.0, result["cell"].Confidence, 12);
        Assert.Equal(1.0, result["cell"].RunnerUpConfidence, 12);
    }

    [Fact]
    public void ARunnerUpWithinTheMarginMakesTheCellAmbiguous()
    {
        // X: 10 of 10 (1.0). Y: 19 of 20, normalised (19/20) x (19/20) = 0.9025, within 0.10 of the best.
        var classes = new List<MarkerClass> { Panel("X", "x", 10), Panel("Y", "y", 20) };

        var result = MarkerClassificationService.Classify(Cell(First("x", 10), First("y", 19)), classes, minMarkers: 2);

        Assert.Equal(MarkerClassificationService.Ambiguous, result["cell"].ClassName);
        Assert.Equal(0.9025, result["cell"].RunnerUpConfidence, 12);
    }

    [Fact]
    public void TooFewMarkersLeaveTheCellUnassigned()
    {
        var classes = new List<MarkerClass> { Panel("X", "x", 4) };

        var result = MarkerClassificationService.Classify(Cell(First("x", 1)), classes, minMarkers: 2);

        Assert.Equal(MarkerClassificationService.Unassigned, result["cell"].ClassName);
    }

    [Fact]
    public void HighExpressionIsJudgedRelativeToTheCellsOwnLevel()
    {
        // Twenty background genes set each cell's level; cell A is ten times deeper than the others. Marker M is
        // detected everywhere (so the top-fraction cut applies) and is low for cell A's own level, high in B and C.
        var levels = new Dictionary<string, Dictionary<string, double>>();
        void AddCell(string cell, double depth, double marker)
        {
            var genes = Enumerable.Range(0, 20).ToDictionary(i => $"bg{i}", i => depth * (90 + i));
            genes["M"] = marker;
            levels[cell] = genes;
        }
        AddCell("A", 10, 300);   // 0.3 of its median
        AddCell("B", 1, 200);    // 2.0 of its median
        AddCell("C", 1, 150);    // 1.5
        AddCell("D", 1, 50);     // 0.5

        var high = MarkerClassificationService.HighExpressionGenes(levels, topFraction: 0.5, gatePrevalence: 0.5);

        Assert.DoesNotContain("M", high["A"]);  // raw intensity 300 is the highest, but low for this cell
        Assert.Contains("M", high["B"]);
        Assert.Contains("M", high["C"]);
    }
}
