using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Orion;

/// <summary>
/// The protein coverage of an Orion project: the peptides come from the .orn through Orion's reader (the rows the data
/// counts), the sequence from the search database the result carried; a project folder that was moved keeps that
/// database, found beside the project in its imports folder.
/// </summary>
public sealed class OrionCoverageTests : IDisposable
{
    private readonly ScratchFolder _scratch = TestData.Scratch("orioncoverage");

    public void Dispose() => _scratch.Dispose();

    /// <summary>A project in <paramref name="name"/> with the fixture in its imports folder and the search database it carries.</summary>
    private async Task<(string Project, string Orn)> ProjectAsync(string name)
    {
        string folder = Path.Combine(_scratch.Path, name);
        Directory.CreateDirectory(Path.Combine(folder, "imports"));
        string project = Path.Combine(folder, "project.db");
        await new ProjectDatabaseService(project).CreateProjectAsync(name, "");
        string orn = Path.Combine(folder, "imports", "cells.orn");
        OrnFixture.Write(orn);
        Assert.Equal(EmbeddedFastaResult.Imported, (await EmbeddedFasta.ImportAsync(project, orn)).Result);
        SqlitePools.Release(project);
        return (project, orn);
    }

    // Group A's sequence is 49 residues; its counted peptides AEFVLTGHK, LSDQWNPER and VTYEGSAIR cover residues 2 to 28.
    private const double GroupACoverage = 27 * 100.0 / 49;

    [Fact]
    public async Task AProteinsCoverageComesFromTheOrionResultAndItsSearchDatabase()
    {
        var (project, orn) = await ProjectAsync("coverage");
        string fasta = await new ProjectDatabaseService(project).GetFastaPathAsync();
        SqlitePools.Release(project);
        var coverage = new ProteinCoverageService();

        var all = await coverage.ComputeCoverageAsync(fasta, [orn], OrnFixture.GroupA, OrnFixture.GroupA, null);
        var thirdRun = await coverage.ComputeCoverageAsync(fasta, [orn], OrnFixture.GroupA, OrnFixture.GroupA, [OrnFixture.Run3]);
        var peptides = await coverage.GetPeptidesFromParquetAsync([orn], OrnFixture.GroupA, null);

        Assert.Equal(49, all!.SequenceLength);
        Assert.Equal(GroupACoverage, all.CoveragePercent, 9);
        Assert.Equal(["AEFVLTGHK", "LSDQWNPER", "VTYEGSAIR"], peptides.Keys.Order(StringComparer.Ordinal));
        // AEFVLTGHK in runs 1 and 2 (1000 and 1100), LSDQWNPER in runs 1 and 3 (2000 and 1200), VTYEGSAIR in run 2 (900).
        Assert.Equal((2100.0, 2), peptides["AEFVLTGHK"]);
        Assert.Equal((3200.0, 2), peptides["LSDQWNPER"]);
        Assert.Equal((900.0, 1), peptides["VTYEGSAIR"]);
        Assert.Equal(9 * 100.0 / 49, thirdRun!.CoveragePercent, 9);   // run 3 has LSDQWNPER alone
    }

    [Fact]
    public async Task AMovedProjectFindsItsSearchDatabaseInItsImportsFolder()
    {
        var (project, _) = await ProjectAsync("before");
        string recorded = await new ProjectDatabaseService(project).GetSettingAsync("fasta_path", "");
        SqlitePools.Release(project);
        string moved = Path.Combine(_scratch.Path, "after");
        Directory.Move(Path.GetDirectoryName(project)!, moved);
        string movedProject = Path.Combine(moved, "project.db");

        string found = await new ProjectDatabaseService(movedProject).GetFastaPathAsync();
        var coverage = await new ProteinCoverageService().ComputeCoverageAsync(found, [Path.Combine(moved, "imports", "cells.orn")],
            OrnFixture.GroupA, OrnFixture.GroupA, null);
        SqlitePools.Release(movedProject);

        Assert.False(File.Exists(recorded));
        Assert.Equal(Path.Combine(moved, "imports", OrnFixture.FastaName), found);
        Assert.Equal(GroupACoverage, coverage!.CoveragePercent, 9);
    }

    [Fact]
    public async Task ARecordedSearchDatabaseThatIsGoneEverywhereIsStillNamed()
    {
        string folder = Path.Combine(_scratch.Path, "gone");
        Directory.CreateDirectory(folder);
        string project = Path.Combine(folder, "project.db");
        await new ProjectDatabaseService(project).CreateProjectAsync("gone", "");
        string picked = Path.Combine(_scratch.Path, "elsewhere", "human.fasta");
        var database = new ProjectDatabaseService(project);
        await database.SetSettingAsync("fasta_path", picked);

        Assert.Equal(picked, await database.GetFastaPathAsync());              // the open names the file that is missing
        await database.SetSettingAsync("fasta_path", "");
        Assert.Equal("", await database.GetFastaPathAsync());
        SqlitePools.Release(project);
    }
}
