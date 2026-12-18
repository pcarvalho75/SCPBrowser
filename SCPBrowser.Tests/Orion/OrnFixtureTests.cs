using System.Text;
using OrionMS.OrnReading;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Orion;

/// <summary>
/// The synthetic Orion results the Orion tests use, read back through Orion's own package: the standard result and
/// its twin open, Identified keeps the rows the fixture means as identifications, one row is added by Parallax, the
/// embedded FASTA holds the four proteins, and a result in another format is refused with the package's message.
/// </summary>
public sealed class OrnFixtureTests
{
    private static readonly string[] Read =
        [OrnColumnCatalog.Names.Run, OrnColumnCatalog.Names.CleanedPeptide, OrnColumnCatalog.Names.ProteinGroup];

    /// <summary>The identified rows as (run, peptide, protein group, provenance), the last null without the column.</summary>
    private static List<(string Run, string Peptide, string Group, string? Provenance)> Identified(OrnFile orn)
    {
        bool provenance = orn.Columns.Any(c => c.Name == OrnColumnCatalog.Provenance.Id);
        string[] columns = provenance ? [.. Read, OrnColumnCatalog.Provenance.Id] : Read;
        var rows = new List<(string, string, string, string?)>();
        foreach (var group in orn.ReadRowGroups(columns, OrnRowMode.Identified, CancellationToken.None))
            for (int i = 0; i < group.StoredRowOrdinals.Length; i++)
                rows.Add((group.Columns[0].Flat.Text(i)!, group.Columns[1].Flat.Text(i)!, group.Columns[2].Flat.Text(i)!,
                    provenance ? group.Columns[3].Flat.Text(i) : null));
        return rows;
    }

    [Fact]
    public void OrnFixture_OpensAndFilters()
    {
        using var scratch = TestData.Scratch("orn-fixture");
        string standard = Path.Combine(scratch.Path, "standard.orn");
        string twin = Path.Combine(scratch.Path, "twin.orn");
        string refused = Path.Combine(scratch.Path, "refused.orn");
        OrnFixture.Write(standard);
        OrnFixture.WriteTwin(twin);
        OrnFixture.WriteRefused(refused);

        using (var orn = OrnFile.Open(standard))
        {
            Assert.Equal(0.01, orn.IdentificationQ);
            Assert.Equal(["Cell_01", "Cell_02", "Cell_03"], orn.Runs.Select(r => r.Name));
            Assert.Equal([7L, 8L, 4L], orn.Runs.Select(r => r.StoredRowCount));

            var identified = Identified(orn);
            Assert.Equal(16, identified.Count);
            Assert.Equal([5, 7, 4], OrnFixture.Runs.Select(run => identified.Count(r => r.Run == run)));
            // The decoy, the row at q 0.03 and the row not admitted are stored but not identified.
            Assert.DoesNotContain(identified, r => r.Peptide is "KHGTLVFEAK" or "WEDLYTPSK" or "NVQDLFEGR");
            // The empty protein group is an identification all the same.
            Assert.Contains(identified, r => r.Peptide == "PLMNEGHTK" && r.Group == "");

            var added = Assert.Single(identified, r => OrnProvenance.IsAddedByParallax(r.Provenance));
            Assert.Equal((OrnFixture.Run3, "LSDQWNPER", OrnFixture.GroupA), (added.Run, added.Peptide, added.Group));
            Assert.Contains(identified, r => r.Provenance == OrnProvenance.FirstPassCarry);

            var fasta = orn.ReadEmbeddedFasta(1 << 20, CancellationToken.None);
            Assert.True(fasta.IsAvailable, fasta.Reason);
            Assert.Equal(OrnFixture.FastaName, fasta.Name);
            string text = Encoding.ASCII.GetString(fasta.Bytes.Span);
            Assert.Equal(OrnFixture.FastaText(), text);
            Assert.Equal(4, text.Split('\n').Count(line => line.StartsWith('>')));
        }

        using (var orn = OrnFile.Open(twin))
        {
            Assert.DoesNotContain(orn.Columns, c => c.Name == OrnColumnCatalog.Provenance.Id);
            var identified = Identified(orn);
            Assert.Equal(16, identified.Count);
            Assert.All(identified, r => Assert.Null(r.Provenance));

            var fasta = orn.ReadEmbeddedFasta(1 << 20, CancellationToken.None);
            Assert.False(fasta.IsAvailable);
            Assert.True(fasta.Bytes.IsEmpty);
            Assert.False(string.IsNullOrWhiteSpace(fasta.Reason));
        }

        var refusal = Assert.Throws<InvalidDataException>(() => OrnFile.Open(refused));
        Assert.Equal("refused.orn has an unsupported result format.", refusal.Message);
    }

    /// <summary>The search's q limit is the fixture's to set, and Identified follows it: at 5% the row at q 0.03 is in.</summary>
    [Fact]
    public void TheIdentificationLimitIsWrittenAndFollowed()
    {
        using var scratch = TestData.Scratch("orn-fixture-limit");
        string path = Path.Combine(scratch.Path, "five-percent.orn");
        OrnFixture.Write(path, new OrnFixture.Options { IdentificationQ = 0.05 });

        using var orn = OrnFile.Open(path);
        Assert.Equal(0.05, orn.IdentificationQ);
        var identified = Identified(orn);
        Assert.Equal(17, identified.Count);
        Assert.Contains(identified, r => r.Peptide == "WEDLYTPSK");
    }
}
