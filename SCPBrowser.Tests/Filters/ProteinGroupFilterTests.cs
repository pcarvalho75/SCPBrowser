using SCPBrowser.Services;

namespace SCPBrowser.Tests.Filters;

/// <summary>
/// The protein filters' group rule on planted rows, case for case DIA2PLP's checks (its --pgq report, peptide report and
/// fragment evidence): DIA-NN's q-value column order, a group's lowest q-value across runs, -1 off, distinct stripped
/// sequences, all three filters together, groups emptied by the fragment minimum, the per-filter counts and their union,
/// the histogram bins, the protein groups left per run and the runs pushed below the run minimum, and no answer at all
/// when no filter acts.
/// </summary>
public sealed class ProteinGroupFilterTests
{
    // DIA2PLP's fragment rule as the Orion desk gives it: 0 (not measured) and NaN (no value) pass, otherwise the minimum.
    private static bool FragmentRule(double fragments, int minimum) =>
        minimum == 0 || double.IsNaN(fragments) || fragments == 0 || fragments >= minimum;

    private static ProteinFilterValues Values(double q, int peptides = 1, int fragments = 0) => new(q, peptides, fragments);

    /// <summary>DIA2PLP's --pgq report: Run, Protein.Group, Stripped.Sequence and Global.PG.Q.Value (NaN for an empty cell).</summary>
    private static ProteinGroupFilter PgqReport()
    {
        var filter = new ProteinGroupFilter("Global.PG.Q.Value", hasPeptideLists: true);
        filter.Record("A", "KEEP", "SHARED", 0.030);
        filter.Record("B", "KEEP", "KB", 0.008);
        filter.Record("A", "DROP", "SHARED", 0.020);
        filter.Record("B", "DROP", "XB", 0.020);
        filter.Record("B", "BOUNDARY", "BB", 0.010);
        filter.Record("A", "MISSING", "MA", double.NaN);
        return filter;
    }

    /// <summary>DIA2PLP's peptide report: stripped sequences across modifications, charges and runs, and Global.PG.Q.Value.</summary>
    private static ProteinGroupFilter PeptideReport()
    {
        var filter = new ProteinGroupFilter("Global.PG.Q.Value", hasPeptideLists: true);
        filter.Record("A", "ONE", "PEPTIDE", 0.005);   // PEP[Ox]TIDE, charge 2
        filter.Record("A", "ONE", "PEPTIDE", 0.005);   // PEPTIDE, charge 3
        filter.Record("B", "ONE", "PEPTIDE", 0.005);
        filter.Record("A", "TWO", "FIRST", 0.02);
        filter.Record("B", "TWO", "SECOND", 0.009);
        filter.Record("A", "FILTER_Q", "THIRD", 0.02);
        filter.Record("A", "FILTER_Q", "FOURTH", 0.02);
        filter.Record("B", "FILTER_Q", "FIFTH", 0.02);
        filter.Record("A", "FILTER_BOTH", "SIXTH", 0.03);
        filter.Record("A", "ZERO", "", 0.006);
        for (int i = 1; i <= 17; i++)
            filter.Record("A", "OVERFLOW", $"SYNTH{i}", 0.002);
        return filter;
    }

    /// <summary>DIA2PLP's fragment evidence: group, stripped sequence, q-value, co-eluting fragments, added by Parallax.</summary>
    private static ProteinGroupFilter FragmentEvidence()
    {
        var filter = new ProteinGroupFilter("group_q", hasPeptideLists: true, FragmentRule);
        filter.Record("A", "KEEP", "KEEP_A", 0.01, 3, false);
        filter.Record("A", "KEEP", "KEEP_B", 0.01, 16, true);
        filter.Record("A", "Q_FAIL", "Q_A", 0.001, 1, true);
        filter.Record("A", "Q_FAIL", "Q_B", 0.02, 4, false);
        filter.Record("A", "Q_FAIL", "Q_C", 0.02, 6, false);
        filter.Record("A", "PEPTIDE_FAIL", "PEPTIDE_A", 0.003, 2, false);
        filter.Record("A", "PEPTIDE_FAIL", "PEPTIDE_B", 0.004, 3, false);
        filter.Record("A", "EMPTY", "EMPTY_A", 0.002, 2, true);
        filter.Record("A", "UNMEASURED", "UNKNOWN_A", 0.004, 0, true);
        filter.Record("A", "UNMEASURED", "UNKNOWN_B", 0.006, 4, false);
        return filter;
    }

