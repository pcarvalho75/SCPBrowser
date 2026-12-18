using System.Text;
using OrionMS.OrnReading;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Orion;

/// <summary>
/// The search database an Orion result carries comes into a project that has none through the program's own FASTA
/// import; a result without one asks for a FASTA, naming the file and the package's reason; a project that has another
/// search database keeps it and says so.
/// </summary>
public sealed class EmbeddedFastaTests : IDisposable
{
    private readonly ScratchFolder _scratch = TestData.Scratch("embeddedfasta");

    public void Dispose() => _scratch.Dispose();

    private async Task<string> ProjectAsync(string name)
    {
        string folder = Path.Combine(_scratch.Path, name);
        Directory.CreateDirectory(folder);
        string project = Path.Combine(folder, "project.db");
        await new ProjectDatabaseService(project).CreateProjectAsync(name, "");
        return project;
    }

    private string Result(string name, Action<string> write)
    {
        string path = Path.Combine(_scratch.Path, name);
        write(path);
        return path;
    }

    private static async Task<(Dictionary<string, FastaParserService.ProteinAnnotation> Annotations, string FastaPath)> StoredAsync(string project)
    {
        var annotations = await new FastaParserService(project).GetAllAnnotationsAsync();
        string fastaPath = await new ProjectDatabaseService(project).GetSettingAsync("fasta_path", "");
        SqlitePools.Release(project);
        return (annotations, fastaPath);
    }

    [Fact]
    public async Task AProjectWithoutASearchDatabaseGetsTheOneTheResultCarries()
    {
        string project = await ProjectAsync("new");
        string orn = Result("cells.orn", p => OrnFixture.Write(p));

        var outcome = await EmbeddedFasta.ImportAsync(project, orn);
        var (annotations, fastaPath) = await StoredAsync(project);

        string expectedFile = Path.Combine(Path.GetDirectoryName(project)!, "imports", OrnFixture.FastaName);
        Assert.Equal(EmbeddedFastaResult.Imported, outcome.Result);
        Assert.Equal(4, outcome.ProteinCount);
        Assert.Equal(expectedFile, outcome.FastaPath);
        Assert.Equal($"The search database {OrnFixture.FastaName}, carried in cells.orn, was imported: 4 proteins.", outcome.Message);
        Assert.Equal(expectedFile, fastaPath);                                       // the coverage viewer reads it
        Assert.Equal(OrnFixture.FastaText(), File.ReadAllText(expectedFile, Encoding.ASCII));
        Assert.Equal(OrnFixture.FastaProteins.Select(p => p.Accession).Order(), annotations.Keys.Order());
        foreach (var protein in OrnFixture.FastaProteins)
        {
            Assert.Equal(protein.Description, annotations[protein.Accession].ProteinName);
            Assert.Equal(protein.Gene, annotations[protein.Accession].GeneName);
            Assert.Equal(protein.EntryName, annotations[protein.Accession].EntryName);
        }
    }

    [Fact]
    public async Task AResultWithoutItsSearchDatabaseAsksForOneNamingTheFileAndThePackagesReason()
    {
        string project = await ProjectAsync("twin");
        string orn = Result("twin.orn", OrnFixture.WriteTwin);
        string? reason;
        using (var file = OrnFile.Open(orn))
            reason = file.ReadEmbeddedFasta(EmbeddedFasta.MaxBytes).Reason;

        var outcome = await EmbeddedFasta.ImportAsync(project, orn);
        var (annotations, fastaPath) = await StoredAsync(project);

        Assert.Equal(EmbeddedFastaResult.Unavailable, outcome.Result);
        Assert.False(string.IsNullOrWhiteSpace(reason));
        Assert.Equal($"twin.orn does not include the search database (FASTA) it was searched with: {reason}\n\n" +
                     "Protein names and sequence coverage need it. Choose the FASTA file the search used.", outcome.Message);
        Assert.Empty(annotations);
        Assert.Equal("", fastaPath);
        Assert.False(Directory.Exists(Path.Combine(Path.GetDirectoryName(project)!, "imports")));
    }

    [Fact]
    public async Task AProjectWithAnotherSearchDatabaseKeepsItAndSaysSo()
    {
        string project = await ProjectAsync("kept");
        string other = Path.Combine(_scratch.Path, "human.fasta");
        File.WriteAllText(other, ">sp|P04264|K2C1_HUMAN Keratin, type II cytoskeletal 1 OS=Homo sapiens OX=9606 GN=KRT1 PE=1 SV=6\nMSRQFSSRSGYRSGGGFSSGSAGIINYQRR\n");
        await new FastaParserService(project).ImportFastaAsync(other);
        string orn = Result("cells.orn", p => OrnFixture.Write(p));

        var outcome = await EmbeddedFasta.ImportAsync(project, orn);
        var (annotations, fastaPath) = await StoredAsync(project);

        Assert.Equal(EmbeddedFastaResult.KeptExisting, outcome.Result);
        Assert.Equal($"The project keeps its search database, human.fasta. cells.orn was searched with {OrnFixture.FastaName}, " +
                     "which was not imported.", outcome.Message);
        Assert.Equal(["P04264"], annotations.Keys);
        Assert.Equal(other, fastaPath);
        Assert.False(File.Exists(Path.Combine(Path.GetDirectoryName(project)!, "imports", OrnFixture.FastaName)));
    }

