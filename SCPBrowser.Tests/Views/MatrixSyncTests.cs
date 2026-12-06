using System.Data;
using System.Windows.Controls;
using System.Windows.Threading;
using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Classification;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.State;

namespace SCPBrowser.Tests.Views;

/// <summary>
/// The Protein Matrix keeps up with the project session: after a filter pass it is built again from the session's data,
/// at once when it is shown, otherwise when it is next shown, and its CSV export holds the runs it shows. The window is
/// the real one, opened windowless; the contract itself is checked on a plain element.
/// </summary>
public class MatrixSyncTests
{
    private const int Runs = 12;

    /// <summary>Run r has 50 + 10 r proteins, so a protein cutoff of 100 keeps runs 5 to 11.</summary>
    private static int Proteins(int r) => 50 + 10 * r;

    private static string RunName(int r) => $"run{r:D2}";

    private static async Task<string> ProjectAsync(string folder)
    {
        string project = Path.Combine(folder, "project.db");
        await new ProjectDatabaseService(project).CreateProjectAsync("matrix sync", "");
        await new ProjectDatabaseService(project).SetSettingAsync("ProteinCutoff", "0");
        int plate = await new PlateService(project).CreatePlateAsync(new PlateInfo { PlateName = "Plate 1" });
        var rows = new List<ReportRow>();
        for (int r = 0; r < Runs; r++)
            for (int g = 0; g < Proteins(r); g++)
                rows.Add(new ReportRow(RunName(r), $"P{g:D4}", $"PEPTIDE{g:D4}K", 1000.0 * (200 - g) + 7 * r, Genes: TestProjects.Gene(g)));
        string imports = Path.Combine(folder, "imports");
        Directory.CreateDirectory(imports);
        await SyntheticReport.WriteAsync(Path.Combine(imports, "report.parquet"), rows);
        await SyntheticReport.StoreImportAsync(project, "report.parquet", plate,
            Enumerable.Range(0, Runs).ToDictionary(RunName, _ => plate));
        SqlitePools.Release(project);
        return project;
    }

    private static string[] Kept(int cutoff) =>
        Enumerable.Range(0, Runs).Where(r => Proteins(r) >= cutoff).Select(RunName).ToArray();

    private static string[] Sorted(IEnumerable<string> runs) => runs.OrderBy(r => r, StringComparer.Ordinal).ToArray();

    private static Task Do(MainWindow window, string action, string? tab = null, double? value = null) =>
        ProjectWindow.RunActionAsync(window, new ScriptAction { Do = action, Tab = tab, Value = value });

    private static ProjectSession Session(MainWindow window) => ProjectWindow.Field<ProjectSession>(window, "_session");

    /// <summary>Waits until a filter pass has changed the session's data since its version was <paramref name="before"/>.</summary>
    private static Task DataChangedAsync(MainWindow window, long before) =>
        ViewWait.UntilAsync(() => Session(window).DataVersion > before, "a filter pass to change the session's data");

    /// <summary>
    /// Waits until the matrix has caught up with its session: an open matrix syncs on the session's change, queued on its
    /// thread behind the work in hand, so a test reads it only once it no longer reports itself behind.
    /// </summary>
    private static Task CaughtUpAsync(ProteinMatrixControl matrix) =>
        ViewWait.UntilAsync(() => !matrix.IsBehindSession, "the matrix to catch up with its session");

    private static string[] CsvRuns(string path) =>
        Sorted(File.ReadLines(path).First().Split(',').Where(c => c.StartsWith("run", StringComparison.Ordinal)));

    [Fact]
    public async Task AfterTheProteinCutoffMovesTheMatrixOpenedShowsTheExplorersRunsAndExportsThem()
    {
        string folder = TestData.NewScratchFolder("matrixsync");
        string project = await ProjectAsync(folder);
        string csv = Path.Combine(folder, "matrix.csv");

        var result = await Sta.RunAsync(async () =>
        {
            MainWindow window = ProjectWindow.Create();
            try
            {
                await ProjectWindow.OpenAsync(window, project);
                var matrix = ProjectWindow.Field<ProteinMatrixControl>(window, "ProteinMatrixTab");
                var explorer = ProjectWindow.Field<PeptideTicControl>(window, "PeptideTicTab");
                string[] MatrixRuns() => Sorted(ProjectWindow.Field<ProteomicsData>(matrix, "_currentData").RawFileNames);
                string[] atOpen = MatrixRuns();

                // The cutoff is moved with the Explorer in front: the matrix, not shown, is not built again yet.
                await Do(window, "showTab", tab: "Explorer");
                long before = Session(window).DataVersion;
                await Do(window, "setProteinCutoff", value: 100);
                await DataChangedAsync(window, before);
                string[] whileHidden = MatrixRuns();

                // Opening the matrix builds it from the session's data.
                await Do(window, "showTab", tab: "Protein Matrix");
                await CaughtUpAsync(matrix);
                await matrix.WhenBuilt;
                matrix.WriteCsv(csv);
                return (AtOpen: atOpen, WhileHidden: whileHidden, Shown: MatrixRuns(),
                        Filtered: Sorted(ProjectWindow.Field<DataFilterService>(window, "_dataFilterService").FilteredData.RawFileNames),
                        Explorer: Sorted(explorer.GetCurrentData().RawFileNames));
            }
            finally
            {
                window.Close();
            }
        });

        Assert.Equal(Kept(0), result.AtOpen);
        Assert.Equal(Kept(0), result.WhileHidden);
        Assert.Equal(Kept(100), result.Filtered);
        Assert.Equal(Kept(100), result.Explorer);
        Assert.Equal(Kept(100), result.Shown);
        Assert.Equal(Kept(100), CsvRuns(csv));
    }

