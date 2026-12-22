using System.Reflection;
using Microsoft.Data.Sqlite;
using SCPBrowser.Controls;
using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.Load;
using SCPBrowser.Tests.State;

namespace SCPBrowser.Tests.Classification;

/// <summary>
/// The profile classifier and the marker panels read one input: the protein groups the project marks as contaminants
/// are left out of both. Applying another contaminant list makes the stored labels stale: they are not served again.
/// </summary>
public sealed class ContaminantInputTests
{
    private static readonly string[] Contaminants = ["P0000", "P0003", "P0007", "P0012", "P0021"];

    private static async Task<(string Path, ProteomicsData Data)> ProjectAsync(string method = "Standard")
    {
        var data = TestProjects.ClassData(classes: 3, cellsPerClass: 8, genes: 150, seed: 61);
        string path = await TestProjects.CreateWithReferenceAsync(
            TestProjects.Reference(Enumerable.Range(0, 150).Select(TestProjects.Gene).ToList(), ["C0", "C1", "C2"]));
        await TestProjects.AddRunsAsync(path, data.RawFileNames, method);
        return (path, data);
    }

    private static async Task ApplyAsync(string path, IEnumerable<string> contaminants)
    {
        var db = new ProjectDatabaseService(path);
        await db.EnsureProteinContaminantsTableExistsAsync();
        await db.SaveContaminantsAsync(new HashSet<string>(contaminants, StringComparer.OrdinalIgnoreCase));
        SqlitePools.Release(path);
    }

    private static async Task<(bool Classified, Dictionary<string, CellTypePredictionResult> Labels)> ClassifyAsync(
        string path, ProteomicsData data, CellTypeClassificationManager? manager = null, bool force = false)
    {
        if (manager == null)
        {
            manager = new CellTypeClassificationManager();
            await manager.LoadDatabaseAsync(path);
        }
        var messages = new List<string>();
        var labels = await manager.GetOrComputePredictionsAsync(data, path, importId: 1, new Recorder(messages), forceRecompute: force);
        SqlitePools.Release(path);
        return (messages.Contains("Computing cell type predictions..."), labels);
    }

    private sealed class Recorder(List<string> messages) : IProgressReporter
    {
        public void ReportMessage(string message) { lock (messages) messages.Add(message); }
        public void ReportProgress(string progressDetail) { }
    }

    [Fact]
    public async Task AContaminantIsLeftOutOfTheProfileInput()
    {
        // The Profile method correlates every shared gene, so leaving five out moves every score.
        var (path, data) = await ProjectAsync(ClassifierMethods.Profile);
        await ApplyAsync(path, Contaminants);
        var (withList, _) = await ProjectAsync(ClassifierMethods.Profile);
        var without = CellTypeClassificationManager.WithoutProteinGroups(data, new HashSet<string>(Contaminants, StringComparer.OrdinalIgnoreCase));
        Assert.NotSame(data, without);

        var flagged = (await ClassifyAsync(path, data, force: true)).Labels;
        var removed = (await ClassifyAsync(withList, without, force: true)).Labels;

        // Classifying the data with the contaminants flagged gives exactly what classifying it without them gives.
        Assert.Equal(removed.Keys.Order(), flagged.Keys.Order());
        foreach (var (run, expected) in removed)
        {
            Assert.Equal(expected.TopCellType, flagged[run].TopCellType);
            foreach (var (cls, score) in expected.Scores)
                Assert.Equal(score.CompositeScore, flagged[run].Scores[cls].CompositeScore);
        }
        Assert.All(Contaminants, c => Assert.Contains(c, data.ProteinQuantMatrix.Keys));   // the data itself is not changed
    }

    [Fact]
    public async Task TheDiagnosticsExportReadsTheSameInputAsTheClassification()
    {
        var (path, data) = await ProjectAsync();
        await ApplyAsync(path, Contaminants);
        var manager = new CellTypeClassificationManager();
        await manager.LoadDatabaseAsync(path);
        var labels = await manager.GetOrComputePredictionsAsync(data, path, importId: 1, forceRecompute: true);
        string file = Path.Combine(TestData.NewScratchFolder("contaminantexport"), "diagnostics.tsv");
        await manager.ExportClassificationDiagnosticsAsync(file, labels, data, null, path);
        SqlitePools.Release(path);

        var lines = File.ReadAllLines(file);
        var header = lines[0].Split('\t');
        int detected = Array.IndexOf(header, "ProteinsDetected");
        foreach (var line in lines.Skip(1).Where(l => l.Length > 0))
        {
            var fields = line.Split('\t');
            string run = fields[0];
            int expected = data.ProteinQuantMatrix.Count(kv => !Contaminants.Contains(kv.Key)
                                                               && kv.Value.TryGetValue(run, out double v) && v > 0);
            Assert.Equal(expected.ToString(System.Globalization.CultureInfo.InvariantCulture), fields[detected]);
        }
    }

