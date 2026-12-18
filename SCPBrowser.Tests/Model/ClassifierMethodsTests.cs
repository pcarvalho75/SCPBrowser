using SCPBrowser.Services;
using static SCPBrowser.Tests.Model.MarkerEvidenceTests;
using static SCPBrowser.Tests.Model.ProfileClassifierTests;

namespace SCPBrowser.Tests.Model;

/// <summary>
/// The three classification methods by name (Profile, QScore stored as "Quantitative", Standard): reading a stored
/// name, building each method's classifier, which displays apply to each, and the Profile method's result on the
/// shared wire type.
/// </summary>
public class ClassifierMethodsTests
{
    [Theory]
    [InlineData("Profile", "Profile")]
    [InlineData(" profile ", "Profile")]
    [InlineData("Quantitative", "Quantitative")]
    [InlineData("quantitative", "Quantitative")]
    [InlineData("STANDARD", "Standard")]
    [InlineData("Marker", "fallback")]
    [InlineData("", "fallback")]
    [InlineData(null, "fallback")]
    public void AStoredNameReadsAsItsMethodWhateverItsCase(string? stored, string expected) =>
        Assert.Equal(expected, ClassifierMethods.Normalize(stored!, "fallback"));

    [Fact]
    public void EachMethodBuildsItsOwnClassifier()
    {
        var reference = ToyReference();
        Assert.Equal("Profile", ClassifierMethods.Create("Profile", reference).MethodName);
        Assert.IsType<ProfileMethodClassifier>(ClassifierMethods.Create("profile", reference));
        Assert.Equal("Quantitative", ClassifierMethods.Create("Quantitative", reference).MethodName);
        Assert.Equal("Standard", ClassifierMethods.Create("Standard", reference).MethodName);
        Assert.Equal("Standard", ClassifierMethods.Create("something else", reference).MethodName);
    }

    [Fact]
    public void AOneClassReferenceFallsBackToStandardForProfileAsForQScore()
    {
        var single = Reference(("Only", Column(["G1", "G2", "G3"], 1, 2, 3)));
        Assert.Equal("Standard", ClassifierMethods.Create("Profile", single).MethodName);
        Assert.Equal("Standard", ClassifierMethods.Create("Quantitative", single).MethodName);
    }

    [Fact]
    public void OnlyStandardCarriesTheStandardMetricsAndTheThresholdAppliesToEveryMethodButProfile()
    {
        Assert.True(ClassifierMethods.HasStandardMetrics("Standard"));
        Assert.False(ClassifierMethods.HasStandardMetrics("Quantitative"));
        Assert.False(ClassifierMethods.HasStandardMetrics("Profile"));
        Assert.False(ClassifierMethods.HasStandardMetrics("Marker"));
        Assert.True(ClassifierMethods.ConfidenceThresholdApplies("Standard"));
        Assert.True(ClassifierMethods.ConfidenceThresholdApplies("Quantitative"));
        Assert.True(ClassifierMethods.ConfidenceThresholdApplies("Marker"));
        Assert.True(ClassifierMethods.ConfidenceThresholdApplies(null!));
        Assert.False(ClassifierMethods.ConfidenceThresholdApplies("profile"));
        Assert.Equal(["Profile", "Quantitative", "Standard"], ClassifierMethods.All);
        Assert.Equal("Profile correlation", ClassifierMethods.DisplayName("profile"));
        Assert.Equal("QScore classifier", ClassifierMethods.DisplayName("Quantitative"));
    }

    [Fact]
    public void OnlyTheProfileMethodLeavesPriorsOutAndShowsItsMarkersOnTheMargin()
    {
        Assert.False(ClassifierMethods.AppliesPriors("Profile"));
        Assert.True(ClassifierMethods.AppliesPriors("Quantitative"));
        Assert.True(ClassifierMethods.AppliesPriors("Standard"));
        Assert.True(ClassifierMethods.AppliesPriors("Marker"));
        Assert.Equal(" (markers: +0.008 on the margin)", ClassifierMethods.DescribeMarkerAdjustment("Profile", 0.0083));
        Assert.Equal(" (markers: -0.024 on the margin)", ClassifierMethods.DescribeMarkerAdjustment("profile", -0.0241));
        Assert.Equal($" (marker: {0.3:+0.0;-0.0})", ClassifierMethods.DescribeMarkerAdjustment("Quantitative", 0.3));
    }

