using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Orion;

/// <summary>
/// An Orion result keeps, for each run, the protein groups that run identified a shared sequence under, as a DIA-NN
/// report does: in the fixture TDLAGNEVYK is identified under group B in run 1 and under groups B and C in run 2 only,
/// so run 2 records both groups, run 1 records B alone, and run 3, which has no such sequence, keeps no record of its own.
/// </summary>
public sealed class OrionPeptideGroupsTests
{
    private const string Shared = "TDLAGNEVYK";

    private static string Groups(ProteomicsData data, string run, string peptide) =>
        data.PeptideProteinGroupsPerFile[run].TryGetValue(peptide, out var groups) ? string.Join("|", groups.Order(StringComparer.Ordinal)) : "none";

    [Fact]
    public void ASharedSequencesGroupsAreRecordedForTheRunThatHasThem()
    {
        using var scratch = TestData.Scratch("oriongroups");
        string path = Path.Combine(scratch.Path, "cells.orn");
        OrnFixture.Write(path);

        var data = OrionResultReader.Read(path);

        string both = OrnFixture.GroupB + "|" + OrnFixture.GroupC;
        Assert.Equal(both, Groups(data, OrnFixture.Run2, Shared));
        Assert.Equal(both, string.Join("|", data.PeptideProteinGroupsPerFile[OrnFixture.Run2].Own![Shared].Order(StringComparer.Ordinal)));
        Assert.Equal(OrnFixture.GroupB, Groups(data, OrnFixture.Run1, Shared));
        Assert.Equal([OrnFixture.GroupB], data.PeptideProteinGroupsPerFile[OrnFixture.Run1].Own![Shared]);
        Assert.Null(data.PeptideProteinGroupsPerFile[OrnFixture.Run3].Own);
        Assert.DoesNotContain(Shared, data.PeptidesPerFile[OrnFixture.Run3]);
        // The report-wide map holds both groups, one object shared by every run.
        Assert.Same(data.PeptideProteinGroupsPerFile[OrnFixture.Run1].Report, data.PeptideProteinGroupsPerFile[OrnFixture.Run3].Report);
        Assert.Equal(both, string.Join("|", data.PeptideProteinGroupsPerFile[OrnFixture.Run3].Report[Shared].Order(StringComparer.Ordinal)));
    }
}
