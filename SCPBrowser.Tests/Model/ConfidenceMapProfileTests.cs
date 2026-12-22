using SCPBrowser.Services;
using SCPBrowser.Tests.Classification;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Model;

/// <summary>
/// The Classification Confidence Map for the Profile method: scores are correlations (negative ones included), a class
/// a cell could not be scored against is drawn apart rather than as a zero, and the margin is the method's decision
/// margin on its own scale, never a percentage.
/// </summary>
public class ConfidenceMapProfileTests
{
    private static readonly string[] G = Enumerable.Range(1, 10).Select(i => $"G{i:00}").ToArray();
    private static readonly string[] X = Enumerable.Range(1, 5).Select(i => $"X{i}").ToArray();

    /// <summary>
    /// Three classes of four cells: A rises along G01 to G10, B falls along them (so an A cell correlates negatively
    /// with B), and C detects only X1 to X5, which no A or B cell detects (so no A or B cell can be scored against C).
    /// Gene names are their own protein groups.
    /// </summary>
    private static ProteomicsData Data()
    {
        var data = new ProteomicsData();
        void Cell(string run, string cls, IEnumerable<(string gene, double value)> values)
        {
            data.RawFileNames.Add(run);
            data.BiologicalConditionPerFile[run] = cls;
            foreach (var (gene, value) in values)
            {
                if (!data.ProteinQuantMatrix.TryGetValue(gene, out var perRun))
                    data.ProteinQuantMatrix[gene] = perRun = new Dictionary<string, double>();
                data.ProteinToGeneMap[gene] = gene;
                perRun[run] = value;
            }
        }
        for (int c = 0; c < 4; c++)
        {
            Cell($"A{c}", "A", G.Select((g, i) => (g, 100.0 * (i + 1) + c)));
            Cell($"B{c}", "B", G.Select((g, i) => (g, 100.0 * (10 - i) + c)));
            Cell($"C{c}", "C", X.Select((x, i) => (x, 100.0 * (i + 1) + c)));
        }
        data.TotalRawFiles = data.RawFileNames.Count;
        return data;
    }

    [Fact]
    public void AnUnscoredClassIsNotAZeroAndTheMarginIsTheDecisionMargin()
    {
        var result = ConfidenceMapBuilder.Compute(Data(), "Profile");

        Assert.Equal("Profile", result.Method);
        Assert.False(result.ScoresAreProbabilities);
        int a = result.Classes.IndexOf("A"), b = result.Classes.IndexOf("B"), c = result.Classes.IndexOf("C");
        foreach (var row in result.Rows.Where(r => r.TrueLabel == "A"))
        {
            Assert.Equal("A", row.Predicted);
            Assert.True(row.Scores[a] > 0.9);
            Assert.True(row.Scores[b] < -0.9);           // a negative correlation is kept as it is
            Assert.True(double.IsNaN(row.Scores[c]));    // not scored, never 0
            // The decision margin is the gap to the runner-up, B, not to an unscored class read as zero.
            Assert.Equal(row.Scores[a] - row.Scores[b], row.Margin, 12);
        }
        Assert.True(result.ScoreLow < -0.9);
        Assert.True(result.ScoreHigh > 0.9);
        Assert.True(result.MarginHigh >= result.Rows.Max(r => r.Margin));

        string html = ConfidenceMapBuilder.BuildHtml(result, "test");
        Assert.Contains("url(#notScored)", html);
        Assert.Contains("not scored", html);
        Assert.Contains("Spearman correlation", html);
        Assert.Contains("decision margin", html);
        Assert.DoesNotContain("25%", html);              // the margin axis is not a percentage
        Assert.Contains("url(#notScored)", ConfidenceMapBuilder.HeatmapStandaloneSvg(result));
    }

    [Fact]
    public void AProbabilityMethodKeepsItsScaleAndAxis()
    {
        var result = ConfidenceMapBuilder.Compute(Data(), "Quantitative");

        Assert.True(result.ScoresAreProbabilities);
        Assert.Equal(0.0, result.ScoreLow);
        Assert.Equal(1.0, result.ScoreHigh);
        Assert.Equal(1.0, result.MarginHigh);
        Assert.Contains("25%", ConfidenceMapBuilder.BuildHtml(result, "test"));
    }