    [Fact]
    public void AProfileConfidenceIsShownAsADecisionMarginAndTheOthersAsBefore()
    {
        Assert.Equal("decision margin 0.048", ClassifierMethods.DescribeConfidence("Profile", 0.0482));
        Assert.Equal($"{0.912:P1} confidence", ClassifierMethods.DescribeConfidence("Quantitative", 0.912));
        Assert.Equal($"{0.5:P1} confidence", ClassifierMethods.DescribeConfidence("Marker", 0.5));
    }

    [Fact]
    public void TheProfileMethodPutsItsCallFirstWithEveryScoredClassAndItsDecisionMargin()
    {
        var reference = ToyReference();
        var cell = Cell(mk: 5000, lo: 50);
        var profile = new ProfileClassifier(reference);
        var expected = profile.Score(cell);
        var look = MarkerEvidence.Evaluate(profile, expected, cell)!;

        var result = new ProfileMethodClassifier(reference).PredictCellType(cell, null, null, null);

        Assert.Equal("Profile", result.ScorerMethod);
        Assert.Equal("Alpha", result.TopCellType);
        Assert.Equal("Alpha", result.Scores.First().Key);
        Assert.Same(result.Scores["Alpha"], result.TopScore);
        Assert.Equal(expected.Classes.Select(c => c.Class), result.Scores.Keys);
        foreach (var c in expected.Classes)
        {
            Assert.Equal(c.Correlation, result.Scores[c.Class].SpearmanCorrelation);
            Assert.Equal(c.Correlation, result.Scores[c.Class].CompositeScore);
        }
        Assert.Equal(Math.Abs(look.DecisionValue), result.Confidence);
    }

    [Fact]
    public void AKeyMarkerTurnsACloseCallAndTheCallComesFirst()
    {
        var reference = ToyReference();
        var cell = Cell(mk: 5000, lo: 4000);   // Alpha ahead on the profile by a small margin
        var markers = new Dictionary<string, HashSet<string>> { ["Beta"] = new(["LO"]) };

        var loud = new MarkerEvidenceOptions { NormalFraction = 25 / 14.0 };   // 14 genes: as if LO were 25 of them

        var plain = new ProfileMethodClassifier(reference, loud).PredictCellType(cell, null, null, null);
        var marked = new ProfileMethodClassifier(reference, loud).PredictCellType(cell, markers, null, null);

        Assert.Equal("Alpha", plain.TopCellType);
        Assert.Equal("Beta", marked.TopCellType);
        Assert.Equal("Beta", marked.Scores.First().Key);
        Assert.True(marked.Scores["Beta"].KeyMarkerAdjustment > 0);   // Beta's own marker counted in its favour
        Assert.Equal(0.0, marked.Scores["Alpha"].KeyMarkerAdjustment);
        Assert.Equal(["LO"], marked.Scores["Beta"].MarkersFound.Keys);
        Assert.True(marked.Confidence > 0);
    }

    [Fact]
    public void ExcludedClassesAndClassesThatCannotBeScoredAreNotInTheResult()
    {
        var reference = Reference(
            ("Alpha", Column(["G1", "G2", "G3", "G4"], 1, 2, 3, 4)),
            ("Beta", Column(["G1", "G2", "G3", "G4"], 4, 3, 2, 1)),
            ("Few", Column(["G1", "X1"], 1, 2)));
        var cell = Column(["G1", "G2", "G3", "G4"], 10, 20, 30, 40);

        var result = new ProfileMethodClassifier(reference).PredictCellType(cell, null, new HashSet<string>(["alpha"]), null);

        Assert.Equal("Beta", result.TopCellType);
        Assert.Equal(["Beta"], result.Scores.Keys);
        Assert.True(double.IsNaN(result.DecisionMargin));   // only one class could be scored: no margin, not 0
        Assert.True(double.IsNaN(result.Confidence));
    }

    [Fact]
    public void ACellWithNothingToScoreHasNoCall()
    {
        var classifier = new ProfileMethodClassifier(ToyReference());
        Assert.Null(classifier.PredictCellType(new Dictionary<string, double>(), null, null, null).TopCellType);
        Assert.Null(classifier.PredictCellType(Column(["G01", "G02"], 1, 2), null, null, null).TopCellType);
        Assert.Equal("Profile", classifier.PredictCellType(Column(["G01"], 1), null, null, null).ScorerMethod);
    }
}
