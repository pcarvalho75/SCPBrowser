using OrionMS.OrnReading;
using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using Xunit.Abstractions;

namespace SCPBrowser.Tests.Orion;

/// <summary>
/// One cleaned run name for both engines: the folder and the acquisition file's extension a run's name may carry are
/// dropped wherever the name is matched against something outside the project, so "x.raw", "x.d" and "x" reconcile to
/// the same cellenONE cell.
/// </summary>
public sealed class RunNameTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData("x.raw", "x")]
    [InlineData("x.d", "x")]
    [InlineData("x", "x")]
    [InlineData("X.RAW", "X")]
    [InlineData("x.mzML", "x")]
    [InlineData("x.wiff2", "x")]
    [InlineData(@"D:\runs\x.raw", "x")]
    [InlineData("/data/runs/x.d/", "x")]
    [InlineData(" x.d ", "x")]
    [InlineData("20261113 60SPD 500ng K562 5Da 100Hz", "20261113 60SPD 500ng K562 5Da 100Hz")]
    [InlineData("x.d.zip", "x.d.zip")]   // an archive is not an acquisition
    [InlineData("sample.v2", "sample.v2")]
    [InlineData(".raw", ".raw")]
    [InlineData("", "")]
    [InlineData(null, "")]
    public void ARunNameLosesItsFolderAndItsAcquisitionExtension(string? name, string cleaned)
    {
        Assert.Equal(cleaned, RunIdentity.CleanName(name));
    }

    private static IsolatedCell Cell => new() { CellId = 1, DropNo = 14533, TargetWell = "B2" };

    private static CellLinkSuggestion Link(string runName) =>
        CellRunReconciliationService.SuggestByName([Cell], [new RawFileRef { RawFileId = 10, RawFileName = runName }]).Single();

    [Theory]
    [InlineData("plate_B2_1_14533.raw")]
    [InlineData("plate_B2_1_14533.d")]
    [InlineData("plate_B2_1_14533")]
    public void ARunReconcilesToTheSameCellWhateverExtensionItsNameCarries(string runName)
    {
        var link = Link(runName);

        Assert.Equal(10, link.RawFileId);
        Assert.Equal(0.9, link.Confidence);
        Assert.Equal("name", link.Method);
    }

    [Fact]
    public void TheFoldersOfARunsNameAreNoEvidenceAboutItsCell()
    {
        // The folder "A1" named another well, which made the run ambiguous before its name was cleaned.
        var link = Link(@"D:\plates\A1\plate_B2_1_14533.d");

        Assert.Equal(10, link.RawFileId);
        Assert.Equal(0.9, link.Confidence);
    }

    /// <summary>The 30 runs of the Parallax sample are named by their stems: each is its own cleaned name, and no two meet.</summary>
    [BenchmarkFact]
    public void TheThirtyRunsOfTheParallaxSampleAreEachMatchedByTheirCleanedName()
    {
        using var orn = OrnFile.Open(TestData.RequireFile("orion", "r89-p669-balanced-a-30cells.orn"));
        var runs = orn.Runs.Select(r => r.Name).ToList();
        foreach (string run in runs)
            output.WriteLine($"{run} -> {RunIdentity.CleanName(run)}");

        Assert.Equal(30, runs.Count);
        Assert.All(runs, run => Assert.Equal(run, RunIdentity.CleanName(run)));
        Assert.Equal(30, runs.Select(RunIdentity.CleanName).Distinct(RunIdentity.Comparer).Count());
        // Each run, named as a Bruker acquisition folder, is still matched to itself and to no other run.
        foreach (string run in runs)
            Assert.Equal([run], runs.Where(other => RunIdentity.CleanName(run + ".d") == RunIdentity.CleanName(other)));
    }
}
