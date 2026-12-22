using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Filters;

/// <summary>
/// The fragment minimum is a rule on identifications: a protein group that keeps one in some run keeps every run Orion lists
/// it in. The Methods text and the guide say what a run's protein count therefore includes, and this is what they say.
/// </summary>
public sealed class FragmentCountTextTests
{
    [Fact]
    public void ARunCountsAGroupWithoutAnIdentificationLeftThereAndTheTextsSayIt()
    {
        string path = Path.Combine(TestData.NewScratchFolder("fragmentcounts"), "cells.orn");
        OrnFixture.Row Row(string run, string peptide, byte fragments) =>
            new(run, peptide, 2, OrnFixture.GroupA, "FXGA", 0.001, 100f, 0.001, 0.001, 500f, EvidenceFragments: fragments);
        OrnFixture.Write(path, new OrnFixture.Options
        {
            Fragments = true, Provenance = false, EmbedFasta = false,
            Rows = [Row(OrnFixture.Run1, "AEFVLTGHK", 6), Row(OrnFixture.Run2, "LSDQWNPER", 1)],
        });
        var options = new ProteinFilterValues(ProteinFilterValues.QOff, 1, 3).WriteTo(new ImportOptions(), SearchEngines.Orion);

        var data = OrionResultReader.Read(path, options);

        // Cell_02 has no identification of the group with 3 fragments; it still counts the group and its quantity, and
        // leaves its peptide and its signal out.
        Assert.Equal((1, 0, 0.0), (data.ProteinCountPerFile[OrnFixture.Run2], data.PeptideCountPerFile[OrnFixture.Run2], data.TotalIonCurrentPerFile[OrnFixture.Run2]));
        Assert.Equal(500, data.ProteinQuantMatrix[OrnFixture.GroupA][OrnFixture.Run2]);

        string methods = Assert.Single(ProteinFilterText.LinesForRuns(data));
        Assert.Contains("is counted, with its quantity, in every run where Orion lists it, also where none of its identifications has the minimum.", methods);
        string guide = string.Join(" ", File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Help", "SCPBrowserHelp.html")).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        Assert.Contains("also in a run where none of its identifications has the minimum", guide);
    }
}