    [Fact]
    public async Task TheSameResultImportedAgainLeavesTheProjectsSearchDatabaseAsItIs()
    {
        string project = await ProjectAsync("again");
        string orn = Result("cells.orn", p => OrnFixture.Write(p));
        var first = await EmbeddedFasta.ImportAsync(project, orn);

        var second = await EmbeddedFasta.ImportAsync(project, orn);
        var (annotations, fastaPath) = await StoredAsync(project);

        Assert.Equal(EmbeddedFastaResult.AlreadyThere, second.Result);
        Assert.Null(second.Message);
        Assert.Equal(first.FastaPath, fastaPath);
        Assert.Equal(4, annotations.Count);
    }

    [Fact]
    public async Task AnotherFileOfTheSameNameInTheImportsFolderIsLeftAloneAndTheDatabaseGoesBesideIt()
    {
        string project = await ProjectAsync("beside");
        string imports = Path.Combine(Path.GetDirectoryName(project)!, "imports");
        Directory.CreateDirectory(imports);
        string unrelated = Path.Combine(imports, OrnFixture.FastaName);
        File.WriteAllText(unrelated, "not the embedded database\n");
        string orn = Result("cells.orn", p => OrnFixture.Write(p));

        var outcome = await EmbeddedFasta.ImportAsync(project, orn);
        SqlitePools.Release(project);

        Assert.Equal(EmbeddedFastaResult.Imported, outcome.Result);
        Assert.Equal("not the embedded database\n", File.ReadAllText(unrelated));
        Assert.Equal(imports, Path.GetDirectoryName(outcome.FastaPath));
        Assert.StartsWith("fixture-", Path.GetFileName(outcome.FastaPath));
        Assert.Equal(OrnFixture.FastaText(), File.ReadAllText(outcome.FastaPath!, Encoding.ASCII));
    }

    [Fact]
    public async Task AProjectWithASearchDatabaseKeepsItWhenAResultHasNoEmbeddedDatabase()
    {
        string project = await ProjectAsync("kept-twin");
        string other = Path.Combine(_scratch.Path, "human.fasta");
        File.WriteAllText(other, ">sp|P04264|K2C1_HUMAN Keratin, type II cytoskeletal 1 OS=Homo sapiens OX=9606 GN=KRT1 PE=1 SV=6\nMSRQFSSRSGYRSGGGFSSGSAGIINYQRR\n");
        await new FastaParserService(project).ImportFastaAsync(other);
        string orn = Result("twin.orn", OrnFixture.WriteTwin);

        var outcome = await EmbeddedFasta.ImportAsync(project, orn);
        var (annotations, fastaPath) = await StoredAsync(project);

        Assert.Equal(EmbeddedFastaResult.KeptExisting, outcome.Result);
        Assert.Equal("The project keeps its search database, human.fasta. twin.orn does not include an embedded search database.", outcome.Message);
        Assert.Equal(["P04264"], annotations.Keys);
        Assert.Equal(other, fastaPath);
        Assert.False(Directory.Exists(Path.Combine(Path.GetDirectoryName(project)!, "imports")));
    }

    [Fact]
    public async Task AnotherFileAtTheChecksumFallbackNameIsLeftAloneAndTheDatabaseGetsANewName()
    {
        string project = await ProjectAsync("beside-collision");
        string orn = Result("cells.orn", p => OrnFixture.Write(p));
        string sha;
        using (var file = OrnFile.Open(orn))
            sha = file.ReadEmbeddedFasta(EmbeddedFasta.MaxBytes).Sha256!;

        string imports = Path.Combine(Path.GetDirectoryName(project)!, "imports");
        Directory.CreateDirectory(imports);
        string unrelated1 = Path.Combine(imports, OrnFixture.FastaName);
        string unrelated2 = Path.Combine(imports, $"fixture-{sha[..8]}.fasta");
        File.WriteAllText(unrelated1, "unrelated 1\n");
        File.WriteAllText(unrelated2, "unrelated 2\n");

        var outcome = await EmbeddedFasta.ImportAsync(project, orn);
        SqlitePools.Release(project);

        Assert.Equal(EmbeddedFastaResult.Imported, outcome.Result);
        Assert.Equal("unrelated 1\n", File.ReadAllText(unrelated1));
        Assert.Equal("unrelated 2\n", File.ReadAllText(unrelated2));
        Assert.Equal(Path.Combine(imports, $"fixture-{sha[..8]}-2.fasta"), outcome.FastaPath);
        Assert.Equal(OrnFixture.FastaText(), File.ReadAllText(outcome.FastaPath!, Encoding.ASCII));
    }
}
