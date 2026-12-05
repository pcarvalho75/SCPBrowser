using SCPBrowser.Services;
using SCPBrowser.Tests.Classification;
using SCPBrowser.Tests.Infrastructure;
using static SCPBrowser.Tests.Model.ProfileClassifierTests;

namespace SCPBrowser.Tests.Model;

/// <summary>
/// The second look at the two leading classes on small hand-made references: the per-gene shares add up to the profile
/// margin; each declared marker's outcome and the sign and size of its contribution (present and high, present and
/// low, not detected, wrong direction, not in the reference, not for the leading classes, off); the separating genes;
/// the ledger adding up; and the cap that keeps a clear call from being reversed.
/// </summary>
public class MarkerEvidenceTests
{
    // Markers alone, a Normal one counted once more (1/14 of the 14 genes of these toy cells) and a Strong one twice, and
    // a cap far out of reach: one gene's share of a margin is large with 14 genes. The cap has its own test.
    private static readonly MarkerEvidenceOptions MarkersOnly = new() { SeparatingGenes = 0, NormalFraction = 1 / 14.0, StrongFraction = 2 / 14.0, CapFraction = 100 };

    // Markers counted as 25 (Normal) or 50 (Strong) genes of 14, so that the cap is reached.
    private static readonly MarkerEvidenceOptions Loud = new() { SeparatingGenes = 0, NormalFraction = 25 / 14.0, StrongFraction = 50 / 14.0 };

    // Twelve shared genes, ranked alike in Alpha and Beta, so only MK and LO carry any margin: MK is high in Alpha and
    // low in Beta, LO is low in Alpha and high in Beta. Gamma is the reverse of Alpha and never leads.
    private static readonly string[] Shared = Enumerable.Range(1, 12).Select(i => $"G{i:00}").ToArray();

    private static Dictionary<string, double> Profile(double mk, double lo, bool reversed = false)
    {
        var p = Column(Shared, Enumerable.Range(1, 12).Select(i => (double)(reversed ? 13 - i : i)).ToArray());
        p["MK"] = mk;
        p["LO"] = lo;
        return p;
    }

    internal static TranscriptomicDatabase ToyReference() => Reference(
        ("Alpha", Profile(mk: 20, lo: 0.5)),
        ("Beta", Profile(mk: 0.5, lo: 20)),
        ("Gamma", Profile(mk: 1, lo: 1, reversed: true)));

    private static ProfileClassifier Classifier() => new(ToyReference());

    /// <summary>A cell that follows the shared genes (100 to 1,200), with MK and LO at the given abundances (0 = not detected).</summary>
    internal static Dictionary<string, double> Cell(double mk, double lo)
    {
        var cell = Column(Shared, Enumerable.Range(1, 12).Select(i => 100.0 * i).ToArray());
        if (mk > 0) cell["MK"] = mk;
        if (lo > 0) cell["LO"] = lo;
        return cell;
    }

    private static SecondLook Look(Dictionary<string, double> cell, MarkerEvidenceOptions? options = null, params MarkerDeclaration[] markers)
    {
        var classifier = Classifier();
        return MarkerEvidence.Evaluate(classifier, classifier.Score(cell), cell, markers, options ?? MarkersOnly)!;
    }

    // With 14 genes and no ties, a Spearman correlation divides by sqrt(Sxx Syy) = 14 (14^2 - 1) / 12 = 227.5.
    private const double D = 227.5;

    [Theory]
    [InlineData(5000, 50)]
    [InlineData(60, 50)]
    [InlineData(5000, 4000)]
    [InlineData(0, 50)]
    [InlineData(0, 0)]
    public void TheSharesAddUpToTheProfileMargin(double mk, double lo)
    {
        var classifier = Classifier();
        var cell = Cell(mk, lo);
        var result = classifier.Score(cell);
        var shares = MarkerEvidence.MarginShares(cell, classifier.ProfileOf(result.Classes[0].Class), classifier.ProfileOf(result.Classes[1].Class));

        Assert.Equal(result.Classes[0].Correlation - result.Classes[1].Correlation, shares.Values.Sum(), 12);
        // When the cell detects both MK and LO, or neither, both correlations run over the same genes and the shared
        // genes are ranked alike in both profiles, so they have no share.
        if ((mk > 0) == (lo > 0))
            Assert.All(Shared, g => Assert.Equal(0.0, shares[g], 12));
    }

