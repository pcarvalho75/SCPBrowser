using Microsoft.Data.Sqlite;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Classification;

/// <summary>
/// Writing a reference into a project changes the reference tables only: it does not rewrite the whole project file
/// (which can hold hundreds of megabytes of cell images), and the stored reference is the one written.
/// </summary>
public class ReferenceWriteTests
{
    private static ParsedTranscriptomicData Parsed(int genes)
    {
        var db = TestProjects.Reference(Enumerable.Range(0, genes).Select(TestProjects.Gene).ToList());
        return new ParsedTranscriptomicData
        {
            CellTypeProfiles = db.CellTypeProfiles.Values.ToList(),
            CellTypeMetadata = db.CellTypeMetadata.Values.ToList(),
        };
    }

    private static async Task<long> PragmaAsync(string path, string pragma)
    {
        using var connection = new SqliteConnection($"Data Source={path};Mode=ReadOnly");
        await connection.OpenAsync();
        using var command = connection.CreateCommand();
        command.CommandText = $"PRAGMA {pragma}";
        return (long)(await command.ExecuteScalarAsync())!;
    }

    [Fact]
    public async Task ReplacingAReferenceDoesNotRewriteTheWholeProjectFile()
    {
        string path = Path.Combine(TestData.NewScratchFolder("reference-write"), "project.db");
        await new ProjectDatabaseService(path).CreateProjectAsync("test project", "");
        var service = new ReferenceDataService();
        await service.WriteTranscriptomicDataAsync(path, Parsed(genes: 5000));

        await service.WriteTranscriptomicDataAsync(path, Parsed(genes: 50), clearExistingData: true);
        SqliteConnection.ClearAllPools();

        // The pages the larger reference used are kept for reuse. A rewrite of the whole file (VACUUM) would have
        // squeezed them out, at a cost that grows with everything else the project holds.
        Assert.True(await PragmaAsync(path, "freelist_count") > 0, "the project file was rewritten as a whole");

        var loaded = await service.LoadTranscriptomicDataAsync(path);
        Assert.Equal(2, loaded!.CellTypeProfiles.Count);
        Assert.All(loaded.CellTypeProfiles.Values, p => Assert.Equal(50, p.MedianExpression.Count));
    }
}
