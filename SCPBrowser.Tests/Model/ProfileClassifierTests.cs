using SCPBrowser.Services;

namespace SCPBrowser.Tests.Model;

/// <summary>
/// The profile classifier on small hand-made references: the value of each class, the order of the result, the tie
/// rule, classes that cannot be scored, exclusions, gene-name case and the scale of the reference.
/// </summary>
public class ProfileClassifierTests
{
    private static readonly string[] Genes = ["G1", "G2", "G3", "G4", "G5", "G6"];

    /// <summary>A reference whose classes are added in the order given, each profile gene to median.</summary>
    internal static TranscriptomicDatabase Reference(params (string cls, Dictionary<string, double> medians)[] classes)
    {
        var db = new TranscriptomicDatabase();
        foreach (var (cls, medians) in classes)
            db.CellTypeProfiles[cls] = new CellTypeProfile { CellType = cls, MedianExpression = medians };
        return db;
    }

    internal static Dictionary<string, double> Column(string[] genes, params double[] values) =>
        genes.Zip(values).ToDictionary(p => p.First, p => p.Second);

    private static readonly Dictionary<string, double> Cell = Column(Genes, 10, 20, 30, 40, 50, 60);

    [Fact]
    public void EveryClassGetsItsSpearmanCorrelationBestFirst()
    {
        var classifier = new ProfileClassifier(Reference(
            ("Reversed", Column(Genes, 6, 5, 4, 3, 2, 1)),
            ("Same", Column(Genes, 1, 2, 3, 4, 5, 6)),
            ("Swapped", Column(Genes, 2, 1, 3, 4, 5, 6))));

        var result = classifier.Score(Cell);

        Assert.Equal(["Same", "Swapped", "Reversed"], result.Classes.Select(c => c.Class));
        Assert.Equal(1.0, result.CorrelationOf("Same"), 12);
        Assert.Equal(-1.0, result.CorrelationOf("Reversed"), 12);
        // One adjacent swap among six ranks: 1 - 6 * 2 / (6 * 35).
        Assert.Equal(1 - 12.0 / 210, result.CorrelationOf("Swapped"), 12);
        Assert.Equal("Same", result.TopClass);
        Assert.Equal(1.0, result.TopCorrelation, 12);
        Assert.All(result.Classes, c => Assert.Equal(6, c.SharedGenes));
        Assert.Equal(6, result.DetectedGenes);
    }

    [Fact]
    public void EqualCorrelationsGoToTheFirstClassNameWhateverTheOrderOfTheReference()
    {
        var profile = Column(Genes, 1, 2, 3, 4, 5, 6);
        var forward = new ProfileClassifier(Reference(("Alpha", profile), ("Beta", new(profile)), ("Gamma", Column(Genes, 6, 5, 4, 3, 2, 1))));
        var backward = new ProfileClassifier(Reference(("Gamma", Column(Genes, 6, 5, 4, 3, 2, 1)), ("Beta", new(profile)), ("Alpha", profile)));

        foreach (var classifier in new[] { forward, backward })
        {
            var result = classifier.Score(Cell);
            Assert.Equal("Alpha", result.TopClass);
            Assert.Equal(["Alpha", "Beta", "Gamma"], result.Classes.Select(c => c.Class));
            Assert.Equal(result.CorrelationOf("Alpha"), result.CorrelationOf("Beta"));
        }
        Assert.Equal(["Alpha", "Beta", "Gamma"], backward.Classes);
    }

    [Fact]
    public void AClassSharingFewerThanThreeGenesIsNotScoredAndNeverWins()
    {
        var classifier = new ProfileClassifier(Reference(
            ("Few", Column(["G1", "G2", "X1", "X2"], 1, 2, 3, 4)),
            ("Opposed", Column(Genes, 6, 5, 4, 3, 2, 1))));

        var result = classifier.Score(Cell);

        Assert.Equal("Opposed", result.TopClass);
        Assert.Equal(-1.0, result.TopCorrelation, 12);
        var few = result.Classes[1];
        Assert.Equal("Few", few.Class);
        Assert.False(few.IsScored);
        Assert.True(double.IsNaN(few.Correlation));
        Assert.Equal(2, few.SharedGenes);
    }

