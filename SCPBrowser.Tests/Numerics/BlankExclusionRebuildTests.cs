using System.Globalization;
using System.Reflection;
using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.Load;
using SCPBrowser.Tests.State;
using SCPBrowser.Tests.Views;

namespace SCPBrowser.Tests.Numerics;

/// <summary>
/// A blank excluded or restored by hand changes which blanks estimate the background, so the cleaned data the analyses
/// start from is rebuilt at once: after each change it equals a fresh background removal with the blanks then excluded,
/// whichever way the change came (the histogram, its clear button, the Cell Plate Viewer's discards, a restore), and the
/// stored labels are marked for reclassification. Excluding a run that is not a blank keeps the cleaned data as it was.
/// </summary>
[Collection(TimingLogCollection.Name)] // serial with the other tests that open the main window
public sealed class BlankExclusionRebuildTests : IDisposable
{
    private const string CleanBlank = "blank1", ContaminatedBlank = "blank2";
    private static readonly string[] Cells = Enumerable.Range(1, 6).Select(i => $"cell{i}").ToArray();
    // In both blanks and every cell: frequent background whichever blanks are used.
    private const string Background = "PBG";
    // In the contaminated blank and every cell: in half of two blanks (frequent, removed), in none of one (kept).
    private static readonly string[] Carryover = { "PX1", "PX2", "PX3" };
    private static readonly string[] CellProteins = Enumerable.Range(1, 10).Select(i => $"PC{i:D2}").ToArray();

    private readonly string _folder = TestData.NewScratchFolder("blankexclusion");

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static NegativeControlSettings Settings(bool keepBlanks) => new()
    {
        Conditions = ["Blank"],
        RemovalEnabled = true,
        UseFrequency = true,
        MinFraction = 0.5,
        UseIntensity = false,
        PerPlate = false,
        ExcludeBlankRunsFromAnalysis = !keepBlanks,
    };

    [Fact]
    public void BlankSelectionChanges_OnlyWhenTheBlanksThatEstimateTheBackgroundChange()
    {
        var data = new ProteomicsData();
        foreach (string run in new[] { CleanBlank, ContaminatedBlank, "blank3" }.Concat(Cells))
        {
            data.RawFileNames.Add(run);
            data.BiologicalConditionPerFile[run] = run.StartsWith("blank", StringComparison.Ordinal) ? "Blank" : "Cells";
            data.ProteinsPerFile[run] = new[] { Background };
        }
        var settings = Settings(keepBlanks: false);
        settings.LeftOutRuns = ["blank3"];
        var none = new HashSet<string>(StringComparer.Ordinal);
        var plan = BackgroundRemovalService.BuildPlan(data, settings, null, null, none);

        Assert.False(BackgroundRemovalService.BlankSelectionChanges(plan, none));
        Assert.True(BackgroundRemovalService.BlankSelectionChanges(plan, new HashSet<string> { ContaminatedBlank }));
        // A cell, or a blank the checklist already leaves out, changes nothing the estimate uses.
        Assert.False(BackgroundRemovalService.BlankSelectionChanges(plan, new HashSet<string> { Cells[0] }));
        Assert.False(BackgroundRemovalService.BlankSelectionChanges(plan, new HashSet<string> { "blank3" }));
        // Restoring an excluded blank changes it back.
        var excluded = new HashSet<string> { ContaminatedBlank };
        var planWithout = BackgroundRemovalService.BuildPlan(data, settings, null, null, excluded);
        Assert.True(BackgroundRemovalService.BlankSelectionChanges(planWithout, none));
        Assert.False(BackgroundRemovalService.BlankSelectionChanges(planWithout, excluded));
        // No removal, no estimate to go stale.
        settings.RemovalEnabled = false;
        var noRemoval = BackgroundRemovalService.BuildPlan(data, settings, null, null, none);
        Assert.False(BackgroundRemovalService.BlankSelectionChanges(noRemoval, excluded));
        Assert.False(BackgroundRemovalService.BlankSelectionChanges(null, excluded));
    }

