using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using Microsoft.Data.Sqlite;
using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Classification;
using SCPBrowser.Tests.State;
using SCPBrowser.Tests.Views;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Load;

/// <summary>
/// Small project files and window probes for the tests of the load and classify path. The window itself is opened with
/// <see cref="ProjectWindow"/>; every member that touches it runs on the STA thread.
/// </summary>
internal static class LoadProject
{
    /// <summary>Name of the plate that holds the second half of the runs in <see cref="CreateTwoPlateProjectAsync"/>.</summary>
    public const string SecondPlate = "Second plate";

    /// <summary>Runs, and genes per run, of <see cref="CreateTwoPlateProjectAsync"/>.</summary>
    public const int Runs = 24, Genes = 120;

    /// <summary>The protein marked as a contaminant in a project made with contaminated runs.</summary>
    public const string Contaminant = "P0000";

    /// <summary>
    /// The runs (every fourth) whose contaminant makes up most of the signal in a project made with contaminated runs:
    /// their contaminant ratio is above 0.6, every other run's below 0.05.
    /// </summary>
    public static IReadOnlyList<string> ContaminatedRuns =>
        Enumerable.Range(0, Runs).Where(r => r % 4 == 3).Select(RunName).ToList();

    private static string RunName(int r) => $"run{r:D2}";

