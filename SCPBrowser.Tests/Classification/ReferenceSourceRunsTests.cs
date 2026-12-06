using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Classification;

/// <summary>
/// A reference built from runs records which runs and classes built it, and the classification manager computes the
/// reference's own scale for the Profile classifier from them, once per reference and data. A reference given as
/// profiles records none and has no such scale.
/// </summary>
public class ReferenceSourceRunsTests
{
    private static (ProteomicsData data, Dictionary<string, string> labels) Runs()
    {
        var data = TestProjects.ClassData(classes: 3, cellsPerClass: 6, genes: 120, seed: 51);
        return (data, data.BiologicalConditionPerFile.ToDictionary(kv => kv.Key, kv => kv.Value));
    }

    private static async Task<string> NewProjectAsync()
    {
        string path = Path.Combine(TestData.NewScratchFolder("source-runs"), "project.db");
        await new ProjectDatabaseService(path).CreateProjectAsync("test project", "");
        return path;
    }

    [Fact]
    public async Task AReferenceBuiltFromRunsRecordsThemAndTheyAreReadBack()
    {
        var (data, labels) = Runs();
        string path = await NewProjectAsync();
        var service = new ReferenceDataService();
        var parsed = service.BuildProteomicReference(data, labels);
        Assert.Equal(labels.OrderBy(kv => kv.Key), parsed.SourceRuns!.OrderBy(kv => kv.Key));

        await service.WriteTranscriptomicDataAsync(path, parsed, clearExistingData: true);
        var loaded = await service.LoadTranscriptomicDataAsync(path);
        SqlitePools.Release(path);

        Assert.Equal(labels.OrderBy(kv => kv.Key), loaded!.SourceRuns!.OrderBy(kv => kv.Key));
    }

    [Fact]
    public async Task AReferenceGivenAsProfilesRecordsNoneAndReplacesTheRecordOfTheOneBefore()
    {
        var (data, labels) = Runs();
        string path = await NewProjectAsync();
        var service = new ReferenceDataService();
        await service.WriteTranscriptomicDataAsync(path, service.BuildProteomicReferenceWithScale(data, labels), clearExistingData: true);

        var profiles = TestProjects.Reference(Enumerable.Range(0, 120).Select(TestProjects.Gene).ToList(), ["C0", "C1", "C2"]);
        await service.WriteTranscriptomicDataAsync(path, new ParsedTranscriptomicData
        {
            CellTypeProfiles = profiles.CellTypeProfiles.Values.ToList(),
            CellTypeMetadata = profiles.CellTypeMetadata.Values.ToList(),
        }, clearExistingData: false);
        var loaded = await service.LoadTranscriptomicDataAsync(path);
        SqlitePools.Release(path);

        Assert.Null(loaded!.SourceRuns);
        Assert.Null(loaded.HeldOutCells);
        Assert.Null(new CellTypeClassificationManager().ReferenceScaleOf(loaded));
    }

    /// <summary>Equal held-out cells, NaN included.</summary>
    private static void SameCells(IReadOnlyList<HeldOutCell> expected, IReadOnlyList<HeldOutCell> actual)
    {
        Assert.Equal(expected.Count, actual.Count);
        for (int i = 0; i < expected.Count; i++)
        {
            Assert.Equal((expected[i].Run, expected[i].Class, expected[i].Call), (actual[i].Run, actual[i].Class, actual[i].Call));
            Assert.Equal(BitConverter.DoubleToInt64Bits(expected[i].Margin), BitConverter.DoubleToInt64Bits(actual[i].Margin));
            Assert.Equal(BitConverter.DoubleToInt64Bits(expected[i].OwnCorrelation), BitConverter.DoubleToInt64Bits(actual[i].OwnCorrelation));
        }
    }

    [Fact]
    public async Task AReferenceBuiltWithItsScaleKeepsTheHeldOutCellsAndTheyAreReadBack()
    {
        var (data, labels) = Runs();
        string path = await NewProjectAsync();
        var service = new ReferenceDataService();
        var parsed = service.BuildProteomicReferenceWithScale(data, labels);
        SameCells(ReferenceScale.FromRuns(data, labels, MarkerEvidenceOptions.Default).Cells, parsed.HeldOutCells!);

        await service.WriteTranscriptomicDataAsync(path, parsed, clearExistingData: true);
        var loaded = await service.LoadTranscriptomicDataAsync(path);
        SameCells(parsed.HeldOutCells!, loaded!.HeldOutCells!);

        // Cleared with the reference.
        await service.ClearTranscriptomicDataAsync(path);
        await service.WriteTranscriptomicDataAsync(path, parsed, clearExistingData: true);
        await service.ClearTranscriptomicDataAsync(path);
        await service.WriteTranscriptomicDataAsync(path, service.BuildProteomicReference(data, labels), clearExistingData: true);
        var withoutScale = await service.LoadTranscriptomicDataAsync(path);
        SqlitePools.Release(path);
        Assert.Null(withoutScale!.HeldOutCells);
    }

    [Fact]
    public void TheManagersScaleComesFromTheKeptCellsOncePerReference()
    {
        var (data, labels) = Runs();
        var reference = TranscriptomicDatabase.FromParsed(new ReferenceDataService().BuildProteomicReferenceWithScale(data, labels));
        var manager = new CellTypeClassificationManager();

        var scale = manager.ReferenceScaleOf(reference);

        Assert.NotNull(scale);
        SameCells(reference.HeldOutCells!, scale!.Cells);
        Assert.Same(scale, manager.ReferenceScaleOf(reference));
        var rebuilt = TranscriptomicDatabase.FromParsed(new ReferenceDataService().BuildProteomicReferenceWithScale(data, labels));
        Assert.NotSame(scale, manager.ReferenceScaleOf(rebuilt));
    }

    [Fact]
    public void AReferenceWithoutKeptCellsOrOfOneClassHasNoScale()
    {
        var (data, labels) = Runs();
        var manager = new CellTypeClassificationManager();
        Assert.Null(manager.ReferenceScaleOf(TranscriptomicDatabase.FromParsed(new ReferenceDataService().BuildProteomicReference(data, labels))));

        var oneClass = labels.Where(kv => kv.Value == "C0").ToDictionary(kv => kv.Key, kv => kv.Value);
        var single = new ReferenceDataService().BuildProteomicReferenceWithScale(data, oneClass);
        Assert.Null(single.HeldOutCells);
        Assert.Null(manager.ReferenceScaleOf(TranscriptomicDatabase.FromParsed(single)));
    }
}
