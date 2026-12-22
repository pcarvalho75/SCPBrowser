using System.Reflection;
using System.Windows.Controls;
using System.Windows.Documents;
using Microsoft.Data.Sqlite;
using SCPBrowser.Controls;
using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Classification;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.Load;

namespace SCPBrowser.Tests.State;

/// <summary>
/// What the main window knows about a project belongs to that project: the status strip gives its totals, a pending
/// reclassification ends with it, work that writes into it holds it open, and labels made again after a change of the
/// data are shown by the time the change is done, without turning the Explorer. Driven in a hidden window.
/// </summary>
[Collection(TimingLogCollection.Name)] // serial with the other tests that create the main window
public sealed class ProjectStateTests : IDisposable
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private const string PendingKey = "negctrl.ReclassifyPending";

    private readonly string _folder = TestData.NewScratchFolder("projectstate");

    public void Dispose()
    {
        SqlitePools.ReleaseFolder(_folder);
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private string Folder(string name) => Directory.CreateDirectory(Path.Combine(_folder, name)).FullName;

    private static Task CallAsync(MainWindow window, string method, params object?[] arguments) =>
        (Task)typeof(MainWindow).GetMethod(method, Private)!.Invoke(window, arguments)!;

    private static async Task WithWindowAsync(Func<MainWindow, Task> act) => await Sta.RunAsync(async () =>
    {
        MainWindow window = ProjectWindow.Create();
        try
        {
            await act(window);
        }
        finally
        {
            window.Close();
        }
    });

    private static PeptideTicControl Explorer(MainWindow window) => ProjectWindow.Field<PeptideTicControl>(window, "PeptideTicTab");

    private static string Strip(MainWindow window) => string.Concat(ProjectWindow.Field<TextBlock>(window, "PipelineStatusText").Inlines
        .Select(i => i is Hyperlink link ? string.Concat(link.Inlines.OfType<Run>().Select(r => r.Text)) : (i as Run)?.Text));

    private static string ColourMode(MainWindow window) =>
        (ProjectWindow.Field<ComboBox>(Explorer(window), "ColorModeComboBox").SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "";

    /// <summary>The project's contaminant list becomes <paramref name="protein"/>, as Apply Contaminants makes it.</summary>
    private static async Task ApplyContaminantAsync(MainWindow window, string protein)
    {
        var matrix = ProjectWindow.Field<ProteinMatrixControl>(window, "ProteinMatrixTab");
        typeof(ProteinMatrixControl).GetField("_draftContaminantIds", Private)!
            .SetValue(matrix, new HashSet<string>([protein], StringComparer.OrdinalIgnoreCase));
        if (typeof(ProteinMatrixControl).GetField("_fullDataTable", Private)!.GetValue(matrix) is System.Data.DataTable table)
            foreach (System.Data.DataRow row in table.Rows)
                if ((string)row["Protein Group"] == protein)
                    row["Contaminant"] = true;
        await matrix.ApplyContaminantsAsync();
    }

    [Fact]
    public async Task TheStatusStripCountsTheProjectsRunsWhateverThePlateBarShows()
    {
        string project = await LoadProject.CreateTwoPlateProjectAsync(_folder);
        string allPlates = "", onePlate = "";
        await WithWindowAsync(async window =>
        {
            await LoadProject.OpenAsync(window, project);
            allPlates = Strip(window);
            await LoadProject.SetPlateTickedAsync(window, LoadProject.SecondPlate, ticked: false);
            await CallAsync(window, "UpdatePipelineStatusAsync");
            onePlate = Strip(window);
        });

        Assert.Contains($"MS runs {LoadProject.Runs}", allPlates);
        Assert.Equal(allPlates, onePlate);
    }

    [Fact]
    public async Task AProjectOpenedAfterOneWithAPendingReclassifyKeepsItsStoredLabels()
    {
        string first = await LoadProject.CreateTwoPlateProjectAsync(Folder("a"), withReference: false);
        string second = await LoadProject.CreateTwoPlateProjectAsync(Folder("b"));
        // The second project's cells are classified once, and each stored label is marked by its time.
        await WithWindowAsync(async window =>
        {
            await LoadProject.OpenAsync(window, second);
            await Explorer(window).WhenChartIdleAsync();
        });
        SqlitePools.Release(second);
        Execute(second, "UPDATE raw_file_cell_type_classifications SET classified_at = '2001-01-01 00:00:00'");
        Assert.Equal(LoadProject.Runs, Marked(second));

        bool pendingInFirst = false;
        await WithWindowAsync(async window =>
        {
            await LoadProject.OpenAsync(window, first);
            await ApplyContaminantAsync(window, "P0001");
            pendingInFirst = await LoadProject.UntilAsync(async () =>
                await new ProjectDatabaseService(first).GetSettingAsync(PendingKey) == "True");
            await LoadProject.UntilAsync(() => !window.IsBusy);
            await LoadProject.OpenAsync(window, second);
            await Explorer(window).WhenChartIdleAsync();
        });
        SqlitePools.Release(first);
        SqlitePools.Release(second);

        Assert.True(pendingInFirst);
        Assert.Equal(LoadProject.Runs, Marked(second));
        Assert.NotEqual("True", await new ProjectDatabaseService(second).GetSettingAsync(PendingKey));
    }

    [Fact]
    public async Task AReclassifyFromTheProjectBrowserSettlesThePendingOne()
    {
        string project = await LoadProject.CreateTwoPlateProjectAsync(_folder);
        string? before = null, after = null;
        await WithWindowAsync(async window =>
        {
            await LoadProject.OpenAsync(window, project);
            await Explorer(window).WhenChartIdleAsync();
            await CallAsync(window, "SetReclassifyPendingAsync", true);
            before = await new ProjectDatabaseService(project).GetSettingAsync(PendingKey);
            await CallAsync(window, "ReclassifyFromBrowserAsync", new ReclassifyRequestedEventArgs());
            after = await new ProjectDatabaseService(project).GetSettingAsync(PendingKey);
        });

        Assert.Equal("True", before);
        Assert.Equal("False", after);
    }

    /// <summary>
    /// A FASTA import, the refresh after an import and a new plate: while each runs the window holds the project, so no
    /// other is opened over it and the work ends on the project it began on.
    /// </summary>
    [Theory]
    [InlineData("fasta")]
    [InlineData("refresh")]
    [InlineData("plate")]
    public async Task WorkThatWritesIntoTheProjectHoldsItOpen(string work)
    {
        string project = await LoadProject.CreateTwoPlateProjectAsync(Folder("a"));
        string fasta = Path.Combine(_folder, "db.fasta");
        File.WriteAllText(fasta, ">sp|P12345|ALBU_HUMAN Albumin OS=Homo sapiens OX=9606 GN=ALB PE=1 SV=2\nMKWVTFISLLFLFSSAYS\n");
        bool heldWhileRunning = false, busyAfter = true;
        string? openAfter = null;
        await WithWindowAsync(async window =>
        {
            await LoadProject.OpenAsync(window, project);
            await Explorer(window).WhenChartIdleAsync();
            var overlay = ProjectWindow.Field<LoadingOverlay>(window, "LoadingOverlay");
            bool seen = false;
            overlay.IsVisibleChanged += (_, _) => Look();
            void Look()
            {
                if (seen) return;
                seen = true;
                heldWhileRunning = window.IsBusy && (int)typeof(MainWindow).GetField("_projectChangesHeld", Private)!.GetValue(window)! > 0;
            }
            // Registering a plate shows no wait screen; it tells the user at its end, still holding the project.
            void OnMessage(AppMessage message) => Look();
            AppMessageBox.Recorded += OnMessage;
            Task running = work switch
            {
                "fasta" => CallAsync(window, "ImportFastaFileAsync", fasta),
                "refresh" => CallAsync(window, "RefreshAfterImportAsync"),
                _ => CallAsync(window, "RegisterPlateAsync", new PlateInfo { PlateName = "Plate 9" }, null, 0),
            };
            Look();
            await running;
            AppMessageBox.Recorded -= OnMessage;
            busyAfter = window.IsBusy;
            openAfter = ProjectWindow.Field<ProjectSession>(window, "_session").ProjectPath;
        });

        Assert.True(heldWhileRunning, "another project could be opened, or this one closed, while the work was writing into it");
        Assert.False(busyAfter);
        Assert.Equal(project, openAfter);
    }

    [Fact]
    public async Task ClosingTheWindowDuringAChangeOfTheProjectAsksFirst()
    {
        var asked = new List<string>();
        bool closedWhileHeld = false, closedAfter = false;
        await Sta.RunAsync(() =>
        {
            using var messages = TestMessages.Start();
            MainWindow window = ProjectWindow.Create();
            bool closed = false;
            window.Closed += (_, _) => closed = true;
            var hold = window.HoldProjectForChange();
            window.Close();
            closedWhileHeld = closed;
            asked.AddRange(messages.Select(m => m.Text));
            hold.Dispose();
            if (!closed)
                window.Close();
            closedAfter = closed;
            return Task.CompletedTask;
        });

        Assert.False(closedWhileHeld);
        Assert.Contains("still running", Assert.Single(asked));
        Assert.True(closedAfter);
    }

    /// <summary>
    /// A project classified by marker panels, coloured by condition: after its data changed (a contaminant applied, the
    /// analyses rebuilt) its cells have their labels again when the change is done, and the colouring is the user's.
    /// </summary>
    [Theory]
    [InlineData("contaminant")]
    [InlineData("rebuild")]
    public async Task MarkerLabelsAreMadeAgainAfterAChangeOfTheDataWithoutTurningTheExplorer(string change)
    {
        string project = await MarkerLabelReopenTests.MarkerProjectAsync(_folder);
        await new MarkerClassificationService(project).ClassifyAndStoreAsync();
        SqlitePools.Release(project);
        int before = 0, atTheEnd = 0;
        string mode = "";
        var problems = new List<string>();
        await WithWindowAsync(async window =>
        {
            await LoadProject.OpenAsync(window, project);
            await Explorer(window).WhenChartIdleAsync();
            await ProjectWindow.RunActionAsync(window, new ScriptAction { Do = "setColour", Mode = "BioCondition" });
            var session = ProjectWindow.Field<ProjectSession>(window, "_session");
            before = session.Predictions?.Count ?? 0;
            using var messages = TestMessages.Start();
            await CallAsync(window, change == "rebuild" ? "RebuildAnalysisDataAsync" : "InvalidateLabelsAfterContaminantsAsync");
            atTheEnd = session.Predictions?.Count ?? 0;
            await ProjectWindow.RunActionAsync(window, new ScriptAction { Do = "wait", Value = 0 });
            mode = ColourMode(window);
            problems.AddRange(messages.Where(m => m.IsProblem).Select(m => m.Text));
        });

        Assert.Equal(LoadProject.Runs, before);
        Assert.Empty(problems);
        Assert.Equal(LoadProject.Runs, atTheEnd);
        Assert.Equal("BioCondition", mode);
    }

    private static void Execute(string project, string sql)
    {
        using var connection = new SqliteConnection($"Data Source={project};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    /// <summary>How many stored labels still carry the mark.</summary>
    private static int Marked(string project)
    {
        using var connection = new SqliteConnection($"Data Source={project};Mode=ReadOnly;Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM raw_file_cell_type_classifications WHERE classified_at LIKE '2001-01-01%'";
        return Convert.ToInt32(command.ExecuteScalar());
    }
}
