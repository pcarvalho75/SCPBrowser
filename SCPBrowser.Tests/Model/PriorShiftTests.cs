using SCPBrowser.Services;
using static SCPBrowser.Tests.Model.MarkerEvidenceTests;

namespace SCPBrowser.Tests.Model;

/// <summary>
/// Priors on the margin's scale: the reference's held-out margins give how much log-odds a unit of margin is worth
/// between two classes, a prior of weights a against b is worth ln(a / b) divided by that, and the second look adds it
/// as its own ledger line, which is exactly how far the decision value moves.
/// </summary>
public class PriorShiftTests
{
    /// <summary>Alpha's held-out margins 0.04 and 0.06, Beta's 0.05 and 0.07, a third class with one cell.</summary>
    private static ReferenceScale Scale() => ReferenceScale.FromHeldOut(
    [
        new HeldOutCell("a1", "Alpha", 0.04, 0.9, "Alpha"),
        new HeldOutCell("a2", "Alpha", 0.06, 0.9, "Alpha"),
        new HeldOutCell("b1", "Beta", 0.05, 0.9, "Beta"),
        new HeldOutCell("b2", "Beta", 0.07, 0.9, "Beta"),
        new HeldOutCell("g1", "Gamma", 0.05, 0.9, "Gamma"),
    ]);

    // Pooled mean 0.055; within-class sums of squares 2e-4 each, so a pooled variance of 4e-4 / 2 = 2e-4.
    private const double PerMargin = 2 * 0.055 / 2e-4;

    [Fact]
    public void AUnitOfMarginIsWorthTwiceTheMeanOverTheVarianceInLogOdds()
    {
        var scale = Scale();
        Assert.Equal(PerMargin, scale.LogOddsPerMargin("Alpha", "beta"), 9);
        Assert.Equal(scale.LogOddsPerMargin("Alpha", "Beta"), scale.LogOddsPerMargin("Beta", "Alpha"), 12);
        Assert.True(double.IsNaN(scale.LogOddsPerMargin("Alpha", "Gamma")));   // one held-out cell
        Assert.True(double.IsNaN(scale.LogOddsPerMargin("Alpha", "Unknown")));
    }

    [Fact]
    public void APriorOfTwoAgainstOneIsWorthLnTwoOverThatOnTheMargin()
    {
        var scale = Scale();
        Assert.Equal(Math.Log(2) / PerMargin, scale.PriorShift("Alpha", "Beta", 2, 1), 12);
        Assert.Equal(-Math.Log(2) / PerMargin, scale.PriorShift("Alpha", "Beta", 1, 2), 12);
        Assert.Equal(0.0, scale.PriorShift("Alpha", "Beta", 3, 3));
        Assert.True(double.IsNaN(scale.PriorShift("Alpha", "Beta", 0, 1)));
        Assert.True(double.IsNaN(scale.PriorShift("Alpha", "Gamma", 2, 1)));
    }

    [Fact]
    public void ThePriorMovesTheDecisionValueByExactlyItsLedgerLine()
    {
        var classifier = new ProfileClassifier(ToyReference());
        var cell = Cell(mk: 5000, lo: 4000);   // Alpha leads Beta by a small margin
        var result = classifier.Score(cell);
        var without = MarkerEvidence.Evaluate(classifier, result, cell)!;
        var with = MarkerEvidence.Evaluate(classifier, result, cell, null, null,
            new PriorWeights(Scale(), new Dictionary<string, double> { ["alpha"] = 2, ["Beta"] = 1 }))!;

        Assert.True(with.PriorApplied);
        Assert.False(without.PriorApplied);
        Assert.Equal(0.0, without.PriorContribution);
        Assert.Equal(Math.Log(2) / PerMargin, with.PriorContribution, 12);
        Assert.Equal(with.PriorContribution, with.DecisionValue - without.DecisionValue, 12);
        Assert.Equal(with.DecisionValue, with.ProfileMargin + with.ReferenceContribution + with.MarkerContribution + with.PriorContribution, 15);
    }

    [Fact]
    public void AStrongEnoughPriorCanTurnEvenAClearCallBecauseItIsNotCapped()
    {
        var classifier = new ProfileClassifier(ToyReference());
        var cell = Cell(mk: 5000, lo: 50);     // Alpha clearly ahead
        var result = classifier.Score(cell);
        // Widely spread held-out margins, so a unit of margin is worth little log-odds and a prior weighs a lot.
        var wide = ReferenceScale.FromHeldOut(
        [
            new HeldOutCell("a1", "Alpha", 0.01, 0.9, "Alpha"), new HeldOutCell("a2", "Alpha", 0.5, 0.9, "Alpha"),
            new HeldOutCell("b1", "Beta", 0.02, 0.9, "Beta"), new HeldOutCell("b2", "Beta", 0.6, 0.9, "Beta"),
        ]);
        var look = MarkerEvidence.Evaluate(classifier, result, cell, null, null,
            new PriorWeights(wide, new Dictionary<string, double> { ["Alpha"] = 1e-9, ["Beta"] = 1e9 }))!;

        Assert.True(look.IsClearCall);
        Assert.Equal(wide.PriorShift("Alpha", "Beta", 0.01, 1e9), look.PriorContribution, 12);   // a weight below 0.01 counts as 0.01
        Assert.True(look.PriorContribution < -look.ProfileMargin);
        Assert.Equal("Beta", look.Call);
    }

    [Fact]
    public void AMissingWeightCountsAsOneAndAReferenceWithoutAScaleAppliesNoPrior()
    {
        var classifier = new ProfileClassifier(ToyReference());
        var cell = Cell(mk: 5000, lo: 4000);
        var result = classifier.Score(cell);

        var onlyAlpha = MarkerEvidence.Evaluate(classifier, result, cell, null, null,
            new PriorWeights(Scale(), new Dictionary<string, double> { ["Alpha"] = 2 }))!;
        Assert.Equal(Math.Log(2) / PerMargin, onlyAlpha.PriorContribution, 12);

        var noScale = MarkerEvidence.Evaluate(classifier, result, cell, null, null,
            new PriorWeights(ReferenceScale.FromHeldOut([]), new Dictionary<string, double> { ["Alpha"] = 2 }))!;
        Assert.False(noScale.PriorApplied);
        Assert.Equal(noScale.ProfileMargin, noScale.DecisionValue);
    }
}