    /// <summary>Blanks kept in the analyses: excluded from the histogram, then all exclusions cleared.</summary>
    [Fact]
    public async Task ExcludeAContaminatedBlankFromTheHistogramThenClear_TheCleanedDataFollows()
    {
        string project = await CreateProjectAsync(keepBlanks: true);
        Seen seen = null!;
        await Sta.RunAsync(async () =>
        {
            MainWindow window = ProjectWindow.Create();
            try
            {
                await LoadProject.OpenAsync(window, project);
                var main = ProjectWindow.Field<MainControl>(window, "MainControlTab");
                var opened = main.AnalysisData;

                // A cell excluded by hand: the blanks are the same, so the cleaned data is too.
                await ProjectWindow.RunActionAsync(window, new ScriptAction { Do = "excludeRun", Run = Cells[0], From = "histogram" });
                bool cellKeptData = ReferenceEquals(opened, main.AnalysisData);
                string? pendingAfterCell = await PendingAsync(project);

                await ProjectWindow.RunActionAsync(window, new ScriptAction { Do = "excludeRun", Run = ContaminatedBlank, From = "histogram" });
                var afterExclude = Snapshot(main, window);
                string? pendingAfterBlank = await PendingAsync(project);

                // The histogram's clear button, after its confirmation.
                typeof(MainWindow).GetMethod("MainControlTab_ClearExclusionsRequested", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(window, [main, EventArgs.Empty]);
                await ProjectWindow.RunActionAsync(window, new ScriptAction { Do = "wait", Value = 0 });
                var afterClear = Snapshot(main, window);

                seen = new Seen(Matrix(opened!), cellKeptData, pendingAfterCell, pendingAfterBlank, afterExclude, afterClear,
                    main.LoadedData!);
            }
            finally
            {
                window.Close();
            }
        });
        SqlitePools.Release(project);

        Assert.True(seen.CellKeptData, "excluding a cell rebuilt the cleaned data");
        Assert.NotEqual("True", seen.PendingAfterCell);
        // The scenario: with both blanks the carry-over is removed from the cells, without the contaminated one it stays.
        Assert.DoesNotContain(seen.Opened, line => line.StartsWith("PX1 cell1 ", StringComparison.Ordinal));
        Assert.Contains(seen.AfterExclude.Analysis, line => line.StartsWith("PX1 cell1 ", StringComparison.Ordinal));

        var settings = Settings(keepBlanks: true);
        Assert.Equal(Fresh(seen.Loaded, settings, ContaminatedBlank), seen.AfterExclude.Analysis);
        Assert.Equal(seen.AfterExclude.Analysis, seen.AfterExclude.Filtered);
        Assert.Equal("True", seen.PendingAfterBlank);
        Assert.Equal(Fresh(seen.Loaded, settings), seen.AfterClear.Analysis);
        Assert.Equal(seen.AfterClear.Analysis, seen.AfterClear.Filtered);
    }

    /// <summary>Blanks left out of the analyses (the default): discarded in the Cell Plate Viewer, then restored.</summary>
    [Fact]
    public async Task DiscardAContaminatedBlankInTheCellPlateViewerThenRestore_TheCleanedDataFollows()
    {
        string project = await CreateProjectAsync(keepBlanks: false);
        Seen seen = null!;
        await Sta.RunAsync(async () =>
        {
            MainWindow window = ProjectWindow.Create();
            try
            {
                await LoadProject.OpenAsync(window, project);
                var main = ProjectWindow.Field<MainControl>(window, "MainControlTab");
                var opened = main.AnalysisData;

                // What the viewer's discard does: it writes the project's table itself, then the window reads it again.
                await new ProjectDatabaseService(project).ExcludeRunAsync(ContaminatedBlank, DataFilterService.ExcludedByHandReason);
                var change = typeof(MainWindow).GetMethod("ChangeExclusionsAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
                await (Task)change.Invoke(window, [new Func<DataFilterService, ProjectDatabaseService, Task>(
                    (filters, database) => filters.ReloadExclusionsAsync(database))])!;
                await ProjectWindow.RunActionAsync(window, new ScriptAction { Do = "wait", Value = 0 });
                var afterExclude = Snapshot(main, window);
                string? pending = await PendingAsync(project);

                await ProjectWindow.RunActionAsync(window, new ScriptAction { Do = "restoreRun", Run = ContaminatedBlank, From = "histogram" });
                var afterRestore = Snapshot(main, window);

                seen = new Seen(Matrix(opened!), true, null, pending, afterExclude, afterRestore, main.LoadedData!);
            }
            finally
            {
                window.Close();
            }
        });
        SqlitePools.Release(project);

        Assert.DoesNotContain(seen.Opened, line => line.StartsWith("PX1 cell1 ", StringComparison.Ordinal));
        Assert.Contains(seen.AfterExclude.Analysis, line => line.StartsWith("PX1 cell1 ", StringComparison.Ordinal));

        var settings = Settings(keepBlanks: false);
        Assert.Equal(Fresh(seen.Loaded, settings, ContaminatedBlank), seen.AfterExclude.Analysis);
        Assert.Equal(seen.AfterExclude.Analysis, seen.AfterExclude.Filtered);
        Assert.Equal("True", seen.PendingAfterBlank);
        Assert.Equal(Fresh(seen.Loaded, settings), seen.AfterClear.Analysis);
        Assert.Equal(seen.AfterClear.Analysis, seen.AfterClear.Filtered);
    }

    private sealed record Snap(List<string> Analysis, List<string> Filtered);

    private sealed record Seen(List<string> Opened, bool CellKeptData, string? PendingAfterCell, string? PendingAfterBlank,
        Snap AfterExclude, Snap AfterClear, ProteomicsData Loaded);

    /// <summary>The analysis data, and the data the filter service gives the views.</summary>
    private static Snap Snapshot(MainControl main, MainWindow window) =>
        new(Matrix(main.AnalysisData!), Matrix(LoadProject.Filters(window).OriginalData!));

    private static async Task<string?> PendingAsync(string project) =>
        await new ProjectDatabaseService(project).GetSettingAsync("negctrl.ReclassifyPending");

    /// <summary>A fresh background removal of the loaded data with <paramref name="excluded"/> excluded by hand.</summary>
    private static List<string> Fresh(ProteomicsData loaded, NegativeControlSettings settings, params string[] excluded)
    {
        var plan = BackgroundRemovalService.BuildPlan(loaded, settings,
            loaded.RawFileNames.ToDictionary(r => r, _ => 1), new Dictionary<int, string> { [1] = "Plate 1" },
            new HashSet<string>(excluded, StringComparer.Ordinal));
        return Matrix(BackgroundRemovalService.Apply(loaded, plan).Cleaned!);
    }

    /// <summary>Every quantity of the matrix as "protein run value", in order.</summary>
    private static List<string> Matrix(ProteomicsData data) => data.ProteinQuantMatrix
        .SelectMany(p => p.Value.Select(r => $"{p.Key} {r.Key} {r.Value.ToString("R", CultureInfo.InvariantCulture)}"))
        .Order(StringComparer.Ordinal).ToList();

    /// <summary>
    /// A project of two blanks and six cells on one plate, its report in the imports folder, background removal on with
    /// the frequency rule over the whole project, and a protein cutoff of 0 so every run is drawn.
    /// </summary>
    private async Task<string> CreateProjectAsync(bool keepBlanks)
    {
        string project = Path.Combine(_folder, "project.db");
        await new ProjectDatabaseService(project).CreateProjectAsync("blank exclusion test", "");
        await new ProjectDatabaseService(project).SetSettingAsync("ProteinCutoff", "0");
        int plate = await new PlateService(project).CreatePlateAsync(new PlateInfo { PlateName = "Plate 1" });

        var rows = new List<ReportRow>();
        void Add(string run, string protein, double quantity) =>
            rows.Add(new ReportRow(run, protein, $"PEPTIDE{protein}K", quantity, Genes: "G" + protein));
        foreach (string run in new[] { CleanBlank, ContaminatedBlank }.Concat(Cells))
            Add(run, Background, 500);
        foreach (string protein in Carryover)
        {
            Add(ContaminatedBlank, protein, 800);
            foreach (string cell in Cells) Add(cell, protein, 3000);
        }
        for (int c = 0; c < Cells.Length; c++)
            for (int p = 0; p < CellProteins.Length; p++)
                Add(Cells[c], CellProteins[p], 10000 + 100 * p + c);

        string imports = Path.Combine(_folder, "imports");
        Directory.CreateDirectory(imports);
        await SyntheticReport.WriteAsync(Path.Combine(imports, "report.parquet"), rows);
        var service = new ParquetDataService(project);
        int importId = await service.InsertParquetImportAsync(new ParquetImportInfo
        {
            PlateId = plate,
            FileName = "report.parquet",
            FileHash = Guid.NewGuid().ToString("N"),
            ImportTimestamp = DateTime.Now,
        });
        await service.InsertRawFilesAsync(importId, new[] { CleanBlank, ContaminatedBlank }.Concat(Cells)
            .Select(run => new RawFileInfo
            {
                RawFileName = run,
                PlateId = plate,
                BiologicalCondition = run.StartsWith("blank", StringComparison.Ordinal) ? "Blank" : "Cells",
                ProteinCount = 1,
                PeptideCount = 1,
                TotalIonCurrent = 1000,
            }).ToList());
        await Settings(keepBlanks).SaveAsync(new ProjectDatabaseService(project));
        SqlitePools.Release(project);
        return project;
    }
}