    [DataFact]
    public void OnGroundTruth2TheSharesAddUpToTheProfileMarginForEveryCell()
    {
        var data = GroundTruth2.Data;
        var labels = data.BiologicalConditionPerFile.Where(kv => GroundTruth2.Classes.Contains(kv.Value)).ToList();
        var train = labels.Where((kv, i) => i % 5 != 0).ToDictionary(kv => kv.Key, kv => kv.Value);
        var classifier = new ProfileClassifier(TranscriptomicDatabase.FromParsed(new ReferenceDataService().BuildProteomicReference(data, train)));

        foreach (var (run, _) in labels.Where((kv, i) => i % 5 == 0))
        {
            var cell = CellTypeClassificationManager.ExtractProteinAbundances(data, run);
            var result = classifier.Score(cell);
            for (int k = 1; k < result.Classes.Count; k++)
            {
                var shares = MarkerEvidence.MarginShares(cell, classifier.ProfileOf(result.Classes[0].Class), classifier.ProfileOf(result.Classes[k].Class));
                Assert.Equal(result.Classes[0].Correlation - result.Classes[k].Correlation, shares.Values.Sum(), 12);
            }
        }
    }

    [Fact]
    public void AMarkerPresentAndHighCountsItsShareForItsClass()
    {
        var look = Look(Cell(mk: 5000, lo: 50), null, new MarkerDeclaration("MK", "Alpha"));

        Assert.Equal("Alpha", look.Leader);
        Assert.Equal("Beta", look.RunnerUp);
        var term = Assert.Single(look.Markers);
        Assert.Equal(MarkerOutcome.Counted, term.Outcome);
        // MK is the cell's highest gene, Alpha's highest and Beta's lowest: (14 - 7.5)(14 - 7.5) - (14 - 7.5)(1 - 7.5).
        Assert.Equal(84.5 / D, term.MarginShare, 12);
        Assert.Equal(term.MarginShare, term.Contribution, 12);
        Assert.Equal(13.5 / 14, term.CellPercentile, 12);
        Assert.Equal(13.5 / 14, term.DeclaredClassPercentile, 12);
        Assert.Equal(0.5 / 14, term.OtherClassPercentile, 12);
        Assert.Equal(1.0, look.Scale);
        Assert.Equal("Alpha", look.Call);
    }

    [Fact]
    public void AMarkerPresentButLowCountsAgainstItsClass()
    {
        // MK detected, second lowest in the cell.
        var look = Look(Cell(mk: 60, lo: 50), null, new MarkerDeclaration("MK", "Alpha"));

        Assert.Equal("Alpha", look.Leader);
        var term = Assert.Single(look.Markers);
        Assert.Equal(MarkerOutcome.Counted, term.Outcome);
        Assert.Equal(-71.5 / D, term.Contribution, 12);
        Assert.Equal(1.5 / 14, term.CellPercentile, 12);
    }

    [Fact]
    public void AMarkerTheCellDoesNotDetectAddsNothing()
    {
        var look = Look(Cell(mk: 0, lo: 50), null, new MarkerDeclaration("MK", "Alpha"));

        var term = Assert.Single(look.Markers);
        Assert.Equal(MarkerOutcome.NotDetected, term.Outcome);
        Assert.Equal(0.0, term.Contribution);
        Assert.Equal(0.0, term.MarginShare);
        Assert.True(double.IsNaN(term.CellPercentile));
        Assert.Equal(look.ProfileMargin, look.DecisionValue);
    }

    [Fact]
    public void AMarkerDeclaredForTheRunnerUpCountsTowardTheRunnerUp()
    {
        // LO is high in Beta; the cell holds it high, but MK, higher still, keeps Alpha ahead on the profile.
        var look = Look(Cell(mk: 5000, lo: 4000), null, new MarkerDeclaration("LO", "Beta"));

        Assert.Equal("Alpha", look.Leader);
        var term = Assert.Single(look.Markers);
        Assert.Equal(MarkerOutcome.Counted, term.Outcome);
        Assert.Equal(-71.5 / D, term.Contribution, 12);
    }

