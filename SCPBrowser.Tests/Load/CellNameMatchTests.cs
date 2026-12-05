using SCPBrowser.Models;
using SCPBrowser.Services;

namespace SCPBrowser.Tests.Load;

/// <summary>
/// Linking cellenONE cells to raw files by name: a target well matches only as a whole token of the name, and a cell
/// the name cannot tell apart from another candidate is marked ambiguous instead of being assigned.
/// </summary>
public sealed class CellNameMatchTests
{
    private static IsolatedCell Cell(int id, int drop, string well) => new() { CellId = id, DropNo = drop, TargetWell = well };

    private static RawFileRef Raw(int id, string name) => new() { RawFileId = id, RawFileName = name };

    private static CellLinkSuggestion Only(IsolatedCell cell, params RawFileRef[] raws) =>
        CellRunReconciliationService.SuggestByName([cell], raws).Single();

    [Fact]
    public void WellA1DoesNotMatchANameHoldingA10()
    {
        var s = Only(Cell(1, 501, "A1"), Raw(10, "20261205_run_A10_sc"));

        Assert.Null(s.RawFileId);
        Assert.Equal("name", s.Method);
    }

    [Fact]
    public void Plate2DoesNotMatchWellE2()
    {
        var s = Only(Cell(1, 502, "E2"), Raw(10, "plate2_B3"));

        Assert.Null(s.RawFileId);
    }

    [Fact]
    public void AWellA549DoesNotHideWellA5InACellLineName()
    {
        // "A549" is a cell line; before, the flattened name held "A5" as a substring.
        var s = Only(Cell(1, 503, "A5"), Raw(10, "20230929_yzc_A549_1"));

        Assert.Null(s.RawFileId);
    }

    [Theory]
    [InlineData("run_A1_sc")]
    [InlineData("run_a01_sc")]
    [InlineData("run_A_1_sc")]
    [InlineData("run-A-01")]
    public void AWellMatchesAsAWholeTokenInAnyOfItsSpellings(string name)
    {
        var s = Only(Cell(1, 504, "A1"), Raw(10, name));

        Assert.Equal(10, s.RawFileId);
        Assert.Equal(0.6, s.Confidence);
    }

    [Fact]
    public void TheDropNumberStillMatchesWithHigherConfidence()
    {
        var s = Only(Cell(1, 12, "B7"), Raw(10, "cells_12_x"));

        Assert.Equal(10, s.RawFileId);
        Assert.Equal(0.9, s.Confidence);
    }

    [Fact]
    public void ACellThatTwoRawFilesMatchIsAmbiguousAndNotAssigned()
    {
        var s = Only(Cell(1, 505, "C5"), Raw(10, "x_C5_1"), Raw(11, "y_C05_2"));

        Assert.Null(s.RawFileId);
        Assert.Equal(CellRunReconciliationService.AmbiguousMethod, s.Method);
    }

    [Fact]
    public void ANumberAfterAnotherWellIsNotTakenAsTheCellsDropNumber()
    {
        // The only file names well A10 and ends in a replicate 1; the cell is at A1 with drop number 1.
        var s = Only(Cell(1, 1, "A1"), Raw(10, "sample_A10_1"));

        Assert.Null(s.RawFileId);
    }

    [Fact]
    public void TheNumberOfASplitWellIsNotADropNumber()
    {
        // "sample_A_1" names well A1: it links the cell at A1, never a cell on another well whose drop number is 1.
        var suggestions = CellRunReconciliationService.SuggestByName(
            [Cell(1, 1, "B5"), Cell(2, 77, "A1")], [Raw(10, "sample_A_1")]);

        Assert.Null(suggestions[0].RawFileId);
        Assert.Equal(10, suggestions[1].RawFileId);
        Assert.Equal(0.6, suggestions[1].Confidence);
    }