    private static PeptideBin Bin(ProteinFilterSummary summary, int? peptides) => summary.PeptideBins.Single(bin => bin.Peptides == peptides);

    [Theory]
    [InlineData("Global.PG.Q.Value|PG.Q.Value|Protein.Q.Value", "Global.PG.Q.Value")]
    [InlineData("Protein.Q.Value|PG.Q.Value|Global.PG.Q.Value", "Global.PG.Q.Value")]
    [InlineData("Run|PG.Q.Value|Protein.Q.Value", "PG.Q.Value")]
    [InlineData("Run|Protein.Q.Value", "Protein.Q.Value")]
    [InlineData("Run|global.pg.q.value|PG.Q.Value", "global.pg.q.value")]
    [InlineData("Run|Q.Value|Lib.PG.Q.Value", null)]
    public void TheQValueColumnIsTheFirstPresentOfGlobalPgThenPgThenProteinInAnyCase(string columns, string? expected)
    {
        Assert.Equal(expected, ProteinGroupFilter.FindDiannQColumn(columns.Split('|')));
    }

    [Fact]
    public void AGroupIsKeptWhenItsLowestQValueAcrossRunsReachesTheCutoff()
    {
        var filter = PgqReport();

        Assert.Equal(["DROP", "MISSING"], filter.ExcludedGroups(Values(0.01))!.Order());   // KEEP passes in run B only; BOUNDARY at 0.010
        var summary = filter.Summarize(Values(0.01), runMinimum: 0);
        Assert.Equal((4, 2, 2, 0, 0, 2), (summary.TotalGroups, summary.KeptGroups, summary.RemovedByQ, summary.RemovedByPeptides,
            summary.RemovedByFragments, summary.RemovedAcrossAll));
        Assert.Equal(("Global.PG.Q.Value", 0.01), (summary.QColumn, summary.ProteinGroupQ));
        Assert.Equal(["MISSING"], filter.ExcludedGroups(Values(0.05))!);   // an empty cell fails every cutoff
        Assert.Equal(3, filter.Summarize(Values(0.05), 0).KeptGroups);
    }

    [Fact]
    public void MinusOneTurnsTheQValueFilterOffAndLeavesTheOldPath()
    {
        var filter = PgqReport();

        Assert.Null(filter.ExcludedGroups(Values(-1)));
        var summary = filter.Summarize(Values(-1), 0);
        Assert.Equal((4, 4, 0, 0), (summary.TotalGroups, summary.KeptGroups, summary.RemovedByQ, summary.RemovedAcrossAll));
    }

