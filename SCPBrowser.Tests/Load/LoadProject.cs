using System.Reflection;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using Microsoft.Data.Sqlite;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;
using SCPBrowser.Tests.State;

namespace SCPBrowser.Tests.Load;

/// <summary>
/// Project copies and window probes for the tests of the load and classify path. The window itself is opened with
/// <see cref="ProjectWindow"/>; every member that touches it runs on the STA thread.
/// </summary>
internal static class LoadProject
{
    private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    /// <summary>Name of the plate <see cref="SplitIntoTwoPlates"/> adds.</summary>
    public const string SecondPlate = "Second plate";

    /// <summary>
    /// Writes a count-table reference profile into <paramref name="projectDbPath"/> with the app's own importer, built
    /// from the GroundTruth2 matrix: the 90 cells of the five benchmark classes, each value divided by 1000 and
    /// truncated to a count. It gives the project a loaded reference; it is not a benchmark reference.
    /// </summary>
    public static async Task WriteGroundTruth2ReferenceAsync(string folder, string projectDbPath)
    {
        ProteomicsData data = Classification.GroundTruth2.Data;
        var classes = new HashSet<string>(Classification.GroundTruth2.Classes, StringComparer.OrdinalIgnoreCase);
        List<string> cells = data.RawFileNames
            .Where(r => data.BiologicalConditionPerFile.TryGetValue(r, out string? c) && c != null && classes.Contains(c))
            .ToList();

        string expression = Path.Combine(folder, "reference_counts.tsv");
        using (var writer = new StreamWriter(expression))
        {
            writer.WriteLine("Gene\t" + string.Join('\t', cells));
            foreach (string gene in data.ProteinQuantMatrix.Keys.OrderBy(g => g, StringComparer.Ordinal))
            {
                Dictionary<string, double> values = data.ProteinQuantMatrix[gene];
                writer.WriteLine(gene + "\t" + string.Join('\t', cells.Select(c =>
                    values.TryGetValue(c, out double v) && v > 0
                        ? ((long)(v / 1000)).ToString(System.Globalization.CultureInfo.InvariantCulture)
                        : "0")));
            }
        }

        string metadata = Path.Combine(folder, "reference_cells.tsv");
        File.WriteAllLines(metadata, new[] { "CellID\tAge\tSex\tBatch\tCellType" }
            .Concat(cells.Select(c => $"{c}\tNA\tNA\tb1\t{data.BiologicalConditionPerFile[c]}")));

        await TranscriptomicConverterUtility.ConvertTsvToSqliteAsync(expression, metadata, projectDbPath);
        SqliteConnection.ClearAllPools();
    }

    /// <summary>
    /// Adds a plate named <see cref="SecondPlate"/> to the project and moves every run with an even id onto it, so
    /// each plate holds about half of the runs. Returns the number of runs moved.
    /// </summary>
    public static int SplitIntoTwoPlates(string projectDbPath)
    {
        using var connection = new SqliteConnection($"Data Source={projectDbPath};Pooling=False");
        connection.Open();
        using var tx = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = tx;
        command.CommandText = @"
            INSERT INTO plates (project_id, plate_name) VALUES ((SELECT project_id FROM project_info LIMIT 1), $name);
            UPDATE raw_files SET plate_id = last_insert_rowid() WHERE raw_file_id % 2 = 0;";
        command.Parameters.AddWithValue("$name", SecondPlate);
        command.ExecuteNonQuery();
        command.CommandText = "SELECT changes()";
        int moved = Convert.ToInt32(command.ExecuteScalar());
        tx.Commit();
        return moved;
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