    [Fact]
    public void AMarkerWhoseDirectionTheReferenceContradictsDoesNotCount()
    {
        var look = Look(Cell(mk: 5000, lo: 50), null,
            new MarkerDeclaration("MK", "Alpha", MarkerDirection.Low),     // the reference has MK high in Alpha
            new MarkerDeclaration("MK", "Beta"),                           // and low in Beta
            new MarkerDeclaration("LO", "Alpha", MarkerDirection.Low));    // agrees: LO is low in Alpha

        Assert.Equal(MarkerOutcome.ReferenceDisagrees, look.Markers[0].Outcome);
        Assert.Equal(0.0, look.Markers[0].Contribution);
        Assert.Equal(MarkerOutcome.ReferenceDisagrees, look.Markers[1].Outcome);
        Assert.Equal(0.0, look.Markers[1].Contribution);
        Assert.Equal(MarkerOutcome.Counted, look.Markers[2].Outcome);
        Assert.Equal(84.5 / D, look.Markers[2].Contribution, 12);   // LO is the cell's lowest gene, as expected of Alpha
    }

    [Fact]
    public void AMarkerNoLeadingProfileHoldsIsNotInTheReference()
    {
        var look = Look(Cell(mk: 5000, lo: 50), null, new MarkerDeclaration("NOPE", "Alpha"), new MarkerDeclaration("nope", "Gamma"));

        Assert.Equal(MarkerOutcome.NotInReference, look.Markers[0].Outcome);
        Assert.Equal(0.0, look.Markers[0].Contribution);
        Assert.True(double.IsNaN(look.Markers[0].DeclaredClassPercentile));
        Assert.Equal(MarkerOutcome.NotForTheLeadingClasses, look.Markers[1].Outcome);
        Assert.Equal(0.0, look.MarkerContribution);
    }

    [Fact]
    public void MarkersOfOtherClassesAndMarkersSwitchedOffAddNothing()
    {
        var look = Look(Cell(mk: 5000, lo: 50), null,
            new MarkerDeclaration("MK", "Gamma"),
            new MarkerDeclaration("MK", "Alpha", Strength: MarkerStrength.Off));

        Assert.Equal(MarkerOutcome.NotForTheLeadingClasses, look.Markers[0].Outcome);
        Assert.Equal(MarkerOutcome.Off, look.Markers[1].Outcome);
        Assert.Equal(0.0, look.MarkerContribution);
        Assert.Equal(look.ProfileMargin, look.DecisionValue);
    }

    [Fact]
    public void AStrongMarkerCountsTwiceANormalOne()
    {
        var cell = Cell(mk: 5000, lo: 50);
        var normal = Assert.Single(Look(cell, null, new MarkerDeclaration("MK", "Alpha")).Markers);
        var strong = Assert.Single(Look(cell, null, new MarkerDeclaration("MK", "Alpha", Strength: MarkerStrength.Strong)).Markers);

        Assert.Equal(2 * normal.Contribution, strong.Contribution, 12);
    }

    [Fact]
    public void ARepeatedDeclarationIsListedAndCountedOnce()
    {
        var look = Look(Cell(mk: 5000, lo: 50), null, new MarkerDeclaration("MK", "Alpha"), new MarkerDeclaration("mk", "ALPHA"));
        var single = Look(Cell(mk: 5000, lo: 50), null, new MarkerDeclaration("MK", "Alpha"));

        Assert.Single(look.Markers);
        Assert.Equal(single.DecisionValue, look.DecisionValue);
    }

    [Fact]
    public void TheSeparatingGenesAreTheMostSeparatingDetectedOnesAndCountedMarkersAreNotAmongThem()
    {
        var options = MarkersOnly with { SeparatingGenes = 5 };
        var without = Look(Cell(mk: 5000, lo: 50), options);
        var withMarker = Look(Cell(mk: 5000, lo: 50), options, new MarkerDeclaration("MK", "Alpha"));
        var undetected = Look(Cell(mk: 0, lo: 50), options);

        // Only MK and LO are ranked differently in Alpha and Beta, so they are the only separating genes.
        Assert.Equal(["LO", "MK"], without.SeparatingGenes.Order());
        Assert.Equal(169.0 / D, without.ReferenceContribution, 12);   // both shares again, both for Alpha
        Assert.Equal(["LO"], withMarker.SeparatingGenes);
        Assert.Equal(["LO"], undetected.SeparatingGenes);              // MK is not detected: it has no share
        Assert.Empty(Look(Cell(mk: 5000, lo: 50)).SeparatingGenes);
    }

