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
        await service.WriteTranscriptomicDataAsync(path, service.BuildProteomicReference(data, labels), clearExistingData: true);

        var profiles = TestProjects.Reference(Enumerable.Range(0, 120).Select(TestProjects.Gene).ToList(), ["C0", "C1", "C2"]);
        await service.WriteTranscriptomicDataAsync(path, new ParsedTranscriptomicData
        {
            CellTypeProfiles = profiles.CellTypeProfiles.Values.ToList(),
            CellTypeMetadata = profiles.CellTypeMetadata.Values.ToList(),
        }, clearExistingData: false);
        var loaded = await service.LoadTranscriptomicDataAsync(path);
        SqlitePools.Release(path);

        Assert.Null(loaded!.SourceRuns);
        Assert.Null(CellTypeClassificationManager.BuildReferenceScale(loaded, data));
    }

    [Fact]
    public void TheScaleIsTheLeaveOneOutOverTheRecordedRunsAndIsComputedOncePerReference()
    {
        var (data, labels) = Runs();
        var reference = TranscriptomicDatabase.FromParsed(new ReferenceDataService().BuildProteomicReference(data, labels));
        var manager = new CellTypeClassificationManager();

        var scale = manager.ReferenceScaleFor(reference, data);

        var expected = ReferenceScale.FromRuns(data, labels, MarkerEvidenceOptions.Default);
        Assert.NotNull(scale);
        Assert.Equal(expected.Cells, scale!.Cells);
        Assert.Same(scale, manager.ReferenceScaleFor(reference, data));
        var rebuilt = TranscriptomicDatabase.FromParsed(new ReferenceDataService().BuildProteomicReference(data, labels));
        Assert.NotSame(scale, manager.ReferenceScaleFor(rebuilt, data));
    }

    [Fact]
    public void ThereIsNoScaleWhenTheDataLacksARecordedRunOrOnlyOneClassRemains()
    {
        var (data, labels) = Runs();
        var reference = TranscriptomicDatabase.FromParsed(new ReferenceDataService().BuildProteomicReference(data, labels));

        var missing = new ProteomicsData { TotalRawFiles = data.TotalRawFiles - 1 };
        missing.RawFileNames.AddRange(data.RawFileNames.Skip(1));
        Assert.Null(CellTypeClassificationManager.BuildReferenceScale(reference, missing));

        var oneClass = labels.Where(kv => kv.Value == "C0").ToDictionary(kv => kv.Key, kv => kv.Value);
        var single = TranscriptomicDatabase.FromParsed(new ReferenceDataService().BuildProteomicReference(data, oneClass));
        Assert.Null(CellTypeClassificationManager.BuildReferenceScale(single, data));
    }
}