    /// <summary>The marks are the benchmark's own held-out calls, and the note says how they were made.</summary>
    [Theory]
    [InlineData("Profile")]
    [InlineData("Quantitative")]
    [InlineData("Standard")]
    public void TheHeldOutMarksAreTheBenchmarksCalls(string method)
    {
        var data = TestProjects.ClassData(classes: 3, cellsPerClass: 8, genes: 60, seed: 7);
        var benchmark = ClassifierEvaluationService.Run(data, new ClassifierEvaluationService.Options
        {
            Repeats = 1, LearningCurveSizes = [], RunSubsetStability = false,
            UseProfileMethod = method == "Profile", UseQuantitativeScorer = method == "Quantitative",
        });

        var result = ConfidenceMapBuilder.Compute(data, method);

        Assert.Null(result.HeldOutError);
        Assert.Equal(benchmark.LoocvPerCell.ToDictionary(p => p.RunName, p => (string?)p.PredictedLabel), result.Rows.ToDictionary(r => r.Run, r => r.HeldOutPredicted));
        string html = ConfidenceMapBuilder.BuildHtml(result);
        Assert.Contains("The held-out calls are those of Evaluate Classifier (leave-one-out)", html);
        Assert.DoesNotContain("calibrated cross-validated", html);
        Assert.DoesNotContain("carry no mark", html);
        Assert.DoesNotMatch("[–—]", html);
    }

    /// <summary>A cell the held-out pass says nothing about is counted in the note, not drawn as a correct one.</summary>
    [Fact]
    public void TheOnlyCellOfItsConditionCarriesNoMarkAndTheNoteCountsIt()
    {
        var data = Data();
        foreach (string run in new[] { "C1", "C2", "C3" }) data.BiologicalConditionPerFile.Remove(run);

        var result = ConfidenceMapBuilder.Compute(data, "Standard");

        var alone = Assert.Single(result.Rows, r => !r.HeldOutEvaluated);
        Assert.Equal("C0", alone.Run);
        const string Note = "1 of 9 cells have no held-out call";
        Assert.Contains(Note, ConfidenceMapBuilder.BuildHtml(result));
        Assert.Contains(Note, Texts(ConfidenceMapBuilder.HeatmapStandaloneSvg(result)));
    }

    /// <summary>A held-out pass that fails leaves the figure standing, with the reason and without a word about ticks.</summary>
    [Fact]
    public void AFailedHeldOutPassGivesItsReason()
    {
        var result = ConfidenceMapBuilder.Compute(Data(), "Quantitative");
        foreach (var row in result.Rows) row.HeldOutEvaluated = false;
        result.HeldOutError = "Need at least two cell-type profiles.";

        string svg = ConfidenceMapBuilder.HeatmapStandaloneSvg(result);
        foreach (string text in new[] { ConfidenceMapBuilder.BuildHtml(result), Texts(svg) })
        {
            Assert.Contains("Held-out validation could not be computed for this dataset", text);
            Assert.Contains("The reason given: Need at least two cell-type profiles.", text);
        }
        Assert.DoesNotContain("Red ticks", svg);
        Assert.DoesNotContain("misclassified", svg);
    }

    /// <summary>The vector file leaves the page behind, so its title and caption must lie inside the picture.</summary>
    [Theory]
    [InlineData("Profile")]
    [InlineData("Quantitative")]
    [InlineData("Standard")]
    public void EveryLineOfTheVectorFileFitsItsWidth(string method)
    {
        string svg = ConfidenceMapBuilder.HeatmapStandaloneSvg(ConfidenceMapBuilder.Compute(Data(), method));
        var root = System.Xml.Linq.XDocument.Parse(svg).Root!;
        double width = double.Parse(root.Attribute("width")!.Value), height = double.Parse(root.Attribute("height")!.Value);
        var own = root.Elements().Where(e => e.Name.LocalName == "text").ToList();   // the title, caption and legend
        Assert.Contains("NOT held-out accuracy", string.Join(" ", own.Select(e => e.Value)));
        foreach (string font in new[] { "Segoe UI", "Arial" })
            foreach (var line in own)
            {
                double size = double.Parse(line.Attribute("font-size")!.Value);
                var weight = line.Attribute("font-weight")!.Value == "700" ? System.Windows.FontWeights.Bold : System.Windows.FontWeights.Normal;
                double drawn = Sta.Run(() => new System.Windows.Media.FormattedText(line.Value, System.Globalization.CultureInfo.InvariantCulture,
                    System.Windows.FlowDirection.LeftToRight, new System.Windows.Media.Typeface(new System.Windows.Media.FontFamily(font),
                    System.Windows.FontStyles.Normal, weight, System.Windows.FontStretches.Normal), size, System.Windows.Media.Brushes.Black, 1.0).Width);
                Assert.InRange(double.Parse(line.Attribute("x")!.Value) + drawn, 0, width);
                Assert.InRange(double.Parse(line.Attribute("y")!.Value), 1, height - 2);
            }
    }

    /// <summary>The words of an SVG, its lines joined.</summary>
    private static string Texts(string svg) => string.Join(" ", System.Xml.Linq.XDocument.Parse(svg).Descendants().Where(e => e.Name.LocalName == "text").Select(e => e.Value));
}
