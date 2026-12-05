using System.Reflection;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using Microsoft.Data.Sqlite;
using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Classification;
using SCPBrowser.Tests.Views;

namespace SCPBrowser.Tests.Load;

/// <summary>
/// Small project files and window probes for the tests of the load and classify path. The window itself is opened with
/// <see cref="State.ProjectWindow"/>; every member that touches it runs on the STA thread.
/// </summary>
internal static class LoadProject
{
    private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    /// <summary>Name of the plate that holds the second half of the runs in <see cref="CreateTwoPlateProjectAsync"/>.</summary>
    public const string SecondPlate = "Second plate";

    /// <summary>Runs, and genes per run, of <see cref="CreateTwoPlateProjectAsync"/>.</summary>
    public const int Runs = 24, Genes = 120;

    /// <summary>
    /// A project in <paramref name="folder"/> the main window opens as it opens any other: a DIA-NN style report of
    /// <see cref="Runs"/> runs in its imports folder, half of the runs on "Plate 1" and half on <see cref="SecondPlate"/>
    /// (two runs of each, so each plate holds both classes), a two-class reference (A, B) over the report's genes, and a
    /// protein cutoff of 0 so the Explorer draws every run. Returns the path of project.db.
    /// </summary>
    public static async Task<string> CreateTwoPlateProjectAsync(string folder)
    {
        string project = Path.Combine(folder, "project.db");
        await new ProjectDatabaseService(project).CreateProjectAsync("load test", "");
        await new ProjectDatabaseService(project).SetSettingAsync("ProteinCutoff", "0");

        var plates = new PlateService(project);
        int plate1 = await plates.CreatePlateAsync(new PlateInfo { PlateName = "Plate 1" });
        int plate2 = await plates.CreatePlateAsync(new PlateInfo { PlateName = SecondPlate });

        string[] runs = Enumerable.Range(0, Runs).Select(r => $"run{r:D2}").ToArray();
        var rows = new List<ReportRow>();
        for (int r = 0; r < Runs; r++)
            for (int g = 0; g < Genes; g++)
            {
                // Class A (even runs) is higher on every third gene, class B (odd runs) on the next one.
                double lift = (g % 3) == r % 2 ? 3.0 : 1.0;
                rows.Add(new ReportRow(runs[r], $"P{g:D4}", $"PEPTIDE{g:D4}K", 1000.0 * (Genes - g) * lift + 7 * r,
                    Genes: TestProjects.Gene(g)));
            }
        string imports = Path.Combine(folder, "imports");
        Directory.CreateDirectory(imports);
        await SyntheticReport.WriteAsync(Path.Combine(imports, "report.parquet"), rows);
        await SyntheticReport.StoreImportAsync(project, "report.parquet", plate1,
            runs.Select((run, r) => (run, plate: (r / 2) % 2 == 0 ? plate1 : plate2)).ToDictionary(p => p.run, p => p.plate));

        TranscriptomicDatabase reference = TestProjects.Reference(Enumerable.Range(0, Genes).Select(TestProjects.Gene).ToList());
        await new ReferenceDataService().WriteTranscriptomicDataAsync(project, new ParsedTranscriptomicData
        {
            CellTypeProfiles = reference.CellTypeProfiles.Values.ToList(),
            CellTypeMetadata = reference.CellTypeMetadata.Values.ToList(),
            ExpressionScale = reference.ExpressionScale,
            DetectionScale = reference.DetectionScale,
        });
        SqliteConnection.ClearAllPools();
        return project;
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

    /// <summary>A field of a window or control, by the name its XAML or its code gives it.</summary>
    public static T Field<T>(object owner, string name) where T : class =>
        owner.GetType().GetField(name, Instance)?.GetValue(owner) as T
        ?? throw new InvalidOperationException($"{owner.GetType().Name}.{name} not found.");

    /// <summary>The window's filter service.</summary>
    public static DataFilterService Filters(MainWindow window) => Field<DataFilterService>(window, "_dataFilterService");

    /// <summary>
    /// Ticks or unticks a plate the way a click on its button does (the button's Checked or Unchecked handler raises the
    /// selection change), then waits until the filter pass it starts has replaced the plate-filtered data and the
    /// Explorer has finished drawing.
    /// </summary>
    public static async Task SetPlateTickedAsync(MainWindow window, string plateName, bool ticked)
    {
        var plates = Field<PlateFilterControl>(window, "PlateFilterControl");
        plates.UpdateLayout();
        ToggleButton button = Descendants<ToggleButton>(plates)
            .Single(b => b.DataContext is PlateFilterItem item && item.PlateName == plateName);
        DataFilterService filters = Filters(window);
        ProteomicsData? before = filters.PlateFilteredData;

        button.IsChecked = ticked;

        var limit = System.Diagnostics.Stopwatch.StartNew();
        while (ReferenceEquals(filters.PlateFilteredData, before) && limit.Elapsed < TimeSpan.FromSeconds(60))
            await Task.Delay(20);
        if (ReferenceEquals(filters.PlateFilteredData, before))
            throw new TimeoutException($"No filter pass ran after setting plate '{plateName}' to {ticked}.");
        // The handler raises the Explorer's refresh after the pass; give it the dispatcher, then wait for the drawing.
        await Task.Delay(100);
        await Field<PeptideTicControl>(window, "PeptideTicTab").WhenChartIdleAsync();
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