    [Fact]
    public async Task TheMatrixShownWhenTheCutoffMovesIsBuiltAgainAtOnce()
    {
        string project = await ProjectAsync(TestData.NewScratchFolder("matrixsync"));

        var result = await Sta.RunAsync(async () =>
        {
            MainWindow window = ProjectWindow.Create();
            try
            {
                await ProjectWindow.OpenAsync(window, project);
                var matrix = ProjectWindow.Field<ProteinMatrixControl>(window, "ProteinMatrixTab");
                await Do(window, "showTab", tab: "Protein Matrix");
                long before = Session(window).DataVersion;
                await Do(window, "setProteinCutoff", value: 100);
                await DataChangedAsync(window, before);
                await CaughtUpAsync(matrix);
                await matrix.WhenBuilt;
                return (Behind: matrix.IsBehindSession,
                        Runs: Sorted(ProjectWindow.Field<ProteomicsData>(matrix, "_currentData").RawFileNames));
            }
            finally
            {
                window.Close();
            }
        });

        Assert.False(result.Behind);
        Assert.Equal(Kept(100), result.Runs);
    }

    [Fact]
    public async Task WhenNoRunIsLeftTheMatrixShowsNoRowsAndExportsNothing()
    {
        string project = await ProjectAsync(TestData.NewScratchFolder("matrixsync"));

        var result = await Sta.RunAsync(async () =>
        {
            MainWindow window = ProjectWindow.Create();
            try
            {
                await ProjectWindow.OpenAsync(window, project);
                var matrix = ProjectWindow.Field<ProteinMatrixControl>(window, "ProteinMatrixTab");
                var grid = (DataGrid)matrix.FindName("ProteinMatrixGrid");
                int rowsAtOpen = grid.Items.Count;

                // The only plate is unticked with the Explorer in front, then the matrix is opened.
                await Do(window, "showTab", tab: "Explorer");
                long before = Session(window).DataVersion;
                await ProjectWindow.RunActionAsync(window, new ScriptAction { Do = "untickPlate", Plate = "Plate 1" });
                await DataChangedAsync(window, before);
                await Do(window, "showTab", tab: "Protein Matrix");
                await CaughtUpAsync(matrix);
                await matrix.WhenBuilt;

                // The export (never clicked here: with rows its handler opens a file dialog) has nothing to write.
                bool writerRefuses = false;
                try { matrix.WriteCsv(Path.Combine(TestData.NewScratchFolder("matrixsync"), "empty.csv")); }
                catch (InvalidOperationException) { writerRefuses = true; }
                return (rowsAtOpen, Rows: grid.Items.Count, Columns: grid.Columns.Count,
                        Table: typeof(ProteinMatrixControl).GetField("_fullDataTable", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(matrix) as DataTable,
                        Filtered: ProjectWindow.Field<DataFilterService>(window, "_dataFilterService").FilteredData.RawFileNames.Count,
                        ExportEnabled: ((Button)matrix.FindName("ExportButton")).IsEnabled, writerRefuses);
            }
            finally
            {
                window.Close();
            }
        });

        Assert.True(result.rowsAtOpen > 0);
        Assert.Equal(0, result.Filtered);
        Assert.Equal(0, result.Rows);
        Assert.Equal(0, result.Columns);
        Assert.Null(result.Table);
        Assert.False(result.ExportEnabled);
        Assert.True(result.writerRefuses);
    }

    [Fact]
    public async Task DescribingAMatrixThatIsBehindReportsItBehindAndDoesNotBuildIt()
    {
        string project = await ProjectAsync(TestData.NewScratchFolder("matrixsync"));

        var result = await Sta.RunAsync(async () =>
        {
            MainWindow window = ProjectWindow.Create();
            try
            {
                await ProjectWindow.OpenAsync(window, project);
                var matrix = ProjectWindow.Field<ProteinMatrixControl>(window, "ProteinMatrixTab");
                string describedAtOpen = matrix.DescribeState().Facts["behind"];
                await Do(window, "showTab", tab: "Explorer");
                long before = Session(window).DataVersion;
                await Do(window, "setProteinCutoff", value: 100);
                await DataChangedAsync(window, before);
                var state = matrix.DescribeState();
                return (describedAtOpen, Behind: state.Facts["behind"], Shown: state.RunsShown.ToArray(),
                        StillBehind: matrix.IsBehindSession,
                        Held: Sorted(ProjectWindow.Field<ProteomicsData>(matrix, "_currentData").RawFileNames));
            }
            finally
            {
                window.Close();
            }
        });

        Assert.Equal("false", result.describedAtOpen);
        Assert.Equal("true", result.Behind);
        Assert.Equal(Kept(0), result.Shown);
        Assert.True(result.StillBehind);
        Assert.Equal(Kept(0), result.Held);
    }

    [Fact]
    public async Task TheSearchTypedBeforeARebuildStillFiltersTheRowsShownAndExported()
    {
        string folder = TestData.NewScratchFolder("matrixsync");
        string project = await ProjectAsync(folder);
        string csv = Path.Combine(folder, "matrix.csv");

        var result = await Sta.RunAsync(async () =>
        {
            MainWindow window = ProjectWindow.Create();
            try
            {
                await ProjectWindow.OpenAsync(window, project);
                var matrix = ProjectWindow.Field<ProteinMatrixControl>(window, "ProteinMatrixTab");
                var grid = (DataGrid)matrix.FindName("ProteinMatrixGrid");
                await Do(window, "showTab", tab: "Protein Matrix");
                ((TextBox)matrix.FindName("SearchTextBox")).Text = "P001";
                long before = Session(window).DataVersion;
                await Do(window, "setProteinCutoff", value: 100);
                await DataChangedAsync(window, before);
                await CaughtUpAsync(matrix);
                await matrix.WhenBuilt;
                matrix.WriteCsv(csv);
                return (Rows: grid.Items.Cast<DataRowView>().Select(r => r["Protein Group"].ToString()!).ToArray(),
                        Runs: Sorted(ProjectWindow.Field<ProteomicsData>(matrix, "_currentData").RawFileNames));
            }
            finally
            {
                window.Close();
            }
        });

        string[] expected = Enumerable.Range(10, 10).Select(g => $"P{g:D4}").ToArray();
        Assert.Equal(Kept(100), result.Runs);
        Assert.Equal(expected, result.Rows);
        Assert.Equal(expected, File.ReadLines(csv).Skip(1).Select(l => l.Split(',')[1]).ToArray());
    }

    [Fact]
    public void AViewSyncsOnTheKindsItShowsOnceShownAndStopsWhenItFollowsNoSession()
    {
        var outcome = Sta.Run(() =>
        {
            var session = new ProjectSession(Path.Combine(TestData.NewScratchFolder("viewsync"), "project.db"));
            var view = new Border();
            int refreshes = 0;
            var sync = new SessionViewSync(view, SessionChange.Data, () => refreshes++);

            sync.Follow(session);
            bool behindAfterFollow = sync.IsBehind;
            sync.Sync();
            int afterFirstSync = refreshes;
            sync.Sync();                                         // not behind: nothing to do
            session.NotifyChanged(SessionChange.Selection);      // a kind the view does not show
            bool behindAfterSelection = sync.IsBehind;
            session.NotifyChanged(SessionChange.Data);
            bool behindAfterData = sync.IsBehind;
            sync.SyncIfShown();                                  // a view in no window is not shown
            int whileNotShown = refreshes;
            sync.Sync();
            int afterSecondSync = refreshes;

            sync.Follow(null);
            session.NotifyChanged(SessionChange.Data);
            sync.Sync();
            return (behindAfterFollow, afterFirstSync, behindAfterSelection, behindAfterData, whileNotShown, afterSecondSync,
                    BehindWithoutSession: sync.IsBehind, Final: refreshes);
        });

        Assert.True(outcome.behindAfterFollow);
        Assert.Equal(1, outcome.afterFirstSync);
        Assert.False(outcome.behindAfterSelection);
        Assert.True(outcome.behindAfterData);
        Assert.Equal(1, outcome.whileNotShown);
        Assert.Equal(2, outcome.afterSecondSync);
        Assert.False(outcome.BehindWithoutSession);
        Assert.Equal(2, outcome.Final);
    }
}