    [Fact]
    public void AFileThatAnotherCellAlsoMatchesIsNotLinkedToEither()
    {
        // A1 matches "run_A1_B2" and "run_A1"; B2 matches only "run_A1_B2", which A1 matches too.
        var suggestions = CellRunReconciliationService.SuggestByName(
            [Cell(1, 101, "A1"), Cell(2, 102, "B2")], [Raw(10, "run_A1_B2"), Raw(11, "run_A1")]);

        Assert.All(suggestions, s =>
        {
            Assert.Null(s.RawFileId);
            Assert.Equal(CellRunReconciliationService.AmbiguousMethod, s.Method);
        });
    }

    [Fact]
    public void AFileNamingTwoWellsIsNotLinkedToOneOfThem()
    {
        var suggestions = CellRunReconciliationService.SuggestByName(
            [Cell(1, 101, "A1"), Cell(2, 102, "B2")], [Raw(10, "run_A1_B2")]);

        Assert.All(suggestions, s => Assert.Null(s.RawFileId));
    }

    [Fact]
    public void AReplicateNumberIsNotADropNumber()
    {
        // The file's only number counts a replicate: no cell is linked to it, also not the cell whose drop number is 3.
        var s = Only(Cell(1, 3, "C7"), Raw(10, "HeLa_rep_3"));

        Assert.Null(s.RawFileId);
    }

    [Fact]
    public void ADropNumberBesideTheCellsOwnWellLinksAtHighConfidence()
    {
        var s = Only(Cell(1, 42, "D6"), Raw(10, "plate2_42_D6"));

        Assert.Equal(10, s.RawFileId);
        Assert.Equal(0.9, s.Confidence);
    }

    [Fact]
    public void ACellWithDrop42AtA1IsNotLinkedToRun42A1B2()
    {
        // The name holds the cell's drop number and its well, and a second well: it cannot single out the cell.
        var s = Only(Cell(1, 42, "A1"), Raw(10, "run_42_A1_B2"));

        Assert.Null(s.RawFileId);
        Assert.Equal(CellRunReconciliationService.AmbiguousMethod, s.Method);
    }

    /// <summary>Every combination of the drop number matching or not and the name holding one well (the cell's) or two.</summary>
    [Theory]
    [InlineData("run_42_A1", true)]
    [InlineData("run_42_A1_B2", false)]
    [InlineData("run_A1", true)]
    [InlineData("run_A1_B2", false)]
    [InlineData("run_7_A1", true)]
    [InlineData("run_7_A1_B2", false)]
    public void ANameWithTwoWellsNeverLinksWhateverTheDropNumberSays(string name, bool linked)
    {
        var s = Only(Cell(1, 42, "A1"), Raw(10, name));

        Assert.Equal(linked ? 10 : null, s.RawFileId);
    }

    [Fact]
    public void ANameHoldingTheDropNumbersOfTwoCellsLinksNeither()
    {
        var suggestions = CellRunReconciliationService.SuggestByName(
            [Cell(1, 42, "C3"), Cell(2, 43, "C4")], [Raw(10, "run_42_43")]);

        Assert.All(suggestions, s => Assert.Null(s.RawFileId));
    }

    [Fact]
    public void ADateInTheNameIsNoEvidenceForAnotherCell()
    {
        var s = Only(Cell(1, 42, "D6"), Raw(10, "20261205_run_42"));

        Assert.Equal(10, s.RawFileId);
        Assert.Equal(0.9, s.Confidence);
    }

    [Fact]
    public void CellsWhoseOnlyMatchIsTheSameRawFileAreAmbiguousAndNotAssigned()
    {
        var suggestions = CellRunReconciliationService.SuggestByName(
            [Cell(1, 601, "D4"), Cell(2, 602, "D4"), Cell(3, 603, "E9")],
            [Raw(10, "z_D4"), Raw(11, "z_E9")]);

        Assert.All(suggestions.Take(2), s =>
        {
            Assert.Null(s.RawFileId);
            Assert.Equal(CellRunReconciliationService.AmbiguousMethod, s.Method);
        });
        Assert.Equal(11, suggestions[2].RawFileId);
    }
}
