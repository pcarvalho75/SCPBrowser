using Microsoft.Data.Sqlite;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Classification;

/// <summary>
/// A reference is only ever used for the project it was loaded from. A load that fails leaves no reference loaded,
/// never the previous project's, and classifying then says why in plain words. A reference loaded for one project is
/// refused for another, by the classification and by the two exports that read it.
/// </summary>
public sealed class ReferenceLoadFailureTests
{
    private const int Runs = 12, Genes = 60;

    /// <summary>A project with a two-class reference and <see cref="Runs"/> registered runs, and its data.</summary>
    private static async Task<(string Path, ProteomicsData Data)> ProjectAsync()
    {
        var features = Enumerable.Range(0, Genes).Select(TestProjects.Gene).ToList();
        string path = await TestProjects.CreateWithReferenceAsync(TestProjects.Reference(features));
        var data = TestProjects.GeneData(Runs, Genes);
        await TestProjects.AddRunsAsync(path, data.RawFileNames, "Standard");
        return (path, data);
    }

    /// <summary>Breaks the project's stored reference so that reading it fails, as a damaged file would.</summary>
    private static void BreakReference(string path)
    {
        using var connection = new SqliteConnection($"Data Source={path};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "DROP TABLE cell_type_metadata; CREATE TABLE cell_type_metadata (cell_type TEXT);";
        command.ExecuteNonQuery();
    }

    private static int StoredLabels(string path)
    {
        using var connection = new SqliteConnection($"Data Source={path};Mode=ReadOnly;Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM raw_file_cell_type_classifications";
        return Convert.ToInt32(command.ExecuteScalar());
    }

    [Fact]
    public async Task AFailedLoadLeavesNoReferenceAndClassifyingTheNewProjectSaysWhy()
    {
        var (pathA, _) = await ProjectAsync();
        var (pathB, dataB) = await ProjectAsync();
        BreakReference(pathB);

        var manager = new CellTypeClassificationManager();
        await manager.LoadDatabaseAsync(pathA);
        Assert.True(manager.IsLoaded);
        var loadFailure = await Record.ExceptionAsync(() => manager.LoadDatabaseAsync(pathB));
        var classifyFailure = await Record.ExceptionAsync(() => manager.GetOrComputePredictionsAsync(dataB, pathB, importId: 1));
        SqlitePools.Release(pathA, pathB);

        Assert.NotNull(loadFailure);
        Assert.False(manager.IsLoaded);
        Assert.Null(manager.LoadedReferencePath);
        Assert.False(manager.HoldsReferenceOf(pathA));
        var error = Assert.IsType<InvalidOperationException>(classifyFailure);
        Assert.StartsWith("The reference of this project could not be read, so no cell was classified: ", error.Message);
        Assert.Equal(0, StoredLabels(pathB));
    }

    [Fact]
    public async Task AReferenceLoadedForAnotherProjectIsRefusedAndNothingIsStored()
    {
        var (pathA, _) = await ProjectAsync();
        var (pathB, dataB) = await ProjectAsync();

        var manager = new CellTypeClassificationManager();
        await manager.LoadDatabaseAsync(pathA);
        var failure = await Record.ExceptionAsync(() => manager.GetOrComputePredictionsAsync(dataB, pathB, importId: 1, forceRecompute: true));
        SqlitePools.Release(pathA, pathB);

        var error = Assert.IsType<InvalidOperationException>(failure);
        Assert.StartsWith("The loaded reference belongs to another project.", error.Message);
        Assert.Equal(0, StoredLabels(pathB));
    }

    [Fact]
    public async Task TheExportsRefuseAnotherProjectsReferenceAndServeTheirOwn()
    {
        var (pathA, dataA) = await ProjectAsync();
        var (pathB, _) = await ProjectAsync();
        var manager = new CellTypeClassificationManager();
        await manager.LoadDatabaseAsync(pathA);
        var predictions = await manager.GetOrComputePredictionsAsync(dataA, pathA, importId: 1, forceRecompute: true);
        SqlitePools.Release(pathA, pathB);
        string folder = TestData.NewScratchFolder("referenceexports");

        foreach (var export in new Func<string, string, Task>[]
                 {
                     (file, project) => manager.ExportClassificationDiagnosticsAsync(file, predictions, dataA, null, project),
                     (file, project) => manager.ExportGenePresenceByCellTypeAsync(file, predictions, dataA, null, project),
                 })
        {
            string refused = Path.Combine(folder, Guid.NewGuid().ToString("N") + ".tsv");
            var failure = await Record.ExceptionAsync(() => export(refused, pathB));
            Assert.StartsWith("The loaded reference belongs to another project.", Assert.IsType<InvalidOperationException>(failure).Message);
            Assert.False(File.Exists(refused));

            string own = Path.Combine(folder, Guid.NewGuid().ToString("N") + ".tsv");
            await export(own, pathA);
            Assert.True(File.Exists(own));
        }
    }
}
