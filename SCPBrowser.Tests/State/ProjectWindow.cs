using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.State;

/// <summary>
/// The real main window, shown off screen on the shared STA thread, with a project opened the way the Open command
/// opens it. Every member that touches the window must be called on the STA thread (inside <see cref="Sta.RunAsync(Func{Task})"/>).
/// </summary>
internal static class ProjectWindow
{
    private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    /// <summary>
    /// Copies the GroundTruth2 project and its gene matrix into <paramref name="folder"/> in the layout the app expects
    /// (project.db beside an imports folder) and returns the path of the copied project.db.
    /// </summary>
    public static string CopyGroundTruth2(string folder)
    {
        string imports = Path.Combine(folder, "imports");
        Directory.CreateDirectory(imports);
        string project = Path.Combine(folder, "project.db");
        File.Copy(TestData.RequireFile("groundtruth2", "project.db"), project);
        File.Copy(TestData.RequireFile("groundtruth2", "diann_result.xlsx"), Path.Combine(imports, "diann_result.xlsx"));
        return project;
    }

    /// <summary>
    /// Writes a count-table reference profile into <paramref name="projectDbPath"/> with the app's own importer, built
    /// from the GroundTruth2 matrix itself: the 90 cells of the five benchmark classes, each value divided by 1000 and
    /// truncated to a count. It exists so that a project opens with a loaded reference; it is not a benchmark reference.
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
                    values.TryGetValue(c, out double v) && v > 0 ? ((long)(v / 1000)).ToString(System.Globalization.CultureInfo.InvariantCulture) : "0")));
            }
        }

        string metadata = Path.Combine(folder, "reference_cells.tsv");
        File.WriteAllLines(metadata, new[] { "CellID\tAge\tSex\tBatch\tCellType" }
            .Concat(cells.Select(c => $"{c}\tNA\tNA\tb1\t{data.BiologicalConditionPerFile[c]}")));

        await TranscriptomicConverterUtility.ConvertTsvToSqliteAsync(expression, metadata, projectDbPath);
    }

    /// <summary>Rows in the project's table of stored cell-type labels.</summary>
    public static long StoredLabelCount(string projectDbPath)
    {
        using var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={projectDbPath};Mode=ReadOnly;Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM raw_file_cell_type_classifications";
        return (long)command.ExecuteScalar()!;
    }

    /// <summary>A field of a control, by the name its XAML gives it.</summary>
    public static T Field<T>(object owner, string name) where T : class =>
        owner.GetType().GetField(name, Instance)?.GetValue(owner) as T
        ?? throw new InvalidOperationException($"{owner.GetType().Name}.{name} not found.");

    /// <summary>Creates the main window and shows it off screen, so that it has a layout and keyboard input routes to it.</summary>
    public static MainWindow Show()
    {
        var window = new MainWindow
        {
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -12000,
            Top = -12000,
            ShowActivated = false,
            ShowInTaskbar = false,
        };
        window.Show();
        return window;
    }

    /// <summary>Starts opening <paramref name="projectDbPath"/> through the same method the Open Project command calls.</summary>
    public static Task OpenAsync(MainWindow window, string projectDbPath)
    {
        MethodInfo open = typeof(MainWindow).GetMethod("OpenProjectAsync", Instance)
            ?? throw new InvalidOperationException("MainWindow.OpenProjectAsync not found.");
        return (Task)open.Invoke(window, [projectDbPath])!;
    }

    /// <summary>The top-level items of the window's menu bar (File, Import, Utils, Help).</summary>
    public static IReadOnlyList<MenuItem> TopMenus(MainWindow window)
    {
        Menu menu = FindLogical<Menu>(window) ?? throw new InvalidOperationException("The main window has no menu bar.");
        return menu.Items.OfType<MenuItem>().ToList();
    }

    /// <summary>
    /// Presses <paramref name="key"/> on the window as the keyboard would: the key-down event routes through the window,
    /// where its key bindings run their command only if the command can execute.
    /// </summary>
    public static void PressKey(Window window, Key key)
    {
        PresentationSource source = PresentationSource.FromVisual(window)
            ?? throw new InvalidOperationException("The window is not shown.");
        var preview = new KeyEventArgs(Keyboard.PrimaryDevice, source, Environment.TickCount, key)
        {
            RoutedEvent = Keyboard.PreviewKeyDownEvent,
        };
        window.RaiseEvent(preview);
        if (preview.Handled)
            return;
        window.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, source, Environment.TickCount, key)
        {
            RoutedEvent = Keyboard.KeyDownEvent,
        });
    }

    private static T? FindLogical<T>(DependencyObject root) where T : DependencyObject
    {
        foreach (object child in LogicalTreeHelper.GetChildren(root))
        {
            if (child is T found)
                return found;
            if (child is DependencyObject node && FindLogical<T>(node) is T deeper)
                return deeper;
        }
        return null;
    }
}
