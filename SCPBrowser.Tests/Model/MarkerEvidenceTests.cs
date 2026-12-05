using SCPBrowser.Services;
using static SCPBrowser.Tests.Model.ProfileClassifierTests;

namespace SCPBrowser.Tests.Model;

/// <summary>
/// The second look at the two leading classes on small hand-made references: each declared marker's outcome and the
/// sign and size of its contribution (present and high, present and low, absent, wrong direction, not in the reference,
/// not for the leading classes, off), the reference's separating genes, the ledger adding up, and the cap that keeps a
/// clear profile margin from being overturned.
/// </summary>
public class MarkerEvidenceTests
{
    // Markers alone, at unit weight, and a cap far out of reach: these toy references hold only 14 genes, so one gene's
    // share of a margin is large. The cap has its own test.
    private static readonly MarkerEvidenceOptions MarkersOnly = new() { SeparatingGenes = 0, NormalWeight = 1, StrongWeight = 2, CapFraction = 100 };

    // Twelve shared genes, identical in Alpha and Beta, so the profile margin comes only from what follows; MK is high
    // in Alpha and low in Beta, LO is low in Alpha and high in Beta. Gamma is the reverse of Alpha and never leads.
    private static readonly string[] Shared = Enumerable.Range(1, 12).Select(i => $"G{i:00}").ToArray();

    private static Dictionary<string, double> Profile(double mk, double lo, bool reversed = false)
    {
        var p = Column(Shared, Enumerable.Range(1, 12).Select(i => (double)(reversed ? 13 - i : i)).ToArray());
        p["MK"] = mk;
        p["LO"] = lo;
        return p;
    }

    private static ProfileClassifier Classifier() => new(Reference(
        ("Alpha", Profile(mk: 20, lo: 0.5)),
        ("Beta", Profile(mk: 0.5, lo: 20)),
        ("Gamma", Profile(mk: 1, lo: 1, reversed: true))));

    /// <summary>A cell that follows the shared genes, with MK and LO at the given abundances (0 = not detected).</summary>
    private static Dictionary<string, double> Cell(double mk, double lo)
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

    private static double Share(SecondLook look, double pA, double pB, double pc) => 6.0 / look.Genes * (pA - pB) * (2 * pc - pA - pB);

    [Fact]
    public void AMarkerPresentAndHighCountsForItsClass()
    {
        // MK at the top of the cell; LO detected low, so Alpha leads Beta on the profile.
        var look = Look(Cell(mk: 5000, lo: 50), null, new MarkerDeclaration("MK", "Alpha"));

        Assert.Equal("Alpha", look.Leader);
        Assert.Equal("Beta", look.RunnerUp);
        var term = Assert.Single(look.Markers);
        Assert.Equal(MarkerOutcome.Counted, term.Outcome);
        Assert.True(term.Contribution > 0);
        // 14 genes; MK is the highest of them in the cell and in Alpha, and the lowest in Beta.
        Assert.Equal(14, look.Genes);
        Assert.Equal(13.5 / 14, term.CellPercentile, 12);
        Assert.Equal(13.5 / 14, term.DeclaredClassPercentile, 12);
        Assert.Equal(0.5 / 14, term.OtherClassPercentile, 12);
        Assert.Equal(Share(look, 13.5 / 14, 0.5 / 14, 13.5 / 14), term.Contribution, 12);
        Assert.Equal(1.0, look.Scale);
        Assert.Equal("Alpha", look.Call);
    }

    [Fact]
    public void AMarkerPresentButLowCountsAgainstItsClass()
    {
        // MK detected, but below every shared gene of the cell.
        var look = Look(Cell(mk: 60, lo: 50), null, new MarkerDeclaration("MK", "Alpha"));

        var term = Assert.Single(look.Markers);
        Assert.Equal(MarkerOutcome.Counted, term.Outcome);
        Assert.True(term.Contribution < 0);
        Assert.Equal(1.5 / 14, term.CellPercentile, 12);
    }

    [Fact]
    public void AnAbsentMarkerCountsAgainstItsClassMoreThanALowOne()
    {
        var absent = Assert.Single(Look(Cell(mk: 0, lo: 50), null, new MarkerDeclaration("MK", "Alpha")).Markers);
        var low = Assert.Single(Look(Cell(mk: 60, lo: 50), null, new MarkerDeclaration("MK", "Alpha")).Markers);

        Assert.Equal(MarkerOutcome.Counted, absent.Outcome);
        Assert.True(absent.Contribution < low.Contribution);
        Assert.True(absent.CellPercentile < low.CellPercentile);
    }

    [Fact]
    public void AMarkerDeclaredForTheRunnerUpCountsTowardTheRunnerUp()
    {
        // LO is high in Beta; here the cell holds it high, but the profile still leads with Alpha (MK high too).
        var look = Look(Cell(mk: 5000, lo: 4000), null, new MarkerDeclaration("LO", "Beta"));

        Assert.Equal("Alpha", look.Leader);
        var term = Assert.Single(look.Markers);
        Assert.Equal(MarkerOutcome.Counted, term.Outcome);
        Assert.True(term.Contribution < 0);
    }