    [Fact]
    public void ACellNoClassCanScoreHasNoCall()
    {
        var classifier = new ProfileClassifier(Reference(("A", Column(Genes, 1, 2, 3, 4, 5, 6)), ("B", Column(Genes, 6, 5, 4, 3, 2, 1))));

        var twoGenes = classifier.Score(Column(["G1", "G2"], 5, 7));
        var noSpread = classifier.Score(Column(Genes, 9, 9, 9, 9, 9, 9));
        var empty = classifier.Score(new Dictionary<string, double>());

        foreach (var result in new[] { twoGenes, noSpread, empty })
        {
            Assert.Null(result.TopClass);
            Assert.True(double.IsNaN(result.TopCorrelation));
            Assert.All(result.Classes, c => Assert.False(c.IsScored));
            Assert.Equal(["A", "B"], result.Classes.Select(c => c.Class));
        }
        Assert.Equal(6, noSpread.Classes[0].SharedGenes);
    }

    [Fact]
    public void ProfileGenesAtZeroOrBelowAreNotShared()
    {
        var classifier = new ProfileClassifier(Reference(
            ("A", Column(Genes, 1, 2, 3, 0, -1, double.NaN)),
            ("B", Column(Genes, 6, 5, 4, 3, 2, 1))));

        var result = classifier.Score(Cell);

        Assert.Equal(3, result.Classes.Single(c => c.Class == "A").SharedGenes);
        Assert.Equal(1.0, result.CorrelationOf("A"), 12);
    }

    [Fact]
    public void ExcludedClassesAreNotCandidates()
    {
        var classifier = new ProfileClassifier(Reference(
            ("Same", Column(Genes, 1, 2, 3, 4, 5, 6)),
            ("Swapped", Column(Genes, 2, 1, 3, 4, 5, 6)),
            ("Reversed", Column(Genes, 6, 5, 4, 3, 2, 1))));

        var result = classifier.Score(Cell, ["SAME"]);

        Assert.Equal("Swapped", result.TopClass);
        Assert.Equal(["Swapped", "Reversed"], result.Classes.Select(c => c.Class));
        Assert.True(double.IsNaN(result.CorrelationOf("Same")));
    }

    [Fact]
    public void GeneNamesMatchWhateverTheirCase()
    {
        string[] mouse = ["Vim", "Actb", "Gapdh", "Tubb", "Krt8", "Krt18"];
        var classifier = new ProfileClassifier(Reference(
            ("Up", Column(mouse, 1, 2, 3, 4, 5, 6)),
            ("Down", Column(mouse, 6, 5, 4, 3, 2, 1))));
        var cell = Column(mouse.Select(g => g.ToUpperInvariant()).ToArray(), 10, 20, 30, 40, 50, 60);

        var result = classifier.Score(cell);

        Assert.Equal("Up", result.TopClass);
        Assert.Equal(6, result.Classes[0].SharedGenes);
        Assert.Equal(1.0, result.TopCorrelation, 12);
    }

    [Fact]
    public void ALinearReferenceAndItsLog2GiveTheSameValues()
    {
        double[] up = [100, 3000, 250, 70000, 12, 900], down = [5, 4000, 80, 20, 60000, 7];
        var linear = new ProfileClassifier(Reference(("Up", Column(Genes, up)), ("Down", Column(Genes, down))));
        var log2 = new ProfileClassifier(Reference(
            ("Up", Column(Genes, up.Select(v => Math.Log2(v + 1)).ToArray())),
            ("Down", Column(Genes, down.Select(v => Math.Log2(v + 1)).ToArray()))));
        var cell = Column(Genes, 4, 90, 2, 300, 1, 40);

        var a = linear.Score(cell);
        var b = log2.Score(cell);

        Assert.Equal(a.TopClass, b.TopClass);
        foreach (string cls in new[] { "Up", "Down" })
            Assert.Equal(a.CorrelationOf(cls), b.CorrelationOf(cls));
    }

    [Fact]
    public void AReferenceNeedsTwoClasses()
    {
        Assert.Throws<ArgumentException>(() => new ProfileClassifier(Reference(("Only", Column(Genes, 1, 2, 3, 4, 5, 6)))));
        Assert.Throws<ArgumentException>(() => new ProfileClassifier(null!));
    }
}