    [Fact]
    public void TheLedgerAddsUpToTheDecisionValue()
    {
        var look = Look(Cell(mk: 5000, lo: 4000), Loud with { SeparatingGenes = 3 },
            new MarkerDeclaration("MK", "Alpha"), new MarkerDeclaration("LO", "Beta", Strength: MarkerStrength.Strong), new MarkerDeclaration("G01", "Gamma"));

        Assert.True(look.Scale < 1);   // capped, and the scaled lines still add up
        double sum = look.ProfileMargin + look.ReferenceContribution;
        foreach (var term in look.Markers) sum += term.Contribution;
        Assert.Equal(look.DecisionValue, sum);
    }

    [Fact]
    public void ACloseCallCanBeReversedButAClearCallCannot()
    {
        var classifier = Classifier();
        var options = Loud;
        MarkerDeclaration[] loForBeta = [new("LO", "Beta", Strength: MarkerStrength.Strong)];

        // MK at the top (Alpha) and LO just below it (Beta): Alpha leads by (84.5 - 71.5) / 227.5, under the cap.
        var close = Cell(mk: 5000, lo: 4000);
        var closeResult = classifier.Score(close);
        var plain = MarkerEvidence.Evaluate(classifier, closeResult, close, null, options)!;
        var marked = MarkerEvidence.Evaluate(classifier, closeResult, close, loForBeta, options)!;
        Assert.Equal(13.0 / D, plain.ProfileMargin, 12);
        Assert.False(plain.IsClearCall);
        Assert.Equal("Alpha", plain.Call);
        Assert.Equal("Beta", marked.Call);

        // LO lower in the cell: Alpha leads by (84.5 - 32.5) / 227.5, above the cap, so the same marker cannot reverse it.
        var clear = Cell(mk: 5000, lo: 950);
        var look = MarkerEvidence.Evaluate(classifier, classifier.Score(clear), clear, loForBeta, options)!;
        Assert.Equal(52.0 / D, look.ProfileMargin, 12);
        Assert.True(look.IsClearCall, $"margin {look.ProfileMargin} cap {look.Cap}");
        Assert.True(look.Scale < 1);
        Assert.Equal(-look.Cap, look.MarkerContribution, 12);
        Assert.Equal("Alpha", look.Call);
        // The cap is a quarter of the distance between the two profiles, 1 minus their Spearman correlation (0.257).
        Assert.Equal(6.0 * 338 / (14 * 195), look.ProfileDistance, 12);
        Assert.Equal(0.25 * look.ProfileDistance, look.Cap, 12);
    }

    [Fact]
    public void ACellWithFewerThanTwoScoredClassesHasNoSecondLook()
    {
        var classifier = Classifier();
        var cell = Column(["G01", "G02"], 1, 2);
        Assert.Null(MarkerEvidence.Evaluate(classifier, classifier.Score(cell), cell, [new MarkerDeclaration("MK", "Alpha")]));
    }

    [Fact]
    public void TheResultDoesNotDependOnTheOrderOfTheReference()
    {
        var cell = Cell(mk: 5000, lo: 50);
        MarkerDeclaration[] markers = [new("MK", "Alpha"), new("LO", "Beta")];
        var forward = Classifier();
        var backward = new ProfileClassifier(Reference(
            ("Gamma", Profile(mk: 1, lo: 1, reversed: true)),
            ("Beta", Profile(mk: 0.5, lo: 20)),
            ("Alpha", Profile(mk: 20, lo: 0.5))));
        var options = new MarkerEvidenceOptions { SeparatingGenes = 1 };

        var a = MarkerEvidence.Evaluate(forward, forward.Score(cell), cell, markers, options)!;
        var b = MarkerEvidence.Evaluate(backward, backward.Score(cell), cell, markers, options)!;

        Assert.Equal(a.DecisionValue, b.DecisionValue);
        Assert.Equal(a.SeparatingGenes, b.SeparatingGenes);
        Assert.Equal(a.Markers.Select(m => m.Contribution), b.Markers.Select(m => m.Contribution));
    }
}