    [Theory]
    [InlineData(1.5)]
    [InlineData(-0.1)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NaN)]
    public void AQValueThatIsNaNOrOutsideZeroToOneFailsEveryCutoff(double q)
    {
        var filter = new ProteinGroupFilter("group_q", hasPeptideLists: false);
        filter.Record("A", "BAD", null, q);
        filter.Record("A", "GOOD", null, 0.5);

        Assert.Equal(["BAD"], filter.ExcludedGroups(Values(1))!);
    }

    [Fact]
    public void AnInputWithNoQValueColumnIsNeverFilteredByQ()
    {
        var filter = new ProteinGroupFilter(qColumn: null, hasPeptideLists: true);
        filter.Record("A", "P", "SEQ", 0.9);   // a value the reader could not have read: ignored

        Assert.Null(filter.QColumn);
        Assert.Null(filter.ExcludedGroups(Values(0.01)));
        Assert.Equal((1, 0), (filter.Summarize(Values(0.01), 0).KeptGroups, filter.Summarize(Values(0.01), 0).RemovedByQ));
        Assert.Equal(["P"], filter.ExcludedGroups(Values(0.01, peptides: 2))!);   // the peptide minimum still acts
    }

    [Fact]
    public void PeptidesAreDistinctStrippedSequencesAcrossRunsAndBothFiltersMustPass()
    {
        var filter = PeptideReport();

        var both = filter.Summarize(Values(0.01, peptides: 2), 0);
        Assert.Equal(["FILTER_BOTH", "FILTER_Q", "ONE", "ZERO"], filter.ExcludedGroups(Values(0.01, peptides: 2))!.Order());
        Assert.Equal((6, 2, 4, 2, 3), (both.TotalGroups, both.KeptGroups, both.RemovedAcrossAll, both.RemovedByQ, both.RemovedByPeptides));
        Assert.Equal(new PeptideBin(0, 0, 1), Bin(both, 0));   // ZERO: an empty sequence is no peptide
        Assert.Equal(new PeptideBin(1, 0, 2), Bin(both, 1));   // ONE (modifications, charges and runs add none), FILTER_BOTH
        Assert.Equal(new PeptideBin(2, 1, 0), Bin(both, 2));   // TWO keeps both runs: it passes q in run B
        Assert.Equal(new PeptideBin(3, 0, 1), Bin(both, 3));
        Assert.Equal(new PeptideBin(16, 1, 0), Bin(both, 16));   // OVERFLOW, 17 peptides
        Assert.Equal(6, both.PeptideBins.Sum(bin => bin.Total));
        Assert.Equal(17, both.PeptideBins.Count);   // 0, 1 to 15, 16+; no "unavailable" bar: every group has a list

        var peptidesOnly = filter.Summarize(Values(-1, peptides: 2), 0);
        Assert.Equal(["FILTER_BOTH", "ONE", "ZERO"], filter.ExcludedGroups(Values(-1, peptides: 2))!.Order());
        Assert.Equal((0, 3, 3), (peptidesOnly.RemovedByQ, peptidesOnly.RemovedByPeptides, peptidesOnly.RemovedAcrossAll));

        Assert.Null(filter.ExcludedGroups(Values(-1, peptides: 1)));   // both off: the original groups
        Assert.Equal(6, filter.Summarize(Values(-1), 0).KeptGroups);
    }

    [Fact]
    public void AnInputWithNoSequenceColumnHasNoPeptideListsAndIsNeverFilteredByPeptides()
    {
        var filter = new ProteinGroupFilter("Global.PG.Q.Value", hasPeptideLists: false);
        filter.Record("A", "P", "IGNORED", 0.001);
        filter.Record("A", "Q", null, 0.5);

        Assert.False(filter.HasPeptideLists);
        Assert.Null(filter.ExcludedGroups(Values(-1, peptides: 5)));
        var summary = filter.Summarize(Values(0.01, peptides: 5), 0);
        Assert.Equal((1, 1, 0), (summary.KeptGroups, summary.RemovedByQ, summary.RemovedByPeptides));
        Assert.Equal(new PeptideBin(null, 1, 1), Bin(summary, null));   // the "unavailable" bar
        Assert.DoesNotContain(summary.PeptideBins, bin => bin.Peptides == 0);
    }

    [Fact]
    public void FragmentsComeFirstThenPeptidesThenQFromThePassingIdentificationsAndAnEmptiedGroupCountsOnlyAgainstFragments()
    {
        var filter = FragmentEvidence();

        var all = filter.Summarize(Values(0.01, peptides: 2, fragments: 3), 0);
        Assert.Equal(3, all.IdentificationsRemovedByFragments);   // Q_A (1), PEPTIDE_A (2), EMPTY_A (2); UNKNOWN_A (0) is kept
        Assert.Equal(["EMPTY", "PEPTIDE_FAIL", "Q_FAIL"], filter.ExcludedGroups(Values(0.01, peptides: 2, fragments: 3))!.Order());
        Assert.Equal((5, 2, 1, 1, 1, 3), (all.TotalGroups, all.KeptGroups, all.RemovedByQ, all.RemovedByPeptides,
            all.RemovedByFragments, all.RemovedAcrossAll));   // Q_FAIL's surviving minimum is 0.02; PEPTIDE_FAIL keeps one peptide
        Assert.Equal(new PeptideBin(0, 0, 1), Bin(all, 0));   // EMPTY has no passing identification left
        Assert.Equal(new PeptideBin(1, 0, 1), Bin(all, 1));
        Assert.Equal(new PeptideBin(2, 2, 1), Bin(all, 2));   // KEEP, UNMEASURED kept; Q_FAIL removed by q

        var withoutFragments = filter.Summarize(Values(0.01, peptides: 2), 0);
        Assert.Equal(0, withoutFragments.IdentificationsRemovedByFragments);
        Assert.Equal(["EMPTY"], filter.ExcludedGroups(Values(0.01, peptides: 2))!);   // one peptide; Q_FAIL's minimum is 0.001 again
        Assert.Equal((0, 1, 0), (withoutFragments.RemovedByQ, withoutFragments.RemovedByPeptides, withoutFragments.RemovedByFragments));

        var fragmentsAlone = filter.Summarize(Values(-1, fragments: 3), 0);
        Assert.Equal(["EMPTY"], filter.ExcludedGroups(Values(-1, fragments: 3))!);
        Assert.Equal((1, 1, 3), (fragmentsAlone.RemovedByFragments, fragmentsAlone.RemovedAcrossAll, fragmentsAlone.IdentificationsRemovedByFragments));
        Assert.Null(filter.ExcludedGroups(Values(-1, fragments: 0)));
    }

    [Fact]
    public void AFragmentMinimumWithNoFragmentCountsDoesNothing()
    {
        var filter = PgqReport();

        Assert.False(filter.HasFragmentCounts);
        Assert.Null(filter.ExcludedGroups(Values(-1, fragments: 3)));
        Assert.Equal(0, filter.Summarize(Values(-1, fragments: 3), 0).IdentificationsRemovedByFragments);
        Assert.Equal(["DROP", "MISSING"], filter.ExcludedGroups(Values(0.01, fragments: 3))!.Order());
    }

    [Fact]
    public void EveryFilterOffReturnsNull()
    {
        Assert.Null(PgqReport().ExcludedGroups(ProteinFilterValues.Off));
        Assert.Null(PeptideReport().ExcludedGroups(ProteinFilterValues.Off));
        Assert.Null(FragmentEvidence().ExcludedGroups(ProteinFilterValues.Off));
        Assert.Null(new ProteinGroupFilter(null, false).ExcludedGroups(ProteinFilterValues.NewImportDefaults));   // nothing to filter by
        var summary = FragmentEvidence().Summarize(ProteinFilterValues.Off, 0);
        Assert.Equal((5, 5, 0, 0), (summary.TotalGroups, summary.KeptGroups, summary.RemovedAcrossAll, summary.IdentificationsRemovedByFragments));
    }

    [Fact]
    public void TheGroupsLeftInEachRunAndTheRunsPushedBelowTheMinimumAreCountedAfterTheFilters()
    {
        var filter = new ProteinGroupFilter("Global.PG.Q.Value", hasPeptideLists: true);
        filter.AddRun("EMPTY_WELL");
        foreach (string run in new[] { "CELL_1", "CELL_2" })
        {
            filter.Record(run, "G1", "S1", 0.001);
            filter.Record(run, "G2", "S2", 0.001);
        }
        filter.Record("CELL_1", "G3", "S3", 0.5);   // removed at 0.01: CELL_1 goes from 3 groups to 2
        filter.Record("CELL_3", "G1", "S1", 0.001);   // already below the minimum: not pushed by the filters

        var summary = filter.Summarize(Values(0.01), runMinimum: 3);

        Assert.Equal(new Dictionary<string, int> { ["EMPTY_WELL"] = 0, ["CELL_1"] = 2, ["CELL_2"] = 2, ["CELL_3"] = 1 },
            summary.ProteinsPerRun);
        Assert.Equal(["CELL_1"], summary.RunsBelowMinimum);
        Assert.Empty(filter.Summarize(Values(-1), 3).RunsBelowMinimum);
        Assert.Equal(3, filter.Summarize(Values(-1), 3).ProteinsPerRun["CELL_1"]);
    }

    [Fact]
    public void AKeptGroupKeepsTheRunWhoseIdentificationsAllFailTheFragmentMinimum()
    {
        var filter = new ProteinGroupFilter("group_q", hasPeptideLists: true, FragmentRule);
        filter.Record("CELL_1", "G", "S1", 0.001, 5);
        filter.Record("CELL_2", "G", "S2", 0.001, 1);
        filter.Record("CELL_2", "E", "S3", 0.001, 2);   // emptied: it leaves CELL_2

        var summary = filter.Summarize(Values(-1, fragments: 3), runMinimum: 2);

        Assert.Equal((1, 1, 2), (summary.KeptGroups, summary.RemovedByFragments, summary.IdentificationsRemovedByFragments));
        Assert.Equal(new Dictionary<string, int> { ["CELL_1"] = 1, ["CELL_2"] = 1 }, summary.ProteinsPerRun);   // G's cell in CELL_2 is the engine's
        Assert.Equal(["CELL_2"], summary.RunsBelowMinimum);
        Assert.Equal(new PeptideBin(1, 1, 0), summary.PeptideBins.Single(bin => bin.Peptides == 1));   // G keeps S1 only
    }
    [Fact]
    public void RowsThatCountInTheirRunButNotTowardTheirGroupFeedItsRecordAndOnlyProteinTableGroupsAreCounted()
    {
        var filter = new ProteinGroupFilter("group_q", hasPeptideLists: true);
        filter.Record("CELL_1", "TABLE", "T1", 0.002);
        filter.Record("CELL_1", "SPLIT", "S1", 0.02, countsTowardGroup: false);   // counts in CELL_1, not toward SPLIT
        filter.Record("CELL_2", "SPLIT", "S2", 0.008);
        filter.Record("CELL_1", "HIDDEN", "H1", 0.02, countsTowardGroup: false);   // never in the protein table
        filter.Record("CELL_2", "HIDDEN", "H2", 0.03, countsTowardGroup: false);

        Assert.Equal(2, filter.TotalGroups);
        Assert.Equal(["HIDDEN"], filter.ExcludedGroups(Values(0.01))!);   // its rows go, though it is no table group
        var atOne = filter.Summarize(Values(0.01), runMinimum: 0);
        Assert.Equal((2, 2, 0, 0, 2, 2), (atOne.TotalGroups, atOne.KeptGroups, atOne.RemovedByQ, atOne.RemovedAcrossAll,
            atOne.PrecursorsRemovedByQ, atOne.PrecursorsRemoved));
        Assert.Equal(new Dictionary<string, int> { ["CELL_1"] = 1, ["CELL_2"] = 1 }, atOne.ProteinsPerRun);   // SPLIT is in CELL_2's table only

        var tight = filter.Summarize(Values(0.005), 0);   // SPLIT's lowest is 0.008, from the row that counts toward it
        Assert.Equal((1, 1, 4), (tight.KeptGroups, tight.RemovedByQ, tight.PrecursorsRemovedByQ));
        var peptides = filter.Summarize(Values(-1, peptides: 2), 0);   // SPLIT has S1 (the row not toward it) and S2; TABLE one
        Assert.Equal((1, 1, 1, 0), (peptides.KeptGroups, peptides.RemovedByPeptides, peptides.PrecursorsRemoved, peptides.PrecursorsRemovedByQ));
        Assert.Equal(["TABLE"], filter.ExcludedGroups(Values(-1, peptides: 2))!);
    }
}
