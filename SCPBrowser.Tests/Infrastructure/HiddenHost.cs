using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;

namespace SCPBrowser.Tests.Infrastructure;

/// <summary>
/// Holds a control in a window that is never shown, on a display scale the test chooses, and points the mouse at a place
/// in it: the window is moved under the pointer, not the pointer over the window, so nothing happens on the desktop and
/// the mouse is not taken. Use on the STA thread.
/// </summary>
internal sealed class HiddenHost : IDisposable
{
    private readonly HwndSource _source;

    public HiddenHost(FrameworkElement root, int width, int height, double displayScale)
    {
        // A popup style without WS_VISIBLE: the window exists, with a position and a size, and is never drawn.
        _source = new HwndSource(new HwndSourceParameters("test host", width, height)
        {
            WindowStyle = unchecked((int)0x80000000),
            PositionX = -20000,
            PositionY = -20000,
        });
        root.Width = width;
        root.Height = height;
        _source.RootVisual = root;
        VisualTreeHelper.SetRootDpi(root, new DpiScale(displayScale, displayScale));
        root.Measure(new Size(width, height));
        root.Arrange(new Rect(0, 0, width, height));
        root.UpdateLayout();
    }

    /// <summary>Event data of a mouse whose position in <paramref name="element"/> is <paramref name="at"/>, in WPF units.</summary>
    public MouseButtonEventArgs MouseAt(IInputElement element, Point at)
    {
        // The pointer may move while the window follows it; then the window is moved again.
        for (int attempt = 0; attempt < 200; attempt++)
        {
            var mouse = new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left) { RoutedEvent = UIElement.MouseLeftButtonDownEvent };
            Vector off = mouse.GetPosition(element) - at;
            if (Math.Abs(off.X) <= 0.5 && Math.Abs(off.Y) <= 0.5)
                return mouse;
            GetWindowRect(_source.Handle, out NativeRect window);
            SetWindowPos(_source.Handle, IntPtr.Zero, window.Left + (int)Math.Round(off.X), window.Top + (int)Math.Round(off.Y), 0, 0, NoSizeNoOrderNoActivate);
        }
        throw new InvalidOperationException("The hidden window could not be put under the mouse pointer.");
    }

    public void Dispose() => _source.Dispose();

    private const uint NoSizeNoOrderNoActivate = 0x0001 | 0x0004 | 0x0010;

    [StructLayout(LayoutKind.Sequential)] private struct NativeRect { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr window, out NativeRect rect);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);
}
