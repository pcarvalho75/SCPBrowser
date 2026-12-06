using System.Reflection;
using Microsoft.Data.Sqlite;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Classification;

/// <summary>
/// The import of a reference from labelled runs, as the app's command runs it once its dialog has given the runs,
/// keeps the reference's own scale: the held-out cells are stored with the reference and a Profile pass reads every
/// call on that scale. The window is built but never shown or closed (its closing can ask a question), and the class
/// runs alone because building the main window touches the process's settings.
/// </summary>
[Collection(RunsAloneCollection.Name)]
public class ReferenceImportTests
{
    private sealed class Silent : IProgressReporter
    {
        public void ReportMessage(string message) { }
        public void ReportProgress(string progressDetail) { }
    }

    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    [Fact]
    public async Task AReferenceImportedFromRunsKeepsItsHeldOutCellsAndAProfilePassReadsItsScale()
    {
        // The reference holds C0 and C1 only, so cells of C2 are of a class it does not hold.
        var data = TestProjects.ClassData(classes: 3, cellsPerClass: 8, genes: 150, seed: 61);
        var referenceRuns = data.BiologicalConditionPerFile.Where(kv => kv.Value != "C2").ToDictionary(kv => kv.Key, kv => kv.Value);
        string path = Path.Combine(TestData.NewScratchFolder("reference-import"), "project.db");
        await new ProjectDatabaseService(path).CreateProjectAsync("test project", "");
        await TestProjects.AddRunsAsync(path, data.RawFileNames, ClassifierMethods.Profile);

        // What the import command runs after its dialog, on a window whose open project is the scratch project.
        await Sta.RunAsync(async () =>
        {
            var window = new MainWindow();
            var session = typeof(MainWindow).GetField("_session", Private)
                ?? throw new InvalidOperationException("MainWindow._session not found.");
            session.SetValue(window, new ProjectSession(path));
            var build = typeof(MainWindow).GetMethod("BuildReferenceFromRunsAsync", Private)
                ?? throw new InvalidOperationException("MainWindow.BuildReferenceFromRunsAsync not found.");
            await (Task)build.Invoke(window, [data, referenceRuns, path, new Silent()])!;
        });
        SqlitePools.Release(path);

        // The held-out cells are stored with the reference: the ones the scale is made of.
        var expected = ReferenceScale.FromRuns(data, referenceRuns, MarkerEvidenceOptions.Default).Cells;
        var stored = new List<(string run, string cls)>();
        using (var connection = new SqliteConnection($"Data Source={path};Mode=ReadOnly;Pooling=False"))
        {
            await connection.OpenAsync();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT run, cell_type FROM reference_held_out ORDER BY rowid";
            using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync()) stored.Add((reader.GetString(0), reader.GetString(1)));
        }
        Assert.NotEmpty(stored);
        Assert.Equal(expected.Select(c => (c.Run, c.Class)), stored);

        // A Profile pass against it reads every call on that scale: a percentile on every result, the scale's own.
        var manager = new CellTypeClassificationManager();
        await manager.LoadDatabaseAsync(path);
        var predictions = await manager.GetOrComputePredictionsAsync(data, path, importId: 1, forceRecompute: true);
        SqlitePools.Release(path);
        var scale = ReferenceScale.FromRuns(data, referenceRuns, MarkerEvidenceOptions.Default);
        Assert.Equal(data.RawFileNames.Count, predictions.Count);
        foreach (var result in predictions.Values)
        {
            Assert.False(double.IsNaN(result.MarginPercentile));
            Assert.Equal(scale.MarginPercentile(ClassifierMethods.BestClass(result).Class, result.DecisionMargin), result.MarginPercentile);
        }
        Assert.Contains(predictions, kv => kv.Value.TopCellType == CellTypePredictionResult.Unassigned);
    }
}
