using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.State;

/// <summary>
/// The real main window, created hidden on the shared STA thread (it never appears on the desktop), with a project
/// opened the way the Open command opens it. Every member that touches the window must be called on the STA thread (inside <see cref="Sta.RunAsync(Func{Task})"/>).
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

    /// <summary>
    /// A member of a control or window by name: a field (as its XAML names it) or a property. The window's project
    /// members (_dataFilterService, _parquetService and the like) are properties that read the open project's session.
    /// </summary>
    public static T Field<T>(object owner, string name) where T : class =>
        (owner.GetType().GetField(name, Instance)?.GetValue(owner)
         ?? owner.GetType().GetProperty(name, Instance)?.GetValue(owner)) as T
        ?? throw new InvalidOperationException($"{owner.GetType().Name}.{name} not found.");

    /// <summary>
    /// Creates the main window hidden: it lays out and draws but never appears on the desktop, and from here on every
    /// message the program raises is recorded instead of shown (<see cref="AppMessageBox.Unattended"/>). It runs as a
    /// scripted window does, so opening a project does not write it to the recent projects, a user setting every test
    /// in the process shares.
    /// </summary>
    public static MainWindow Create()
    {
        AppMessageBox.Unattended = true;
        var window = MainWindow.CreateHidden();
        ((IScriptHost)window).BeginScript();
        return window;
    }

    /// <summary>Runs one script action on the window, through the same code a scripted run uses, and waits until it is idle.</summary>
    public static Task RunActionAsync(MainWindow window, ScriptAction action) => ((IScriptHost)window).RunActionAsync(action);

    /// <summary>Visible top-level windows of this process (the tests must leave none).</summary>
    public static int VisibleWindowsOfThisProcess() => VisibleWindowsOf((uint)Environment.ProcessId);

    /// <summary>Visible top-level windows of the process with this id.</summary>
    public static int VisibleWindowsOf(uint processId)
    {
        int count = 0;
        EnumWindows((hwnd, _) =>
        {
            GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid == processId && IsWindowVisible(hwnd))
                count++;
            return true;
        }, IntPtr.Zero);
        return count;
    }

    private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hwnd);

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
    /// where its key bindings run their command only if the command can execute. Works on the hidden window.
    /// </summary>
    public static void PressKey(Window window, Key key)
    {
        // A hidden window has a handle but may not report a presentation source through the visual tree.
        PresentationSource source = PresentationSource.FromVisual(window)
            ?? System.Windows.Interop.HwndSource.FromHwnd(new System.Windows.Interop.WindowInteropHelper(window).Handle)
            ?? throw new InvalidOperationException("The window has no handle.");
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
