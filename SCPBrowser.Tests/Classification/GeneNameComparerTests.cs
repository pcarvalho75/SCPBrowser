using SCPBrowser.Services;

namespace SCPBrowser.Tests.Classification;

/// <summary>
/// Gene names are compared without regard to case everywhere in classification: a reference written "Vim" (mouse
/// style) must meet data written "VIM" (human style, or upper-cased by a search engine) under every method.
/// </summary>
public class GeneNameComparerTests
{
    // Two classes with ten shared genes; class A follows the cell's ranking, class B reverses it.
    private static readonly string[] Genes = ["Vim", "Actb", "Gapdh", "Tubb", "Eno1", "Pkm", "Ldha", "Hspa8", "Ppia", "Cfl1"];

    private static TranscriptomicDatabase Reference(Func<string, string> spell)
    {
        // Ordinal dictionaries on purpose: a reference may come from any producer, and the classifiers must not
        // depend on how its dictionaries were built.
        CellTypeProfile Profile(string name, Func<int, double> level)
        {
            var median = new Dictionary<string, double>(StringComparer.Ordinal);
            var percent = new Dictionary<string, double>(StringComparer.Ordinal);
            for (int i = 0; i < Genes.Length; i++)
            {
                median[spell(Genes[i])] = level(i);
                percent[spell(Genes[i])] = 100.0;
            }
            return new CellTypeProfile { CellType = name, CellCount = 3, MedianExpression = median, MeanExpression = new Dictionary<string, double>(median), PercentExpressing = percent };
        }

        var db = new TranscriptomicDatabase();
        db.CellTypeProfiles["A"] = Profile("A", i => 20.0 - i);
        db.CellTypeProfiles["B"] = Profile("B", i => 10.0 + ((i * 7) % 10));
        foreach (var p in db.CellTypeProfiles.Values)
            db.CellTypeMetadata[p.CellType] = new CellTypeMetadata { CellType = p.CellType, CellCount = 3, GenesExpressed = Genes.Length };
        return db;
    }

    private static Dictionary<string, double> UpperCaseCell()
    {
        var cell = new Dictionary<string, double>(StringComparer.Ordinal);
        for (int i = 0; i < Genes.Length; i++) cell[Genes[i].ToUpperInvariant()] = 1_000_000.0 / (i + 1);
        return cell;
    }

    private static double SpearmanOf(IClassifier classifier, string cls) =>
        classifier.PredictCellType(UpperCaseCell(), null!, null!, null!).Scores[cls].SpearmanCorrelation;

    [Fact]
    public void ReferenceVimAgainstDataVimGivesTheSameCorrelationUnderBothMethods()
    {
        var mixedCase = Reference(g => g);                       // "Vim", "Actb", ...
        var sameCase = Reference(g => g.ToUpperInvariant());     // "VIM", "ACTB", ...

        foreach (string cls in new[] { "A", "B" })
        {
            double expected = SpearmanOf(new StandardClassifier(sameCase), cls);
            Assert.NotEqual(0.0, expected);
            Assert.Equal(expected, SpearmanOf(new StandardClassifier(mixedCase), cls), 12);
            Assert.Equal(expected, SpearmanOf(new QuantitativeClassifier(mixedCase), cls), 12);
            Assert.Equal(expected, SpearmanOf(new QuantitativeClassifier(sameCase), cls), 12);
        }
    }

    [Fact]
    public void KeyMarkerTypedInAnotherCaseIsFoundByBothMethods()
    {
        var db = Reference(g => g);
        var markers = new Dictionary<string, HashSet<string>> { ["B"] = new HashSet<string> { "vim" } };
        foreach (IClassifier classifier in new IClassifier[] { new StandardClassifier(db), new QuantitativeClassifier(db) })
        {
            var score = classifier.PredictCellType(UpperCaseCell(), markers, null!, null!).Scores["B"];
            Assert.Empty(score.MarkersMissing);
            Assert.Single(score.MarkersFound);
            Assert.Equal(0.3, score.KeyMarkerAdjustment, 12);    // VIM is the most abundant protein of the cell
        }
    }

    [Fact]
    public void CellAbundancesMergeGeneNamesThatDifferOnlyInCase()
    {
        var data = new ProteomicsData();
        data.ProteinQuantMatrix["P1"] = new Dictionary<string, double> { ["run1"] = 5.0 };
        data.ProteinQuantMatrix["P2"] = new Dictionary<string, double> { ["run1"] = 7.0 };
        data.ProteinToGeneMap["P1"] = "VIM";
        data.ProteinToGeneMap["P2"] = "Vim";

        var abundances = CellTypeClassificationManager.ExtractProteinAbundances(data, "run1");

        Assert.Single(abundances);
        Assert.Equal(7.0, abundances["vim"]);                   // the larger value, as for two groups of one gene
        Assert.Same(abundances, GeneNameUtility.ToCellAbundances(abundances)); // already keyed: no copy
    }

    [Fact]
    public void ReferenceBuiltFromRunsCountsBothSpellingsAsOneGene()
    {
        var data = new ProteomicsData();
        data.ProteinQuantMatrix["P1"] = new Dictionary<string, double> { ["run1"] = 1023.0 };
        data.ProteinQuantMatrix["P2"] = new Dictionary<string, double> { ["run2"] = 1023.0 };
        data.ProteinToGeneMap["P1"] = "VIM";
        data.ProteinToGeneMap["P2"] = "Vim";
        var labels = new Dictionary<string, string> { ["run1"] = "A", ["run2"] = "A" };

        var profile = new ReferenceDataService().BuildProteomicReference(data, labels).CellTypeProfiles.Single();

        Assert.Single(profile.MedianExpression);
        Assert.Equal(100.0, profile.PercentExpressing["vim"]);  // detected in both runs, not in half of them
        Assert.Equal(10.0, profile.MedianExpression["Vim"], 12);
    }
}
