using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Orion;

/// <summary>
/// Identifications Parallax added to a run: counted per run when the result records provenance, kept by default, and,
/// with "Exclude IDs added by Parallax", left out before every count, so a group seen in a run only through an added
/// identification leaves that run. A result without provenance has no such choice: the option changes nothing.
/// In the fixture, run 3 has one added row, LSDQWNPER, the only evidence of group A there.
/// </summary>
public sealed class ParallaxTests : IDisposable
{
    private readonly ScratchFolder _scratch = TestData.Scratch("parallax");

    public void Dispose() => _scratch.Dispose();

    private string Write(string name, Action<string> write)
    {
        string path = Path.Combine(_scratch.Path, name);
        write(path);
        return path;
    }

    private static readonly ImportOptions Exclude = new() { ExcludeParallaxAdded = true };

    [Fact]
    public void AddedIdentificationsAreCountedPerRunAndIncludedByDefault()
    {
        string orn = Write("cells.orn", p => OrnFixture.Write(p));

        var data = OrionResultReader.Read(orn);

        Assert.NotEmpty(data.ParallaxAddedPerFile);
        Assert.Equal([(OrnFixture.Run1, 0), (OrnFixture.Run2, 0), (OrnFixture.Run3, 1)],
            data.ParallaxAddedPerFile.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => (kv.Key, kv.Value)));
        Assert.Empty(data.ParallaxExcludedRuns);
        Assert.Equal("1 ID added by Parallax (included)", data.DescribeParallax());
        Assert.Contains("LSDQWNPER", data.PeptidesPerFile[OrnFixture.Run3]);
        Assert.Contains(OrnFixture.GroupA, data.ProteinsPerFile[OrnFixture.Run3]);
        Assert.True(data.ProteinQuantMatrix[OrnFixture.GroupA].ContainsKey(OrnFixture.Run3));
    }

    [Fact]
    public void ExcludingThemDropsTheCountsByExactlyTheAddedRowAndTheGroupSeenOnlyThroughIt()
    {
        string orn = Write("cells.orn", p => OrnFixture.Write(p));

        var kept = OrionResultReader.Read(orn);
        var excluded = OrionResultReader.Read(orn, Exclude);

        Assert.Equal(kept.PeptideCountPerFile[OrnFixture.Run3] - 1, excluded.PeptideCountPerFile[OrnFixture.Run3]);
        Assert.Equal(kept.ProteinCountPerFile[OrnFixture.Run3] - 1, excluded.ProteinCountPerFile[OrnFixture.Run3]);
        Assert.DoesNotContain("LSDQWNPER", excluded.PeptidesPerFile[OrnFixture.Run3]);
        Assert.DoesNotContain(OrnFixture.GroupA, excluded.ProteinsPerFile[OrnFixture.Run3]);
        Assert.False(excluded.ProteinQuantMatrix[OrnFixture.GroupA].ContainsKey(OrnFixture.Run3));
        Assert.Equal(kept.ProteinQuantMatrix[OrnFixture.GroupA].Where(c => c.Key != OrnFixture.Run3),
            excluded.ProteinQuantMatrix[OrnFixture.GroupA]);                       // the other runs keep A's values
        foreach (string run in new[] { OrnFixture.Run1, OrnFixture.Run2 })
        {
            Assert.Equal(kept.PeptidesPerFile[run], excluded.PeptidesPerFile[run]);
            Assert.Equal(kept.ProteinsPerFile[run], excluded.ProteinsPerFile[run]);
            Assert.Equal(kept.TotalIonCurrentPerFile[run], excluded.TotalIonCurrentPerFile[run]);
        }
        Assert.Equal(kept.TotalIonCurrentPerFile[OrnFixture.Run3] - 1200, excluded.TotalIonCurrentPerFile[OrnFixture.Run3]);
        // Still counted, and said to be left out.
        Assert.Equal(1, excluded.ParallaxAddedPerFile[OrnFixture.Run3]);
        Assert.Equal(OrnFixture.Runs, excluded.ParallaxExcludedRuns.Order(StringComparer.Ordinal));
        Assert.Equal("1 ID added by Parallax (excluded)", excluded.DescribeParallax());
    }

    [Fact]
    public void ARunTheProjectDoesNotRegisterTakesItsParallaxCountAlong()
    {
        string orn = Write("cells.orn", p => OrnFixture.Write(p));
        var data = OrionResultReader.Read(orn, Exclude);

        RegisteredRuns.KeepOnly(data, new HashSet<string>([OrnFixture.Run1, OrnFixture.Run2], StringComparer.Ordinal));

        Assert.Equal([OrnFixture.Run1, OrnFixture.Run2], data.ParallaxAddedPerFile.Keys.Order(StringComparer.Ordinal));
        Assert.Equal([OrnFixture.Run1, OrnFixture.Run2], data.ParallaxExcludedRuns.Order(StringComparer.Ordinal));
        Assert.Equal("0 IDs added by Parallax (excluded)", data.DescribeParallax());
    }

    [Fact]
    public void AResultWithoutProvenanceHasNoChoiceAndTheOptionChangesNothing()
    {
        string twin = Write("twin.orn", OrnFixture.WriteTwin);

        var plain = OrionResultReader.Read(twin);
        var asked = OrionResultReader.Read(twin, Exclude);

        Assert.False(OrionResultReader.Describe(twin).HasProvenance);
        Assert.Empty(plain.ParallaxAddedPerFile);
        Assert.Empty(plain.ParallaxAddedPerFile);
        Assert.Empty(asked.ParallaxAddedPerFile);
        Assert.Empty(asked.ParallaxExcludedRuns);
        Assert.Equal("", asked.DescribeParallax());
        foreach (string run in OrnFixture.Runs)
        {
            Assert.Equal(plain.PeptidesPerFile[run], asked.PeptidesPerFile[run]);
            Assert.Equal(plain.ProteinsPerFile[run], asked.ProteinsPerFile[run]);
            Assert.Equal(plain.TotalIonCurrentPerFile[run], asked.TotalIonCurrentPerFile[run]);
        }
        Assert.Contains("LSDQWNPER", plain.PeptidesPerFile[OrnFixture.Run3]);   // the row is there, just not marked
    }

    [Fact]
    public async Task AnImportsChoiceIsKeptByTheWriteAndTheReopenAndMergedAcrossFiles()
    {
        // The import records the choice; a load that knows the project reads the file with it.
        string folder = Path.Combine(_scratch.Path, "project");
        Directory.CreateDirectory(Path.Combine(folder, "imports"));
        string project = Path.Combine(folder, "project.db");
        await new ProjectDatabaseService(project).CreateProjectAsync("parallax", "");
        int plate = await new PlateService(project).CreatePlateAsync(new PlateInfo { PlateName = "Plate 1" });
        string orn = Path.Combine(folder, "imports", "cells.orn");
        OrnFixture.Write(orn);
        var service = new ParquetDataService(project);
        await service.WriteImportAsync(new ParquetImportInfo
            {
                PlateId = plate, FileName = "cells.orn", FileHash = "h", ImportTimestamp = DateTime.Now, ColumnMappingJson = "{}",
                Engine = SearchEngines.Orion, ImportOptionsJson = Exclude.ToJson(),
            },
            OrnFixture.Runs.Select(run => new RawFileInfo { RawFileName = run, PlateId = plate }).ToList(), orn, replacedImportId: null);

        var reopened = await service.LoadMultipleParquetFilesAsync([orn], ColumnMapping.CreateDiannDefault());
        SqlitePools.Release(project);

        Assert.True(ImportOptions.FromJson((await service.GetImportRecordsAsync()).Single().ImportOptionsJson)!.ExcludeParallaxAdded);
        Assert.Equal("1 ID added by Parallax (excluded)", reopened.DescribeParallax());
        Assert.DoesNotContain(OrnFixture.GroupA, reopened.ProteinsPerFile[OrnFixture.Run3]);
        SqlitePools.Release(project);
    }
}
