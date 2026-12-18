using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Orion;

/// <summary>
/// The confidence filter of an Orion result: the package's matrix rules at the search's own limit, read from the file,
/// with SCPBrowser's precursor and protein-group q settings where they are tighter; the sentence names the search's
/// limit and the settings that applied.
/// </summary>
public sealed class OrionFilterTests : IDisposable
{
    private readonly ScratchFolder _scratch = TestData.Scratch("orionfilter");

    public void Dispose() => _scratch.Dispose();

    private string Fixture(string name, double limit = 0.01)
    {
        string path = Path.Combine(_scratch.Path, name);
        OrnFixture.Write(path, new OrnFixture.Options { IdentificationQ = limit });
        return path;
    }

    [Fact]
    public void TheGroupAtGroupQ002IsOutAtTheSearchsOnePercentAndInAtFive()
    {
        var atOne = OrionResultReader.Read(Fixture("one.orn"));
        var atFive = OrionResultReader.Read(Fixture("five.orn", 0.05));
        var atFiveWithTheSetting = OrionResultReader.Read(Fixture("five-setting.orn", 0.05), new ImportOptions { ProteinQ = 0.01 });

        Assert.DoesNotContain(OrnFixture.GroupB, atOne.ProteinsPerFile[OrnFixture.Run3]);
        Assert.Contains(OrnFixture.GroupB, atFive.ProteinsPerFile[OrnFixture.Run3]);
        Assert.Equal(4800, atFive.ProteinQuantMatrix[OrnFixture.GroupB][OrnFixture.Run3]);
        Assert.DoesNotContain(OrnFixture.GroupB, atFiveWithTheSetting.ProteinsPerFile[OrnFixture.Run3]);   // a tighter setting holds
        Assert.Equal("Orion identifications at the search's 1% FDR; protein-group q at or below 0.01", atOne.IdentificationFilter);
        Assert.Equal("Orion identifications at the search's 5% FDR; protein-group q at or below 0.05", atFive.IdentificationFilter);
        Assert.Equal("Orion identifications at the search's 5% FDR; protein-group q at or below 0.01", atFiveWithTheSetting.IdentificationFilter);
    }

    [Fact]
    public void ATighterPrecursorSettingRemovesTheRowAtQ0008()
    {
        string path = Fixture("cells.orn");

        var plain = OrionResultReader.Read(path);
        var tighter = OrionResultReader.Read(path, new ImportOptions { PrecursorQ = 0.005 });

        Assert.Contains("VTYEGSAIR", plain.PeptidesPerFile[OrnFixture.Run2]);
        Assert.DoesNotContain("VTYEGSAIR", tighter.PeptidesPerFile[OrnFixture.Run2]);            // q 0.008
        Assert.Contains("TDLAGNEVYK", tighter.PeptidesPerFile[OrnFixture.Run2]);                 // q 0.002 and 0.005 stay
        Assert.Contains(OrnFixture.GroupC, tighter.ProteinsPerFile[OrnFixture.Run2]);           // C's row at q 0.005 stays
        Assert.Equal(plain.TotalIonCurrentPerFile[OrnFixture.Run2] - 900, tighter.TotalIonCurrentPerFile[OrnFixture.Run2]);
        Assert.Equal("Orion identifications at the search's 1% FDR, precursor q at or below 0.005; protein-group q at or below 0.01",
            tighter.IdentificationFilter);
        Assert.Equal(tighter.IdentificationFilter + "; protein values: Orion protein-group quantity: median rollup within this run",
            tighter.DescribeIdentifications());
    }

    [Theory]
    [InlineData(0.01, null, null, 0.01, 0.01)]
    [InlineData(0.01, 0.01, 0.01, 0.01, 0.01)]     // the import's defaults on a 1% search
    [InlineData(0.01, 0.05, 0.05, 0.01, 0.01)]     // looser settings change nothing
    [InlineData(0.01, 0.0, 0.0, 0.01, 0.01)]       // zero is no setting
    [InlineData(0.05, 0.01, null, 0.01, 0.05)]
    [InlineData(0.01, 0.005, 0.002, 0.005, 0.002)]
    public void TheLimitsAreTheSearchsUnlessASettingIsTighter(double search, double? precursor, double? protein,
        double expectedPrecursor, double expectedProtein)
    {
        var limits = OrionResultReader.Limits(search, new ImportOptions { PrecursorQ = precursor, ProteinQ = protein });

        Assert.Equal((expectedPrecursor, expectedProtein), limits);
        Assert.Equal((search, search), OrionResultReader.Limits(search, null));
    }
}