    [Fact]
    public void AMarkerWhoseDirectionTheReferenceContradictsDoesNotCount()
    {
        var cell = Cell(mk: 5000, lo: 50);
        var look = Look(cell, null,
            new MarkerDeclaration("MK", "Alpha", MarkerDirection.Low),     // the reference has MK high in Alpha
            new MarkerDeclaration("MK", "Beta"),                           // and low in Beta
            new MarkerDeclaration("LO", "Alpha", MarkerDirection.Low));    // agrees: LO is low in Alpha

        Assert.Equal(MarkerOutcome.ReferenceDisagrees, look.Markers[0].Outcome);
        Assert.Equal(0.0, look.Markers[0].Contribution);
        Assert.Equal(MarkerOutcome.ReferenceDisagrees, look.Markers[1].Outcome);
        Assert.Equal(0.0, look.Markers[1].Contribution);
        Assert.Equal(MarkerOutcome.Counted, look.Markers[2].Outcome);
        Assert.True(look.Markers[2].Contribution > 0);   // LO is low in the cell, as expected of Alpha
    }

    [Fact]
    public void AMarkerNoLeadingProfileHoldsIsNotInTheReference()
    {
        var look = Look(Cell(mk: 5000, lo: 50), null, new MarkerDeclaration("NOPE", "Alpha"), new MarkerDeclaration("nope", "Gamma"));

        Assert.Equal(MarkerOutcome.NotInReference, look.Markers[0].Outcome);
        Assert.Equal(0.0, look.Markers[0].Contribution);
        Assert.True(double.IsNaN(look.Markers[0].CellPercentile));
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
    public void TheReferenceSeparatingGenesAreTheMostSeparatingOnesAndCountedMarkersAreNotAmongThem()
    {
        var cell = Cell(mk: 5000, lo: 50);
        var withMarker = Look(cell, new MarkerEvidenceOptions { SeparatingGenes = 5 }, new MarkerDeclaration("MK", "Alpha"));
        var without = Look(cell, new MarkerEvidenceOptions { SeparatingGenes = 5 });

        // Only MK and LO differ between Alpha and Beta, so they are the only separating genes.
        Assert.Equal(["LO", "MK"], without.SeparatingGenes.Order());
        Assert.Equal(["LO"], withMarker.SeparatingGenes);
        Assert.True(without.ReferenceContribution > 0);   // the cell sits on Alpha's side for both
        Assert.Empty(Look(cell).SeparatingGenes);
    }

    [Fact]
    public void TheLedgerAddsUpToTheDecisionValue()
    {
        var look = Look(Cell(mk: 0, lo: 50), new MarkerEvidenceOptions { SeparatingGenes = 3 },
            new MarkerDeclaration("MK", "Alpha"), new MarkerDeclaration("LO", "Alpha", MarkerDirection.Low), new MarkerDeclaration("G01", "Gamma"));

        double sum = look.ProfileMargin + look.ReferenceContribution;
        foreach (var term in look.Markers) sum += term.Contribution;
        Assert.Equal(look.DecisionValue, sum);
    }

    [Fact]
    public void ACloseCallCanBeTurnedButAClearProfileMarginCannot()
    {
        var classifier = Classifier();
        var options = new MarkerEvidenceOptions { SeparatingGenes = 0 };
        MarkerDeclaration[] missing = [new("MK", "Alpha", Strength: MarkerStrength.Strong)];

        // Neither MK nor LO detected: on the profile the cell is exactly between Alpha and Beta, and Alpha leads by name.
        var close = Cell(mk: 0, lo: 0);
        var closeResult = classifier.Score(close);
        var plain = MarkerEvidence.Evaluate(classifier, closeResult, close, null, options)!;
        var marked = MarkerEvidence.Evaluate(classifier, closeResult, close, missing, options)!;
        Assert.Equal(0.0, plain.ProfileMargin);
        Assert.Equal("Alpha", plain.Call);
        Assert.Equal("Beta", marked.Call);   // Alpha's strong marker is missing

        // LO detected and low, as in Alpha: a clear profile margin, which the missing marker can lower but not overturn.
        var clear = Cell(mk: 0, lo: 50);
        var look = MarkerEvidence.Evaluate(classifier, classifier.Score(clear), clear, missing, options)!;
        Assert.Equal("Alpha", look.Leader);
        Assert.True(look.ProfileMargin > look.Cap, $"margin {look.ProfileMargin} cap {look.Cap}");
        Assert.True(look.Scale < 1);
        Assert.Equal(-look.Cap, look.MarkerContribution, 12);
        Assert.Equal("Alpha", look.Call);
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
