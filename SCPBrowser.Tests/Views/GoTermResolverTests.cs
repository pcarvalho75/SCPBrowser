using BioTessera.GO;
using SCPBrowser.Services;
using SCPBrowser.Tests.Classification;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.State;

namespace SCPBrowser.Tests.Views;

/// <summary>
/// A GO database that cannot be read is said, not taken for one without terms, and is read again once it can be. The
/// database's setting is process-wide, so this runs with the other tests that change it.
/// </summary>
[Collection(TimingLogCollection.Name)]
public sealed class GoTermResolverTests : IDisposable
{
    private readonly string _folder = TestData.NewScratchFolder("goterms");
    private readonly string? _goDatabaseBefore = Environment.GetEnvironmentVariable("BIOTESSERA_GO_DB");
    private string GoDatabasePath => Path.Combine(_folder, "go-database.db");

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("BIOTESSERA_GO_DB", _goDatabaseBefore);
        SqlitePools.ReleaseFolder(_folder);
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private void WriteOneGene()
    {
        using var go = new GoDatabase(GoDatabasePath);
        go.InsertGoTerm(2, "process", 0, false);
        go.InsertSpecies(9606, "Human");
        go.InsertGeneAnnotation(9606, TestProjects.Gene(0), 2);
    }

    [Fact]
    public void ADatabaseThatIsNotThereIsSaidAndIsReadOnceItIs()
    {
        Environment.SetEnvironmentVariable("BIOTESSERA_GO_DB", GoDatabasePath);
        var protein = new BioTessera.Core.Models.Protein { GeneName = TestProjects.Gene(0), GoTerms = ["GO:0000009"] };
        var resolver = new GoTermResolver();

        var missing = Assert.Throws<FileNotFoundException>(() => resolver.ResolveGoTerms([protein], 9606));
        Assert.Contains("GO database was not found", missing.Message);
        Assert.Contains(GoDatabasePath, missing.Message);
        Assert.Equal(["GO:0000009"], protein.GoTerms);
        Assert.False(resolver.IsCurrentFor(9606));

        WriteOneGene();
        resolver.ResolveGoTerms([protein], 9606);
        Assert.Equal(["GO:0000002"], protein.GoTerms);
    }

    [Fact]
    public void ADatabaseThatCannotBeReadThrowsAndIsReadOnceItCan()
    {
        Environment.SetEnvironmentVariable("BIOTESSERA_GO_DB", GoDatabasePath);
        File.WriteAllText(GoDatabasePath, "not a database, and long enough that SQLite reads a header and refuses it as one".PadRight(4096, '.'));
        var protein = new BioTessera.Core.Models.Protein { GeneName = TestProjects.Gene(0), GoTerms = ["GO:0000009"] };
        var resolver = new GoTermResolver();

        Assert.ThrowsAny<Exception>(() => resolver.ResolveGoTerms([protein], 9606));
        Assert.Equal(["GO:0000009"], protein.GoTerms);
        Assert.False(resolver.IsCurrentFor(9606));

        SqlitePools.Release(GoDatabasePath);
        File.Delete(GoDatabasePath);
        WriteOneGene();
        resolver.ResolveGoTerms([protein], 9606);
        Assert.Equal(["GO:0000002"], protein.GoTerms);
    }
}
