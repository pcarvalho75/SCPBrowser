using System.Data;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Data.Sqlite;
using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Classification;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.Load;
using SCPBrowser.Tests.State;

namespace SCPBrowser.Tests.Views;

/// <summary>
/// The Protein Matrix's contaminants: Apply Contaminants starts from the set saved in the project, so ticking one more
/// protein adds it to the saved ones, and after a FASTA import the matrix keeps the rows of the saved contaminants. The
/// main window is the real one, opened windowless; the FASTA import runs through its own code.
/// </summary>
public class MatrixContaminantTests
{
    private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const string Ticked = "P0005";

    private static string Fasta(string folder)
    {
        string path = Path.Combine(folder, "search.fasta");
        File.WriteAllLines(path, Enumerable.Range(0, LoadProject.Genes).SelectMany(g => new[]
        {
            $">sp|P{g:D4}|PROT{g}_HUMAN Protein {g} OS=Homo sapiens OX=9606 GN=GENE{g:D4} PE=1 SV=1",
            "MPEPTIDEKMPEPTIDEK",
        }));
        return path;
    }

    private static DataRowView Row(DataGrid grid, string protein) =>
        grid.Items.Cast<DataRowView>().Single(r => r["Protein Group"].ToString() == protein);

    [Fact]
    public async Task AfterAFastaImportTickingOneProteinAndApplyingSavesThePreviousContaminantsPlusOne()
    {
        string folder = TestData.NewScratchFolder("matrixcontaminants");
        string project = await LoadProject.CreateTwoPlateProjectAsync(folder, contaminatedRuns: true);
        string fasta = Fasta(folder);
        var saved = await new ProjectDatabaseService(project).LoadContaminantsAsync();
        SqlitePools.Release(project);

        var result = await Sta.RunAsync(async () =>
        {
            MainWindow window = ProjectWindow.Create();
            try
            {
                await ProjectWindow.OpenAsync(window, project);
                var matrix = ProjectWindow.Field<ProteinMatrixControl>(window, "ProteinMatrixTab");
                var grid = (DataGrid)matrix.FindName("ProteinMatrixGrid");

                await (Task)typeof(MainWindow).GetMethod("ImportFastaFileAsync", Instance)!.Invoke(window, [fasta])!;
                await matrix.WhenBuilt;
                bool savedRowKept = grid.Items.Cast<DataRowView>().Any(r => r["Protein Group"].ToString() == LoadProject.Contaminant);
                bool savedRowTicked = savedRowKept && (bool)Row(grid, LoadProject.Contaminant)["Contaminant"];

                // The user ticks one more protein in the grid and presses Apply Contaminants.
                Row(grid, Ticked).Row["Contaminant"] = true;
                await matrix.ApplyContaminantsAsync();
                return (savedRowKept, savedRowTicked);
            }
            finally
            {
                window.Close();
            }
        });

        var after = await new ProjectDatabaseService(project).LoadContaminantsAsync();
        SqlitePools.Release(project);

        Assert.Equal(new[] { LoadProject.Contaminant }, saved);
        Assert.Equal(saved.Count + 1, after.Count);
        Assert.True(result.savedRowKept, "the saved contaminant has no row after the FASTA import");
        Assert.True(result.savedRowTicked);
        Assert.Contains(LoadProject.Contaminant, after);
        Assert.Contains(Ticked, after);
    }

