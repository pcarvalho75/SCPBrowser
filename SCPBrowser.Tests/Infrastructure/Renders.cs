using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace SCPBrowser.Tests.Infrastructure;

/// <summary>
/// Draws a window's content or a control to a PNG without showing anything: the element is laid out at a fixed size
/// on the shared STA thread and rendered off screen. The pictures go to the folder named by
/// <c>SCPBROWSER_RENDERS</c>, for a person to look at, or to a scratch folder when the variable is unset.
/// Call from inside <see cref="Sta.Run(Action)"/>.
/// </summary>
public static class Renders
{
    public const string FolderVariable = "SCPBROWSER_RENDERS";

    private static readonly Lazy<string> ScratchFolder = new(() => TestData.NewScratchFolder("renders"));

    /// <summary>The folder the pictures are written to.</summary>
    public static string Folder
    {
        get
        {
            string? folder = Environment.GetEnvironmentVariable(FolderVariable);
            if (string.IsNullOrWhiteSpace(folder))
                return ScratchFolder.Value;
            Directory.CreateDirectory(folder);
            return folder;
        }
    }

    /// <summary>
    /// The content of a window that is never shown, taken out of it so that it can be laid out on its own; the
    /// window's resources go with it.
    /// </summary>
    public static FrameworkElement TakeContent(Window window)
    {
        var content = (FrameworkElement)window.Content;
        window.Content = null;
        content.Resources.MergedDictionaries.Add(window.Resources);
        return content;
    }

    /// <summary>
    /// The items of a menu moved into a context menu that is laid out on its own, never opened: the submenu as the
    /// user sees it with a project open, every item enabled. The menu loses its items.
    /// </summary>
    public static FrameworkElement SubmenuOf(MenuItem parent)
    {
        var items = parent.Items.Cast<object>().ToList();
        parent.Items.Clear();
        var menu = new ContextMenu();
        foreach (object item in items)
        {
            if (item is MenuItem menuItem)
                menuItem.IsEnabled = true;
            menu.Items.Add(item);
        }
        return menu;
    }

    /// <summary>Lays <paramref name="element"/> out at the size it asks for and writes it to <c>name.png</c>; returns the path.</summary>
    public static string Save(FrameworkElement element, string name)
    {
        element.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        return Save(element, name, element.DesiredSize.Width, element.DesiredSize.Height);
    }

    /// <summary>
    /// As <see cref="Save(FrameworkElement, string, double, double)"/>, after letting the dispatcher finish what the
    /// first layout queued (a data grid's star columns, for one) and laying out again. Call from
    /// <see cref="Sta.RunAsync(Func{Task})"/>.
    /// </summary>
    public static async Task<string> SaveAsync(FrameworkElement element, string name, double width, double height)
    {
        Layout(element, width, height);
        await Dispatcher.Yield(DispatcherPriority.ContextIdle);
        return Save(element, name, width, height);
    }

    /// <summary>Lays <paramref name="element"/> out at the given size and writes it to <c>name.png</c>; returns the path.</summary>
    public static string Save(FrameworkElement element, string name, double width, double height)
    {
        Layout(element, width, height);

        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(width), (int)Math.Ceiling(height), 96, 96, PixelFormats.Pbgra32);
        var background = new DrawingVisual();
        using (var context = background.RenderOpen())
            context.DrawRectangle(Brushes.White, null, new Rect(0, 0, width, height));
        bitmap.Render(background);
        bitmap.Render(element);

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        string path = Path.Combine(Folder, name + ".png");
        using (var stream = File.Create(path))
            encoder.Save(stream);
        return path;
    }

    private static void Layout(FrameworkElement element, double width, double height)
    {
        element.Measure(new Size(width, height));
        element.Arrange(new Rect(0, 0, width, height));
        element.UpdateLayout();
    }
}