    [Fact]
    public async Task AfterAnotherListTheStoredLabelsSayTheyWereMadeBeforeIt()
    {
        var (path, data) = await ProjectAsync();
        await ClassifyAsync(path, data, force: true);
        Assert.False((await ClassifyAsync(path, data)).Classified, "the same input was not served");

        await ApplyAsync(path, Contaminants);
        await new ProjectDatabaseService(path).SetSettingAsync(ClassificationSettingsStore.ReclassifyPendingSetting, "True");

        var (classified, labels) = await ClassifyAsync(path, data);
        Assert.False(classified);
        Assert.All(labels.Values, call => Assert.Equal("before the project's contaminants or negative controls were changed", call.MadeOtherwise));
    }

    [Fact]
    public async Task AfterAnotherListTheCachedLabelsAreNotGivenAsCurrent()
    {
        var (path, data) = await ProjectAsync();
        var manager = new CellTypeClassificationManager();
        await manager.LoadDatabaseAsync(path);
        await ClassifyAsync(path, data, manager, force: true);

        await ApplyAsync(path, Contaminants);

        Assert.All((await ClassifyAsync(path, data, manager)).Labels.Values, call => Assert.NotNull(call.MadeOtherwise));
    }

    [Fact]
    public async Task AContaminantIsLeftOutOfTheMarkerInputFromTheSameList()
    {
        string path = Path.Combine(TestData.NewScratchFolder("markercontaminant"), "project.db");
        await new ProjectDatabaseService(path).CreateProjectAsync("marker test", "");
        var runs = Enumerable.Range(0, 6).Select(r => $"run{r:D2}").ToList();
        await TestProjects.AddRunsAsync(path, runs, MarkerClassificationService.MarkerScorerMethod);
        using (var connection = new SqliteConnection($"Data Source={path};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            // Every run expresses the four Alpha markers (P0000 to P0003) and two background proteins.
            command.CommandText = @"
                INSERT INTO protein_annotations (accession, gene_name) VALUES
                    ('P0000', 'GENE0000'), ('P0001', 'GENE0001'), ('P0002', 'GENE0002'), ('P0003', 'GENE0003'),
                    ('P0010', 'GENE0010'), ('P0011', 'GENE0011');
                INSERT INTO protein_quant_summary (protein_id, raw_file_id, median_intensity)
                    SELECT p.accession, r.raw_file_id, CASE WHEN p.accession < 'P0010' THEN 1000.0 ELSE 100.0 END
                    FROM protein_annotations p CROSS JOIN raw_files r;";
            command.ExecuteNonQuery();
        }
        var markers = new MarkerClassificationService(path);
        await markers.SaveClassAsync(new MarkerClass { Name = "Alpha", Genes = Enumerable.Range(0, 4).Select(TestProjects.Gene).ToList() });
        var before = await markers.ClassifyAndStoreAsync();
        Assert.Equal(runs.Count, before.GetValueOrDefault("Alpha"));

        // Three of the four markers flagged as contaminants: at most one marker is left, under the default of two.
        await ApplyAsync(path, ["P0000", "P0001", "P0002"]);
        var after = await markers.ClassifyAndStoreAsync();
        SqlitePools.Release(path);

        Assert.Equal(0, after.GetValueOrDefault("Alpha"));
    }
}

/// <summary>
/// Applying a new contaminant list in the Protein Matrix clears the labels shown, which were made from the earlier
/// input, and the next classification makes them again. Driven in a hidden window; messages are recorded, none shown.
/// </summary>
[Collection(TimingLogCollection.Name)] // serial with the other tests that create the main window
public sealed class ContaminantApplyTests : IDisposable
{
    private readonly string _folder = TestData.NewScratchFolder("contaminantapply");

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static ProteomicsData MainControlData(MainWindow window) =>
        ProjectWindow.Field<MainControl>(window, "MainControlTab").GetCurrentData();