    [Fact]
    public async Task ApplyingKeepsASavedContaminantThatIsInNoRunOfTheProject()
    {
        // A contaminant saved earlier that no run of the current report has (as after re-importing a newer search).
        const string absent = "P9999";
        string project = await LoadProject.CreateTwoPlateProjectAsync(TestData.NewScratchFolder("matrixcontaminants"), contaminatedRuns: true);
        await new ProjectDatabaseService(project).SaveContaminantsAsync(
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { LoadProject.Contaminant, absent });
        SqlitePools.Release(project);

        await Sta.RunAsync(async () =>
        {
            MainWindow window = ProjectWindow.Create();
            try
            {
                await ProjectWindow.OpenAsync(window, project);
                var matrix = ProjectWindow.Field<ProteinMatrixControl>(window, "ProteinMatrixTab");
                var grid = (DataGrid)matrix.FindName("ProteinMatrixGrid");
                Row(grid, Ticked).Row["Contaminant"] = true;
                await matrix.ApplyContaminantsAsync();
            }
            finally
            {
                window.Close();
            }
        });

        var after = await new ProjectDatabaseService(project).LoadContaminantsAsync();
        SqlitePools.Release(project);
        Assert.Equal(new[] { LoadProject.Contaminant, Ticked, absent }.OrderBy(p => p, StringComparer.Ordinal),
            after.OrderBy(p => p, StringComparer.Ordinal));
    }

