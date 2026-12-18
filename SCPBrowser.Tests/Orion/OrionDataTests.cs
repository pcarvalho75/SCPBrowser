using OrionMS.OrnReading;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Orion;

/// <summary>
/// The opt-in base of the tests on the real Orion files: without the data folder, or without SCPBROWSER_BENCHMARK=1,
/// they skip with a message that says what to set; with both, the helper finds the five files as the data folder's
/// README lists them, and the package opens the three Orion results.
/// </summary>
public sealed class OrionDataTests
{
    [Fact]
    public void WithoutTheDataFolderOrTheBenchmarkSwitchTheOptInTestsSkipSayingWhatToSet()
    {
        string unset = "Skipped: the environment variable SCPBROWSER_DATA is not set, so the test data folder cannot be found.";

        Assert.Equal(unset + " The real Orion files are in its orion folder.", OrionData.SkipReasonFor(unset, "1"));
        Assert.Equal("Skipped: a test on the real Orion files; set SCPBROWSER_BENCHMARK=1 to run it.", OrionData.SkipReasonFor(null, null));
        Assert.Equal("Skipped: a test on the real Orion files; set SCPBROWSER_BENCHMARK=1 to run it.", OrionData.SkipReasonFor(null, "0"));
        Assert.Null(OrionData.SkipReasonFor(null, "1"));

        // The attributes skip exactly when the helper says so in this process.
        Assert.Equal(OrionData.SkipReason, new OrionDataFactAttribute().Skip);
        Assert.Equal(OrionData.SkipReason, new OrionDataTheoryAttribute().Skip);
    }

    [OrionDataFact]
    public void TheHelperFindsTheFiveFilesAndThePackageOpensTheOrionResults()
    {
        Assert.Equal(5, OrionData.Sizes.Count);
        foreach (var (file, size) in OrionData.Sizes)
            Assert.Equal((file, size), (file, new FileInfo(OrionData.PathOf(file)).Length));

        foreach (string file in new[] { OrionData.Hela, OrionData.K562, OrionData.ThirtyCells })
        {
            using var orn = OrnFile.Open(OrionData.PathOf(file));
            Assert.Equal(0.01, orn.IdentificationQ);
        }
        using var cells = OrnFile.Open(OrionData.PathOf(OrionData.ThirtyCells));
        Assert.Equal(30, cells.Runs.Length);
    }
}