    /// <summary>
    /// A project in <paramref name="folder"/> the main window opens as it opens any other: a DIA-NN style report of
    /// <see cref="Runs"/> runs in its imports folder, half of the runs on "Plate 1" and half on <see cref="SecondPlate"/>
    /// (two runs of each, so each plate holds both classes), a two-class reference (A, B) over the report's genes, and a
    /// protein cutoff of 0 so the Explorer draws every run. With <paramref name="contaminatedRuns"/> the protein
    /// <see cref="Contaminant"/> is marked as a contaminant and is 200 times higher in <see cref="ContaminatedRuns"/>.
    /// Its cells have the calls an import gives them (<see cref="ClassifyAsImportedAsync"/>). Without
    /// <paramref name="withReference"/> the project has no reference profile, like a project classified by marker classes
    /// alone, and no calls. Returns the path of project.db.
    /// </summary>
    public static async Task<string> CreateTwoPlateProjectAsync(string folder, bool contaminatedRuns = false,
        bool withReference = true, IReadOnlyList<string>? referenceClasses = null)
    {
        string project = Path.Combine(folder, "project.db");
        await new ProjectDatabaseService(project).CreateProjectAsync("load test", "");
        await new ProjectDatabaseService(project).SetSettingAsync("ProteinCutoff", "0");

        var plates = new PlateService(project);
        int plate1 = await plates.CreatePlateAsync(new PlateInfo { PlateName = "Plate 1" });
        int plate2 = await plates.CreatePlateAsync(new PlateInfo { PlateName = SecondPlate });

        string[] runs = Enumerable.Range(0, Runs).Select(RunName).ToArray();
        var rows = new List<ReportRow>();
        for (int r = 0; r < Runs; r++)
            for (int g = 0; g < Genes; g++)
            {
                // Class A (even runs) is higher on every third gene, class B (odd runs) on the next one.
                double lift = (g % 3) == r % 2 ? 3.0 : 1.0;
                if (contaminatedRuns && g == 0 && r % 4 == 3)
                    lift *= 200;
                rows.Add(new ReportRow(runs[r], $"P{g:D4}", $"PEPTIDE{g:D4}K", 1000.0 * (Genes - g) * lift + 7 * r,
                    Genes: TestProjects.Gene(g)));
            }
        string imports = Path.Combine(folder, "imports");
        Directory.CreateDirectory(imports);
        await SyntheticReport.WriteAsync(Path.Combine(imports, "report.parquet"), rows);
        await SyntheticReport.StoreImportAsync(project, "report.parquet", plate1,
            runs.Select((run, r) => (run, plate: (r / 2) % 2 == 0 ? plate1 : plate2)).ToDictionary(p => p.run, p => p.plate));

        if (withReference)
        {
            var features = Enumerable.Range(0, Genes).Select(TestProjects.Gene).ToList();
            TranscriptomicDatabase reference = referenceClasses == null
                ? TestProjects.Reference(features)
                : TwoProfileReference(features, referenceClasses);
            await new ReferenceDataService().WriteTranscriptomicDataAsync(project, new ParsedTranscriptomicData
            {
                CellTypeProfiles = reference.CellTypeProfiles.Values.ToList(),
                CellTypeMetadata = reference.CellTypeMetadata.Values.ToList(),
                ExpressionScale = reference.ExpressionScale,
                DetectionScale = reference.DetectionScale,
            });
        }
        if (contaminatedRuns)
        {
            var db = new ProjectDatabaseService(project);
            await db.EnsureProteinContaminantsTableExistsAsync();
            await db.SaveContaminantsAsync(new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Contaminant });
        }
        if (withReference)
            await ClassifyAsImportedAsync(project);
        SqlitePools.Release(project);
        return project;
    }

    /// <summary>The data of the project's reports, as an open reads it.</summary>
    public static Task<ProteomicsData> ReportsAsync(string project) =>
        new ParquetDataService(project).LoadMultipleParquetFilesAsync(
            Directory.GetFiles(Path.Combine(Path.GetDirectoryName(project)!, "imports"), "*.parquet").Order(StringComparer.Ordinal).ToList(),
            ColumnMapping.CreateDiannDefault());

    /// <summary>
    /// Gives every run of the project's reports a stored call, as the load after their import does: an open shows the calls
    /// a project holds and makes none. <paramref name="data"/> stands in for the reports of a project that has none.
    /// </summary>
    public static async Task ClassifyAsImportedAsync(string project, ProteomicsData? data = null)
    {
        data ??= await ReportsAsync(project);
        var settings = await ClassificationSettingsStore.LoadAsync(project);
        var manager = new CellTypeClassificationManager();
        await manager.LoadDatabaseAsync(project);
        await manager.GetOrComputePredictionsAsync(data, project, importId: 1, keyMarkers: settings.MarkersToApply,
            excludedCellTypes: settings.ExcludedCellTypes, priorWeights: settings.PriorWeights, markerOptions: settings.MarkerOptions);
        SqlitePools.Release(project);
    }

    /// <summary>
    /// A reference whose first class has the profile TestProjects.Reference gives class A and whose other classes have
    /// the profile it gives B, under the given class names.
    /// </summary>
    private static TranscriptomicDatabase TwoProfileReference(IReadOnlyList<string> features, IReadOnlyList<string> classes)
    {
        var shapes = TestProjects.Reference(features);
        var db = new TranscriptomicDatabase();
        for (int c = 0; c < classes.Count; c++)
        {
            var shape = shapes.CellTypeProfiles[c == 0 ? "A" : "B"];
            var profile = new CellTypeProfile { CellType = classes[c], CellCount = shape.CellCount };
            foreach (var (gene, level) in shape.MedianExpression)
            {
                profile.MedianExpression[gene] = level;
                profile.MeanExpression[gene] = shape.MeanExpression[gene];
                profile.PercentExpressing[gene] = shape.PercentExpressing[gene];
            }
            db.CellTypeProfiles[classes[c]] = profile;
            db.CellTypeMetadata[classes[c]] = new CellTypeMetadata { CellType = classes[c], CellCount = shape.CellCount, GenesExpressed = features.Count };
        }
        return db;
    }

    /// <summary>
    /// Stores labels for the project's runs as the marker classifier stores them (tagged with its method), and returns
    /// them: run i of <see cref="Runs"/> is "Alpha" when i is divisible by 3, "Beta" when i mod 3 is 1, else "Unassigned".
    /// </summary>
    public static async Task<Dictionary<string, string>> StoreMarkerLabelsAsync(string projectDbPath)
    {
        var labels = Enumerable.Range(0, Runs).ToDictionary(RunName,
            r => r % 3 == 0 ? "Alpha" : r % 3 == 1 ? "Beta" : MarkerClassificationService.Unassigned);
        var predictions = labels.ToDictionary(kv => kv.Key, kv => new CellTypePredictionResult
        {
            TopCellType = kv.Value,
            Confidence = 1.0,
            ScorerMethod = MarkerClassificationService.MarkerScorerMethod,
        });
        await new CellTypeClassificationService(projectDbPath)
            .SaveCellTypeClassificationsAsync(predictions, MarkerClassificationService.MarkerScorerMethod);
        SqlitePools.Release(projectDbPath);
        return labels;
    }

    /// <summary>Run names in the project's table of stored cell-type labels.</summary>
    public static HashSet<string> StoredLabelRuns(string projectDbPath)
    {
        using var connection = new SqliteConnection($"Data Source={projectDbPath};Mode=ReadOnly;Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = @"SELECT rf.raw_file_name FROM raw_file_cell_type_classifications c
                                JOIN raw_files rf ON rf.raw_file_id = c.raw_file_id";
        var runs = new HashSet<string>(StringComparer.Ordinal);
        using var reader = command.ExecuteReader();
        while (reader.Read())
            runs.Add(reader.GetString(0));
        return runs;
    }

    /// <summary>
    /// Opens <paramref name="projectDbPath"/> as <see cref="ProjectWindow.OpenAsync"/> does, and fails with the program's
    /// own words when the open raised an error or a warning (the hidden window records them instead of showing them).
    /// </summary>
    public static async Task OpenAsync(MainWindow window, string projectDbPath)
    {
        using var openMessages = TestMessages.Start();
        await ProjectWindow.OpenAsync(window, projectDbPath);
        var problems = openMessages.Where(m => m.IsProblem).ToList();
        if (problems.Count > 0)
            throw new InvalidOperationException("The open raised: " + string.Join(" | ", problems.Select(m => $"{m.Caption}: {m.Text}")));
    }

    /// <summary>
    /// The longest any wait of these tests lasts: far beyond what machine load stretches a step to, so only a condition
    /// that never comes reaches it. A wait leaves as soon as its condition holds, so a passing test is no slower.
    /// </summary>
    public static readonly TimeSpan Ceiling = TimeSpan.FromMinutes(5);

    /// <summary>Polls <paramref name="condition"/> until it holds or <see cref="Ceiling"/> passes; returns whether it holds.</summary>
    public static async Task<bool> UntilAsync(Func<bool> condition)
    {
        var limit = System.Diagnostics.Stopwatch.StartNew();
        while (!condition() && limit.Elapsed < Ceiling)
            await Task.Delay(20);
        return condition();
    }

    /// <summary>As <see cref="UntilAsync(Func{bool})"/> for a condition that is read asynchronously.</summary>
    public static async Task<bool> UntilAsync(Func<Task<bool>> condition)
    {
        var limit = System.Diagnostics.Stopwatch.StartNew();
        while (!await condition() && limit.Elapsed < Ceiling)
            await Task.Delay(20);
        return await condition();
    }

    /// <summary>The window's filter service.</summary>
    public static DataFilterService Filters(MainWindow window) => ProjectWindow.Field<DataFilterService>(window, "_dataFilterService");

    /// <summary>
    /// Ticks or unticks a plate the way a click on its button does (the button's Checked or Unchecked handler raises the
    /// selection change), then waits until the filter pass it starts has replaced the plate-filtered data and the
    /// Explorer has finished drawing.
    /// </summary>
    public static async Task SetPlateTickedAsync(MainWindow window, string plateName, bool ticked)
    {
        var plates = ProjectWindow.Field<PlateFilterControl>(window, "PlateFilterControl");
        plates.UpdateLayout();
        ToggleButton button = Descendants<ToggleButton>(plates)
            .Single(b => b.DataContext is PlateFilterItem item && item.PlateName == plateName);
        DataFilterService filters = Filters(window);
        ProteomicsData? before = filters.PlateFilteredData;

        button.IsChecked = ticked;

        if (!await UntilAsync(() => !ReferenceEquals(filters.PlateFilteredData, before)))
            throw new TimeoutException($"No filter pass ran after setting plate '{plateName}' to {ticked}.");
        // After the pass the window hands the Explorer its data (the protein-cutoff copy, or the filtered data): wait
        // until the Explorer holds that data, then for the drawing it started.
        var explorer = ProjectWindow.Field<PeptideTicControl>(window, "PeptideTicTab");
        if (!await UntilAsync(() => ReferenceEquals(explorer.GetCurrentData(), filters.ProteinCutoffFilteredData ?? filters.FilteredData)))
            throw new TimeoutException($"The Explorer was not given the filter pass's data after setting plate '{plateName}' to {ticked}.");
        await explorer.WhenChartIdleAsync();
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(root, i);
            if (child is T match)
                yield return match;
            foreach (T deeper in Descendants<T>(child))
                yield return deeper;
        }
    }
}