    /// <summary>
    /// Eight runs, r0 to r3 on Plate 1 and r4 to r7 on Plate 2, thirty proteins in every run, and the contaminant PX,
    /// saved as one, only in the Plate 2 runs, where it dominates (their contaminant ratio is above 0.9).
    /// </summary>
    private static async Task<string> ProjectWithAContaminantOnlyOnPlate2Async(string folder, string? contaminantCutoff)
    {
        string project = Path.Combine(folder, "project.db");
        var db = new ProjectDatabaseService(project);
        await db.CreateProjectAsync("contaminant on one plate", "");
        await db.SetSettingAsync("ProteinCutoff", "0");
        if (contaminantCutoff != null)
            await db.SetSettingAsync("ContaminantRatioCutoff", contaminantCutoff);
        var plates = new PlateService(project);
        int plate1 = await plates.CreatePlateAsync(new PlateInfo { PlateName = "Plate 1" });
        int plate2 = await plates.CreatePlateAsync(new PlateInfo { PlateName = "Plate 2" });
        var rows = new List<ReportRow>();
        for (int r = 0; r < 8; r++)
        {
            for (int g = 0; g < 30; g++)
                rows.Add(new ReportRow($"r{r}", $"P{g:D4}", $"PEPTIDE{g:D4}K", 1000.0 * (30 - g) + r, Genes: TestProjects.Gene(g)));
            if (r >= 4)
                rows.Add(new ReportRow($"r{r}", "PX", "PEPTIDEXK", 1e7 + r, Genes: "GENEX"));
        }
        string imports = Path.Combine(folder, "imports");
        Directory.CreateDirectory(imports);
        await SyntheticReport.WriteAsync(Path.Combine(imports, "report.parquet"), rows);
        await SyntheticReport.StoreImportAsync(project, "report.parquet", plate1,
            Enumerable.Range(0, 8).ToDictionary(r => $"r{r}", r => r < 4 ? plate1 : plate2));
        await db.EnsureProteinContaminantsTableExistsAsync();
        await db.SaveContaminantsAsync(new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "PX" });
        SqlitePools.Release(project);
        return project;
    }

    [Theory]
    [InlineData("plate unticked")]
    [InlineData("contaminant cutoff")]
    public async Task AContaminantThatNoKeptRunDetectsKeepsItsRowAndCanBeUnmarked(string howItsRunsGo)
    {
        string project = await ProjectWithAContaminantOnlyOnPlate2Async(TestData.NewScratchFolder("matrixcontaminants"),
            howItsRunsGo == "contaminant cutoff" ? "0.3" : null);

        var result = await Sta.RunAsync(async () =>
        {
            MainWindow window = ProjectWindow.Create();
            try
            {
                await ProjectWindow.OpenAsync(window, project);
                var matrix = ProjectWindow.Field<ProteinMatrixControl>(window, "ProteinMatrixTab");
                var grid = (DataGrid)matrix.FindName("ProteinMatrixGrid");
                if (howItsRunsGo == "plate unticked")
                {
                    await ProjectWindow.RunActionAsync(window, new ScriptAction { Do = "showTab", Tab = "Explorer" });
                    var session = ProjectWindow.Field<ProjectSession>(window, "_session");
                    long before = session.DataVersion;
                    await ProjectWindow.RunActionAsync(window, new ScriptAction { Do = "untickPlate", Plate = "Plate 2" });
                    await ViewWait.UntilAsync(() => session.DataVersion > before, "the untick's filter pass");
                }
                await ProjectWindow.RunActionAsync(window, new ScriptAction { Do = "showTab", Tab = "Protein Matrix" });
                await ViewWait.UntilAsync(() => !matrix.IsBehindSession, "the matrix to catch up with its session");
                await matrix.WhenBuilt;

                var runs = ProjectWindow.Field<ProteomicsData>(matrix, "_currentData").RawFileNames.OrderBy(r => r).ToArray();
                var px = grid.Items.Cast<DataRowView>().SingleOrDefault(r => r["Protein Group"].ToString() == "PX");
                bool ticked = px != null && (bool)px["Contaminant"];
                bool emptyCells = px != null && runs.All(run => px[run] == DBNull.Value);

                // The user unticks it and applies: it is no longer a contaminant of the project.
                if (px != null)
                {
                    px.Row["Contaminant"] = false;
                    await matrix.ApplyContaminantsAsync();
                }
                return (runs, HasRow: px != null, ticked, emptyCells);
            }
            finally
            {
                window.Close();
            }
        });

        var saved = await new ProjectDatabaseService(project).LoadContaminantsAsync();
        SqlitePools.Release(project);
        Assert.Equal(new[] { "r0", "r1", "r2", "r3" }, result.runs);
        Assert.True(result.HasRow, "the contaminant's row is gone");
        Assert.True(result.ticked);
        Assert.True(result.emptyCells);
        Assert.Empty(saved);
    }

    private static async Task ExecuteAsync(string project, string sql)
    {
        await using (var connection = new SqliteConnection($"Data Source={project}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = sql;
            await command.ExecuteNonQueryAsync();
        }
        SqlitePools.Release(project);
    }

    [Fact]
    public async Task WhenTheSaveFailsNothingIsAppliedAndTheUserIsTold()
    {
        using var ownMessages = TestMessages.Start();
        string project = await LoadProject.CreateTwoPlateProjectAsync(TestData.NewScratchFolder("matrixcontaminants"), contaminatedRuns: true);

        var result = await Sta.RunAsync(async () =>
        {
            MainWindow window = ProjectWindow.Create();
            try
            {
                await ProjectWindow.OpenAsync(window, project);
                var matrix = ProjectWindow.Field<ProteinMatrixControl>(window, "ProteinMatrixTab");
                var grid = (DataGrid)matrix.FindName("ProteinMatrixGrid");
                int updates = 0;
                matrix.ContaminantsUpdated += (_, _) => updates++;
                Row(grid, Ticked).Row["Contaminant"] = true;

                // The database refuses the new rows, as a full disk would: the save's transaction rolls back.
                await ExecuteAsync(project, "CREATE TRIGGER refuse_contaminants BEFORE INSERT ON protein_contaminants BEGIN SELECT RAISE(ABORT, 'disk full'); END;");
                int messagesBefore = ownMessages.Count;
                await matrix.ApplyContaminantsAsync();
                var messages = ownMessages.Skip(messagesBefore).ToList();
                var inUse = matrix.ContaminantIds.OrderBy(p => p).ToArray();
                int updatesAfterFailure = updates;
                bool tickKept = (bool)Row(grid, Ticked)["Contaminant"];

                // Once the database takes writes again, the same ticks apply.
                await ExecuteAsync(project, "DROP TRIGGER refuse_contaminants;");
                await matrix.ApplyContaminantsAsync();
                return (messages, inUse, updatesAfterFailure, tickKept, UpdatesAfterRetry: updates,
                        InUseAfterRetry: matrix.ContaminantIds.OrderBy(p => p).ToArray());
            }
            finally
            {
                window.Close();
            }
        });

        var saved = await new ProjectDatabaseService(project).LoadContaminantsAsync();
        SqlitePools.Release(project);
        var message = Assert.Single(result.messages);
        Assert.Equal("Apply Contaminants", message.Caption);
        Assert.Contains("disk full", message.Text);
        Assert.Contains("Nothing was applied", message.Text);
        Assert.Equal(new[] { LoadProject.Contaminant }, result.inUse);
        Assert.Equal(0, result.updatesAfterFailure);
        Assert.True(result.tickKept);
        Assert.Equal(1, result.UpdatesAfterRetry);
        Assert.Equal(new[] { LoadProject.Contaminant, Ticked }, result.InUseAfterRetry);
        Assert.Equal(new[] { LoadProject.Contaminant, Ticked }, saved.OrderBy(p => p));
    }

    /// <summary>Opens the matrix tab and lays the matrix out, as on screen, so its grid has its columns.</summary>
    private static async Task ShowMatrixAsync(MainWindow window, ProteinMatrixControl matrix)
    {
        await ProjectWindow.RunActionAsync(window, new ScriptAction { Do = "showTab", Tab = "Protein Matrix" });
        matrix.Measure(new Size(1400, 800));
        matrix.Arrange(new Rect(0, 0, 1400, 800));
        matrix.UpdateLayout();
    }

    /// <summary>Ticks <see cref="Ticked"/> through one of the ways the matrix offers, as the user does it.</summary>
    private static void TickThrough(string path, ProteinMatrixControl matrix, DataGrid grid)
    {
        var row = Row(grid, Ticked);
        var tickColumn = grid.Columns.FirstOrDefault(c => c.Header as string == "\u2623")
            ?? throw new InvalidOperationException("The matrix has no contaminant column.");
        switch (path)
        {
            case "checkbox":
                // The grid's own edit: the checkbox committed in the contaminant column.
                var edit = new DataGridCellEditEndingEventArgs(tickColumn, new DataGridRow { Item = row },
                    new CheckBox { IsChecked = true }, DataGridEditAction.Commit);
                typeof(ProteinMatrixControl).GetMethod("ProteinMatrixGrid_CellEditEnding", Instance)!.Invoke(matrix, [grid, edit]);
                break;
            case "context menu":
                grid.SelectedCells.Add(new DataGridCellInfo(row, tickColumn));
                typeof(ProteinMatrixControl).GetMethod("MarkAsContaminant_Click", Instance)!
                    .Invoke(matrix, [matrix.FindName("MarkContaminantMenuItem"), new RoutedEventArgs()]);
                grid.SelectedCells.Clear();
                break;
            case "select all visible":
                var search = (TextBox)matrix.FindName("SearchTextBox");
                // The search filters once the typing pauses; the test applies it at once, as the pause would.
                var applySearch = typeof(ProteinMatrixControl).GetMethod("ApplySearchNow", Instance)!;
                search.Text = Ticked;
                applySearch.Invoke(matrix, null);
                typeof(ProteinMatrixControl).GetMethod("SelectAllVisibleButton_Click", Instance)!
                    .Invoke(matrix, [matrix, new RoutedEventArgs()]);
                search.Text = string.Empty;
                applySearch.Invoke(matrix, null);
                break;
            case "list":
                // What the bundled list and a list file both call, once their accessions are read; its confirmation
                // goes to the message service.
                typeof(ProteinMatrixControl).GetMethod("MarkContaminantsByAccession", Instance)!
                    .Invoke(matrix, [new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Ticked }, "test list"]);
                break;
        }
    }

    [Theory]
    [InlineData("checkbox")]
    [InlineData("context menu")]
    [InlineData("select all visible")]
    [InlineData("list")]
    public async Task ATickIsADraftUntilItIsSavedAndAFailedSaveKeepsItForTheNextApply(string path)
    {
        string project = await LoadProject.CreateTwoPlateProjectAsync(TestData.NewScratchFolder("matrixcontaminants"), contaminatedRuns: true);

        var result = await Sta.RunAsync(async () =>
        {
            MainWindow window = ProjectWindow.Create();
            try
            {
                await ProjectWindow.OpenAsync(window, project);
                var matrix = ProjectWindow.Field<ProteinMatrixControl>(window, "ProteinMatrixTab");
                var grid = (DataGrid)matrix.FindName("ProteinMatrixGrid");
                var status = (TextBlock)matrix.FindName("StatusText");
                await ShowMatrixAsync(window, matrix);
                int updates = 0;
                matrix.ContaminantsUpdated += (_, _) => updates++;

                // A tick's effects are synchronous: the draft, the row and the status line change in the handler.
                TickThrough(path, matrix, grid);
                var inUseAfterTick = matrix.ContaminantIds.OrderBy(p => p).ToArray();
                string statusAfterTick = status.Text;

                await ExecuteAsync(project, "CREATE TRIGGER refuse_contaminants BEFORE INSERT ON protein_contaminants BEGIN SELECT RAISE(ABORT, 'disk full'); END;");
                await matrix.ApplyContaminantsAsync();
                var inUseAfterFailure = matrix.ContaminantIds.OrderBy(p => p).ToArray();
                bool tickKept = (bool)Row(grid, Ticked)["Contaminant"];
                string statusAfterFailure = status.Text;
                int updatesAfterFailure = updates;

                await ExecuteAsync(project, "DROP TRIGGER refuse_contaminants;");
                await matrix.ApplyContaminantsAsync();
                return (inUseAfterTick, statusAfterTick, inUseAfterFailure, tickKept, statusAfterFailure, updatesAfterFailure,
                        InUseAfterRetry: matrix.ContaminantIds.OrderBy(p => p).ToArray(), StatusAfterRetry: status.Text,
                        UpdatesAfterRetry: updates);
            }
            finally
            {
                window.Close();
            }
        });

        var saved = await new ProjectDatabaseService(project).LoadContaminantsAsync();
        SqlitePools.Release(project);

        // A tick changes only the draft: the set the analyses use is still the saved one, and the change shows as pending.
        Assert.Equal(new[] { LoadProject.Contaminant }, result.inUseAfterTick);
        Assert.Contains("1 contaminant change not applied", result.statusAfterTick);
        // The save fails: nothing in use changes, nobody is told of new contaminants, the tick stays as a pending change.
        Assert.Equal(new[] { LoadProject.Contaminant }, result.inUseAfterFailure);
        Assert.Equal(0, result.updatesAfterFailure);
        Assert.True(result.tickKept);
        Assert.Contains("1 contaminant change not applied", result.statusAfterFailure);
        // Applied again once the database takes writes.
        Assert.Equal(new[] { LoadProject.Contaminant, Ticked }, result.InUseAfterRetry);
        Assert.Equal(1, result.UpdatesAfterRetry);
        Assert.DoesNotContain("not applied", result.StatusAfterRetry);
        Assert.Equal(new[] { LoadProject.Contaminant, Ticked }, saved.OrderBy(p => p));
    }

    [Fact]
    public async Task ATickNotAppliedStaysThroughAFastaImportAndIsNotInUse()
    {
        string folder = TestData.NewScratchFolder("matrixcontaminants");
        string project = await LoadProject.CreateTwoPlateProjectAsync(folder, contaminatedRuns: true);
        string fasta = Fasta(folder);

        var result = await Sta.RunAsync(async () =>
        {
            MainWindow window = ProjectWindow.Create();
            try
            {
                await ProjectWindow.OpenAsync(window, project);
                var matrix = ProjectWindow.Field<ProteinMatrixControl>(window, "ProteinMatrixTab");
                var grid = (DataGrid)matrix.FindName("ProteinMatrixGrid");
                await ShowMatrixAsync(window, matrix);
                TickThrough("checkbox", matrix, grid);
                await (Task)typeof(MainWindow).GetMethod("ImportFastaFileAsync", Instance)!.Invoke(window, [fasta])!;
                await matrix.WhenBuilt;
                return (Ticked: (bool)Row(grid, Ticked)["Contaminant"], InUse: matrix.ContaminantIds.OrderBy(p => p).ToArray());
            }
            finally
            {
                window.Close();
            }
        });

        Assert.True(result.Ticked);
        Assert.Equal(new[] { LoadProject.Contaminant }, result.InUse);
    }
}
