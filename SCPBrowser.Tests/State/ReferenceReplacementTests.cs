using System.Reflection;
using Microsoft.Data.Sqlite;
using SCPBrowser.Controls;
using SCPBrowser.Services;
using SCPBrowser.Tests.Classification;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.Load;

namespace SCPBrowser.Tests.State;

/// <summary>
/// A reference import replaces the project's reference and its cell-type labels together: the stored labels go in the
/// write of the new reference, a write that fails keeps the old reference with its own labels, and a reference with no
/// cell type is refused before anything changes. In the window, the import stays bound to its project (no other project
/// opens while it writes), and when it ends no copy of the old labels is left in memory: not in the session, the
/// Explorer or the export panel's content.
/// </summary>
[Collection(TimingLogCollection.Name)] // serial with the other tests that open the main window
public sealed class ReferenceReplacementTests : IDisposable
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private readonly string _folder = TestData.NewScratchFolder("referencereplace");

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static long Scalar(string path, string sql)
    {
        using var connection = new SqliteConnection($"Data Source={path};Mode=ReadOnly;Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(command.ExecuteScalar());
    }

    private static void Execute(string path, string sql)
    {
        using var connection = new SqliteConnection($"Data Source={path};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private string Folder(string name) => Directory.CreateDirectory(Path.Combine(_folder, name)).FullName;

    private static IReadOnlyList<string> Features() => Enumerable.Range(0, 40).Select(TestProjects.Gene).ToList();

    private static ParsedTranscriptomicData Parsed(TranscriptomicDatabase reference) => new()
    {
        CellTypeProfiles = reference.CellTypeProfiles.Values.ToList(),
        CellTypeMetadata = reference.CellTypeMetadata.Values.ToList(),
        ExpressionScale = reference.ExpressionScale,
        DetectionScale = reference.DetectionScale,
    };

    /// <summary>A project with reference A/B, six runs and a stored label with its class scores for each run.</summary>
    private static async Task<string> LabelledProjectAsync()
    {
        string path = await TestProjects.CreateWithReferenceAsync(TestProjects.Reference(Features()));
        var runs = Enumerable.Range(0, 6).Select(i => $"run{i}").ToList();
        await TestProjects.AddRunsAsync(path, runs, "Profile");
        var predictions = runs.ToDictionary(r => r, r => new CellTypePredictionResult
        {
            TopCellType = "A",
            Confidence = 0.8,
            ScorerMethod = "Profile",
            Scores = new Dictionary<string, CellTypeScore> { ["A"] = new() { CompositeScore = 0.8 }, ["B"] = new() { CompositeScore = 0.2 } },
        });
        await new CellTypeClassificationService(path).SaveCellTypeClassificationsAsync(predictions, "Profile");
        SqlitePools.Release(path);
        return path;
    }

    [Fact]
    public async Task AReplacedReferenceTakesItsStoredLabelsWithIt()
    {
        string path = await LabelledProjectAsync();
        Assert.Equal(6, Scalar(path, "SELECT COUNT(*) FROM raw_file_cell_type_classifications"));
        Assert.True(Scalar(path, $"SELECT COUNT(*) FROM {CellTypeClassificationService.ClassScoresTable}") > 0);

        await new ReferenceDataService().WriteTranscriptomicDataAsync(path, Parsed(TestProjects.Reference(Features(), ["C", "D"])));
        SqlitePools.Release(path);

        Assert.Equal(0, Scalar(path, "SELECT COUNT(*) FROM raw_file_cell_type_classifications"));
        Assert.Equal(0, Scalar(path, $"SELECT COUNT(*) FROM {CellTypeClassificationService.ClassScoresTable}"));
        Assert.Equal(2, Scalar(path, "SELECT COUNT(*) FROM cell_type_metadata WHERE cell_type IN ('C', 'D')"));
    }

    /// <summary>
    /// A replacement that fails keeps the old reference with its own labels, whether the write fails after the old labels
    /// were deleted (writing the new profiles) or in deleting them: no label of a reference the project no longer has.
    /// </summary>
    [Theory]
    [InlineData("BEFORE INSERT ON cell_type_profiles")]
    [InlineData("BEFORE DELETE ON raw_file_cell_type_classifications")]
    public async Task AFailedReplacementKeepsTheOldReferenceAndItsLabels(string failingStep)
    {
        string path = await LabelledProjectAsync();
        Execute(path, $"CREATE TRIGGER block_step {failingStep} BEGIN SELECT RAISE(ABORT, 'disk full'); END;");

        await Assert.ThrowsAnyAsync<Exception>(() =>
            new ReferenceDataService().WriteTranscriptomicDataAsync(path, Parsed(TestProjects.Reference(Features(), ["C", "D"]))));
        SqlitePools.Release(path);

        Assert.Equal(6, Scalar(path, "SELECT COUNT(*) FROM raw_file_cell_type_classifications"));
        Assert.Equal(2, Scalar(path, "SELECT COUNT(*) FROM cell_type_metadata WHERE cell_type IN ('A', 'B')"));
        Assert.Equal(0, Scalar(path, "SELECT COUNT(*) FROM cell_type_metadata WHERE cell_type IN ('C', 'D')"));
    }

    [Fact]
    public async Task AReferenceWithNoCellTypeIsRefusedAndChangesNothing()
    {
        string path = await LabelledProjectAsync();

        var refused = await Assert.ThrowsAsync<InvalidDataException>(() =>
            new ReferenceDataService().WriteTranscriptomicDataAsync(path, new ParsedTranscriptomicData()));
        SqlitePools.Release(path);

        Assert.Contains("unchanged", refused.Message);
        Assert.Equal(6, Scalar(path, "SELECT COUNT(*) FROM raw_file_cell_type_classifications"));
        Assert.Equal(2, Scalar(path, "SELECT COUNT(*) FROM cell_type_metadata"));
    }

    /// <summary>A .pref reference over the two-plate project's genes with classes C and D.</summary>
    private string Pref()
    {
        var genes = Enumerable.Range(0, LoadProject.Genes).Select(TestProjects.Gene).ToList();
        var lines = new List<string> { "##SECTION:EXPRESSION", "Protein\tC\tD" };
        lines.AddRange(genes.Select((g, i) => $"{g}\t{10 + i % 3}\t{12 - i % 3}"));
        lines.Add("##SECTION:DETECTION");
        lines.Add("Protein\tC\tD");
        lines.AddRange(genes.Select(g => $"{g}\t1\t1"));
        string path = Path.Combine(_folder, "reference.pref");
        File.WriteAllLines(path, lines);
        return path;
    }

    private static Task ImportPrefAsync(MainWindow window, string pref) =>
        (Task)typeof(MainWindow).GetMethod("ImportOmicProfile_FromPref", Private)!.Invoke(window, [pref])!;

    /// <summary>
    /// A labelled project gets a new reference and the offer to classify again is declined: the project stores no label,
    /// and nothing in memory holds one (the session, the Explorer, the export panel's content). The reference loaded is
    /// the new one.
    /// </summary>
    [Fact]
    public async Task ReplacingTheReferenceAndDecliningLeavesNoLabelAnywhere()
    {
        string project = await LoadProject.CreateTwoPlateProjectAsync(Folder("a"));
        string pref = Pref();
        int labelsBefore = 0, sessionAfter = -1, explorerAfter = -1, exportAfter = -1;
        string[] referenceAfter = [];

        await Sta.RunAsync(async () =>
        {
            MainWindow window = ProjectWindow.Create();
            try
            {
                await LoadProject.OpenAsync(window, project);
                var session = ProjectWindow.Field<ProjectSession>(window, "_session");
                var explorer = ProjectWindow.Field<PeptideTicControl>(window, "PeptideTicTab");

                // Labels as the reference browser stores them, handed to the window by the event it raises.
                await LoadProject.StoreMarkerLabelsAsync(project);
                typeof(MainWindow).GetMethod("ProjectBrowserDialog_MarkerCellsClassified", Private)!.Invoke(window, [window, EventArgs.Empty]);
                Assert.True(await LoadProject.UntilAsync(() => (explorer.GetCellTypePredictions()?.Count ?? 0) > 0),
                    "The labels did not reach the Explorer.");
                labelsBefore = session.Predictions?.Count ?? 0;

                typeof(MainWindow).GetField("_reclassifyOfferAnswerForTest", Private)!.SetValue(window, new Func<bool>(() => false));
                await ImportPrefAsync(window, pref);

                sessionAfter = session.Predictions?.Count ?? 0;
                explorerAfter = explorer.GetCellTypePredictions()?.Count ?? 0;
                var content = await (Task<ExportPanelContent>)typeof(MainWindow).GetMethod("ReadExportPanelContentAsync", Private)!.Invoke(window, [])!;
                exportAfter = content.CellTypePredictions?.Count ?? 0;
                var manager = (CellTypeClassificationManager)typeof(MainControl).GetField("_cellTypeClassificationManager", Private)!
                    .GetValue(ProjectWindow.Field<MainControl>(window, "MainControlTab"))!;
                referenceAfter = manager.Database?.CellTypeProfiles.Keys.OrderBy(k => k).ToArray() ?? [];
            }
            finally
            {
                window.Close();
            }
        });
        SqlitePools.Release(project);

        Assert.True(labelsBefore > 0);
        Assert.Equal(0, sessionAfter);
        Assert.Equal(0, explorerAfter);
        Assert.Equal(0, exportAfter);
        Assert.Equal(0, Scalar(project, "SELECT COUNT(*) FROM raw_file_cell_type_classifications"));
        Assert.Equal(["C", "D"], referenceAfter);
    }

    /// <summary>
    /// A replacement whose label delete fails is reported to the user, and the window goes on with the old reference and
    /// its labels, as the project still holds them: what it shows is never a mix of the two references.
    /// </summary>
    [Fact]
    public async Task AFailedReplacementIsReportedAndTheOldReferenceStaysInUse()
    {
        string project = await LoadProject.CreateTwoPlateProjectAsync(Folder("a"));
        await LoadProject.StoreMarkerLabelsAsync(project);
        Execute(project, "CREATE TRIGGER block_step BEFORE DELETE ON raw_file_cell_type_classifications BEGIN SELECT RAISE(ABORT, 'disk full'); END;");
        string pref = Pref();
        var problems = new List<string>();
        int labelsBefore = -1, labelsAfter = -1;
        string[] referenceAfter = [];

        await Sta.RunAsync(async () =>
        {
            MainWindow window = ProjectWindow.Create();
            void OnMessage(AppMessage message) { if (message.IsProblem) problems.Add(message.Caption); }
            try
            {
                await LoadProject.OpenAsync(window, project);
                var explorer = ProjectWindow.Field<PeptideTicControl>(window, "PeptideTicTab");
                typeof(MainWindow).GetMethod("ProjectBrowserDialog_MarkerCellsClassified", Private)!.Invoke(window, [window, EventArgs.Empty]);
                Assert.True(await LoadProject.UntilAsync(() => (explorer.GetCellTypePredictions()?.Count ?? 0) > 0),
                    "The labels did not reach the Explorer.");
                labelsBefore = explorer.GetCellTypePredictions()!.Count;

                AppMessageBox.Recorded += OnMessage;   // raised on this thread, so only this test's messages
                await ImportPrefAsync(window, pref);
                AppMessageBox.Recorded -= OnMessage;

                labelsAfter = explorer.GetCellTypePredictions()?.Count ?? 0;
                var manager = (CellTypeClassificationManager)typeof(MainControl).GetField("_cellTypeClassificationManager", Private)!
                    .GetValue(ProjectWindow.Field<MainControl>(window, "MainControlTab"))!;
                referenceAfter = manager.Database?.CellTypeProfiles.Keys.OrderBy(k => k).ToArray() ?? [];
            }
            finally
            {
                AppMessageBox.Recorded -= OnMessage;
                window.Close();
            }
        });
        SqlitePools.Release(project);

        Assert.Equal(["Import Error"], problems);
        Assert.Equal(labelsBefore, labelsAfter);
        Assert.Equal(["A", "B"], referenceAfter);
        Assert.Equal(LoadProject.Runs, Scalar(project, "SELECT COUNT(*) FROM raw_file_cell_type_classifications"));
        Assert.Equal(2, Scalar(project, "SELECT COUNT(*) FROM cell_type_metadata WHERE cell_type IN ('A', 'B')"));
    }

    /// <summary>
    /// While a reference import writes into project A, opening project B (File > Open Project) is refused with a message,
    /// and B, which has labels of its own, keeps them; A's go with its old reference.
    /// </summary>
    [Fact]
    public async Task WhileAReferenceImportWritesNoOtherProjectOpens()
    {
        string a = await LoadProject.CreateTwoPlateProjectAsync(Folder("a"));
        string b = await LoadProject.CreateTwoPlateProjectAsync(Folder("b"));
        await LoadProject.StoreMarkerLabelsAsync(b);
        long labelsOfB = Scalar(b, "SELECT COUNT(*) FROM raw_file_cell_type_classifications");
        string pref = Pref();
        var titles = new List<string>();
        bool stillOnA = false;

        await Sta.RunAsync(async () =>
        {
            MainWindow window = ProjectWindow.Create();
            void OnMessage(AppMessage message) => titles.Add(message.Caption);
            try
            {
                await LoadProject.OpenAsync(window, a);
                var session = ProjectWindow.Field<ProjectSession>(window, "_session");
                typeof(MainWindow).GetField("_reclassifyOfferAnswerForTest", Private)!.SetValue(window, new Func<bool>(() => false));
                typeof(MainWindow).GetField("_beforeReferenceWriteForTest", Private)!.SetValue(window, new Func<Task>(() =>
                {
                    AppMessageBox.Recorded += OnMessage;   // raised on this thread, so only this test's messages
                    try { return (Task)typeof(MainWindow).GetMethod("OpenProjectAsync", Private)!.Invoke(window, [b])!; }
                    finally { AppMessageBox.Recorded -= OnMessage; }
                }));
                await ImportPrefAsync(window, pref);
                stillOnA = ReferenceEquals(session, ProjectWindow.Field<ProjectSession>(window, "_session"));
            }
            finally
            {
                window.Close();
            }
        });
        SqlitePools.Release(a, b);

        Assert.Equal(["Project Busy"], titles);
        Assert.True(stillOnA);
        Assert.Equal(labelsOfB, Scalar(b, "SELECT COUNT(*) FROM raw_file_cell_type_classifications"));
        Assert.Equal(0, Scalar(a, "SELECT COUNT(*) FROM raw_file_cell_type_classifications"));
        Assert.Equal(2, Scalar(a, "SELECT COUNT(*) FROM cell_type_metadata WHERE cell_type IN ('C', 'D')"));
    }
}