    /// <summary>What ticking <paramref name="protein"/> in the Protein Matrix and pressing Apply Contaminants does.</summary>
    private static async Task ApplyContaminantAsync(MainWindow window, string protein)
    {
        var matrix = ProjectWindow.Field<ProteinMatrixControl>(window, "ProteinMatrixTab");
        typeof(ProteinMatrixControl).GetField("_draftContaminantIds", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(matrix, new HashSet<string>([protein], StringComparer.OrdinalIgnoreCase));
        // When the matrix table is built, Apply reads each row's tick: tick the protein's row as well.
        if (typeof(ProteinMatrixControl).GetField("_fullDataTable", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(matrix) is System.Data.DataTable table)
            foreach (System.Data.DataRow row in table.Rows)
                if ((string)row["Protein Group"] == protein)
                    row["Contaminant"] = true;
        await matrix.ApplyContaminantsAsync();
        Assert.Contains(protein, matrix.ContaminantIds);
    }

    /// <summary>The input Evaluate Classifier and the confidence map classify, and its name.</summary>
    private static Task<(ProteomicsData?, string?)> EvaluationInputAsync(MainWindow window) =>
        (Task<(ProteomicsData?, string?)>)typeof(MainWindow).GetMethod("EvaluationInputAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(window, null)!;

    /// <summary>
    /// With a contaminant applied, Evaluate Classifier reads the input live classification reads: the cells of the
    /// benchmark's cohort without the contaminant, while the data keeps it. The confidence map reads the same input.
    /// </summary>
    [Fact]
    public async Task EvaluateClassifierReadsTheInputWithoutTheAppliedContaminants()
    {
        string project = await LoadProject.CreateTwoPlateProjectAsync(_folder);
        List<string>? cohortRuns = null, inputRuns = null;
        bool inData = false, inInput = true;
        int proteins = 0;
        await Sta.RunAsync(async () =>
        {
            MainWindow window = ProjectWindow.Create();
            try
            {
                await LoadProject.OpenAsync(window, project);
                await ProjectWindow.Field<PeptideTicControl>(window, "PeptideTicTab").WhenChartIdleAsync();
                await ApplyContaminantAsync(window, "P0001");

                var cohort = ((ProteomicsData?, string?))typeof(MainWindow)
                    .GetMethod("EvaluationCohort", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(window, null)!;
                var (input, _) = await EvaluationInputAsync(window);
                cohortRuns = cohort.Item1!.RawFileNames.ToList();
                inputRuns = input!.RawFileNames.ToList();
                inData = MainControlData(window).ProteinQuantMatrix.ContainsKey("P0001") && cohort.Item1.ProteinQuantMatrix.ContainsKey("P0001");
                inInput = input.ProteinQuantMatrix.ContainsKey("P0001");
                proteins = input.ProteinQuantMatrix.Count;
            }
            finally
            {
                window.Close();
            }
        });
        SqlitePools.Release(project);

        Assert.True(inData, "the contaminant should stay in the data");
        Assert.False(inInput, "Evaluate Classifier read the applied contaminant");
        Assert.True(proteins > 0);
        Assert.Equal(cohortRuns, inputRuns);
    }

    [Fact]
    public async Task ApplyingANewContaminantListClearsTheLabelsAndTheNextClassificationMakesThemAgain()
    {
        string project = await LoadProject.CreateTwoPlateProjectAsync(_folder);
        int shownBefore = 0, shownAfterApply = -1, shownAfterAsking = 0;
        string? pending = null;
        await Sta.RunAsync(async () =>
        {
            MainWindow window = ProjectWindow.Create();
            try
            {
                await LoadProject.OpenAsync(window, project);
                await ProjectWindow.Field<PeptideTicControl>(window, "PeptideTicTab").WhenChartIdleAsync();
                var session = ProjectWindow.Field<ProjectSession>(window, "_session");
                Assert.True(await LoadProject.UntilAsync(() => session.Predictions is { Count: > 0 }), "the open classified nothing");
                shownBefore = session.Predictions!.Count;

                await ApplyContaminantAsync(window, "P0001");
                Assert.True(await LoadProject.UntilAsync(() => session.Predictions is null or { Count: 0 }), "the labels made from the earlier input are still shown");
                shownAfterApply = session.Predictions?.Count ?? 0;
                pending = await new ProjectDatabaseService(project).GetSettingAsync("negctrl.ReclassifyPending");

                // Colouring by Cell Type asks for labels again: they are classified from the new input.
                await ProjectWindow.RunActionAsync(window, new ScriptAction { Do = "setColour", Mode = "BioCondition" });
                await ProjectWindow.RunActionAsync(window, new ScriptAction { Do = "setColour", Mode = "CellType" });
                Assert.True(await LoadProject.UntilAsync(() => session.Predictions is { Count: > 0 }), "Cell Type colouring classified nothing");
                shownAfterAsking = session.Predictions!.Count;
            }
            finally
            {
                window.Close();
            }
        });
        SqlitePools.Release(project);

        Assert.Equal(LoadProject.Runs, shownBefore);
        Assert.Equal(0, shownAfterApply);
        Assert.Equal("True", pending);
        Assert.Equal(LoadProject.Runs, shownAfterAsking);
    }
}
