using SCPBrowser.Services;

namespace SCPBrowser.Tests.Filters;

/// <summary>
/// The protein filters an import records in its options: the q-value cutoff, the peptide minimum and the fragment minimum
/// go into the record's JSON and come back; a record written before the filters holds none and reads as every filter off,
/// with its JSON unchanged; a new import starts at DIA2PLP's defaults; values outside DIA2PLP's ranges are refused.
/// </summary>
public sealed class ProteinFilterOptionsTests
{
    // The options of an Orion import as release 6f11265 recorded them (OrionOptions in the import dialog).
    private const string RecordBeforeTheFilters =
        "{\"protein_quantity\":\"protein_group_quantity\",\"exclude_parallax_added\":false,\"precursor_q\":0.01,\"protein_q\":0.01,\"search_q_limit\":0.01}";

    [Fact]
    public void TheThreeFiltersGoIntoTheRecordAndComeBack()
    {
        var options = new ImportOptions
        {
            ProteinQuantity = ImportOptions.ProteinGroupQuantity, PrecursorQ = 0.01, ProteinQ = 0.01, SearchQLimit = 0.01,
            ProteinGroupQ = 0.05, MinimumPeptides = 2, MinimumFragments = 4,
        };

        string json = options.ToJson();

        Assert.Equal(RecordBeforeTheFilters.TrimEnd('}') + ",\"protein_group_q\":0.05,\"minimum_peptides\":2,\"minimum_fragments\":4}", json);
        Assert.Equal(options, ImportOptions.FromJson(json));
        Assert.Equal(new ProteinFilterValues(0.05, 2, 4), ProteinFilterValues.From(ImportOptions.FromJson(json)));
    }

    [Fact]
    public void ARecordFromBeforeTheFiltersReadsAsEveryFilterOffAndKeepsItsJson()
    {
        var options = ImportOptions.FromJson(RecordBeforeTheFilters)!;

        Assert.Null(options.ProteinGroupQ);
        Assert.Null(options.MinimumPeptides);
        Assert.Null(options.MinimumFragments);
        Assert.Equal(ProteinFilterValues.Off, ProteinFilterValues.From(options));
        Assert.True(ProteinFilterValues.From(options).IsOff);
        Assert.Equal(RecordBeforeTheFilters, options.ToJson());   // the coverage index keys a report by this text
        Assert.Equal(ProteinFilterValues.Off, ProteinFilterValues.From(null));   // a DIA-NN import of that release recorded none
        Assert.Equal(ProteinFilterValues.Off, ProteinFilterValues.From(ImportOptions.FromJson("{}")));
    }

    [Fact]
    public void OffIsMinusOneOneAndZeroAndEachValueTurnsItsFilterOn()
    {
        var off = ProteinFilterValues.Off;
        Assert.Equal((-1.0, 1, 0), (off.ProteinGroupQ, off.MinimumPeptides, off.MinimumFragments));
        Assert.True(off.IsOff);
        Assert.False(off.FiltersQ || off.FiltersPeptides || off.FiltersFragments);

        Assert.True(new ProteinFilterValues(0.01, 1, 0).FiltersQ);
        Assert.False(new ProteinFilterValues(0.01, 1, 0).IsOff);
        Assert.True(new ProteinFilterValues(-1, 2, 0).FiltersPeptides);
        Assert.False(new ProteinFilterValues(-1, 2, 0).IsOff);
        Assert.True(new ProteinFilterValues(-1, 1, 1).FiltersFragments);
        Assert.False(new ProteinFilterValues(-1, 1, 1).IsOff);
    }

    [Fact]
    public void ANewImportStartsAtDia2plpsDefaultsAndADiannRecordLeavesTheFragmentMinimumOut()
    {
        var defaults = ProteinFilterValues.NewImportDefaults;
        Assert.Equal((0.01, 1, 3), (defaults.ProteinGroupQ, defaults.MinimumPeptides, defaults.MinimumFragments));

        var orion = defaults.WriteTo(new ImportOptions { ProteinQuantity = ImportOptions.ProteinGroupQuantity }, SearchEngines.Orion);
        Assert.Equal((0.01, 1, 3), (orion.ProteinGroupQ, orion.MinimumPeptides, orion.MinimumFragments));
        Assert.Equal(ImportOptions.ProteinGroupQuantity, orion.ProteinQuantity);

        var diann = defaults.WriteTo(new ImportOptions(), SearchEngines.DiaNn);
        Assert.EndsWith(",\"protein_group_q\":0.01,\"minimum_peptides\":1}", diann.ToJson());
        Assert.Null(diann.MinimumFragments);
        Assert.Equal(new ProteinFilterValues(0.01, 1, 0), ProteinFilterValues.From(diann));
        Assert.Equal(new ProteinFilterValues(-1, 1, 0), ProteinFilterValues.From(ProteinFilterValues.Off.WriteTo(new ImportOptions(), SearchEngines.DiaNn)));
    }

    [Theory]
    [InlineData(-1, true)]
    [InlineData(0.001, true)]
    [InlineData(0.01, true)]
    [InlineData(1, true)]
    [InlineData(0, false)]
    [InlineData(0.0009, false)]
    [InlineData(1.01, false)]
    [InlineData(-0.5, false)]
    [InlineData(double.NaN, false)]
    public void TheQValueCutoffIsMinusOneOrFromOneThousandthToOne(double q, bool valid)
    {
        Assert.Equal(valid, ProteinFilterValues.IsValidQ(q));
        if (valid)
            Assert.Equal(q, new ProteinFilterValues(q, 1, 0).ProteinGroupQ);
        else
            Assert.Throws<ArgumentOutOfRangeException>(() => new ProteinFilterValues(q, 1, 0));
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(51, 0)]
    [InlineData(1, -1)]
    [InlineData(1, 31)]
    public void PeptidesOutsideOneToFiftyAndFragmentsOutsideZeroToThirtyAreRefused(int peptides, int fragments)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new ProteinFilterValues(-1, peptides, fragments));
        Assert.Equal((50, 30), (new ProteinFilterValues(-1, 50, 30).MinimumPeptides, new ProteinFilterValues(-1, 50, 30).MinimumFragments));
    }

    [Fact]
    public void TheRangesAreDia2plps()
    {
        Assert.Equal((-1.0, 0.001, 1.0, 0.01), (ProteinFilterValues.QOff, ProteinFilterValues.MinimumQ, ProteinFilterValues.MaximumQ, ProteinFilterValues.QStep));
        Assert.Equal((1, 50), (ProteinFilterValues.PeptidesOff, ProteinFilterValues.MaximumMinimumPeptides));
        Assert.Equal((0, 30), (ProteinFilterValues.FragmentsOff, ProteinFilterValues.MaximumMinimumFragments));
    }
}
