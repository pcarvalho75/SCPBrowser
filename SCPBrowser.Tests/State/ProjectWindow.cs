using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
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
