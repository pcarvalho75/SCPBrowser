using System.Reflection;
using System.Runtime.CompilerServices;
using System.Windows;
using SCPBrowser.Controls;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.State;

/// <summary>
/// An identifications panel listens to the shared box-plot style only while it is loaded, so the static store does not
/// keep a closed window's panel alive. The panel is built on the shared STA thread, never shown; its Loaded and Unloaded
/// events are raised as the window raises them. The style itself is never changed (it is saved for the user).
/// </summary>
public sealed class IdentificationsPanelStyleTests
{
    /// <summary>Whether the style store's change event would call this panel.</summary>
    private static bool Listens(IdentificationsPanel panel)
    {
        var handlers = (Delegate?)typeof(BoxPlotStyleStore).GetField("Changed", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null);
        return handlers?.GetInvocationList().Any(h => ReferenceEquals(h.Target, panel)) ?? false;
    }

    /// <summary>A panel that is loaded then unloaded, as a window that opens and closes does; only a weak reference leaves.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (WeakReference Panel, bool Built, bool Loaded, bool Unloaded) LoadAndUnload()
    {
        var panel = new IdentificationsPanel();
        bool built = Listens(panel);
        panel.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
        bool loaded = Listens(panel);
        panel.RaiseEvent(new RoutedEventArgs(FrameworkElement.UnloadedEvent));
        bool unloaded = Listens(panel);
        return (new WeakReference(panel), built, loaded, unloaded);
    }

    [Fact]
    public async Task APanelListensWhileLoadedAndAClosedOneIsCollected()
    {
        var (panel, built, loaded, unloaded) = await Sta.RunAsync(() => Task.FromResult(LoadAndUnload()));
        bool collected = await Garbage.CollectedAsync(panel);

        Assert.False(built);
        Assert.True(loaded);
        Assert.False(unloaded);
        Assert.True(collected, "The closed panel is still held.");
    }

    /// <summary>
    /// The check can fail: a closed panel that its parent still holds, the parent kept by the test, is reported held.
    /// </summary>
    [Fact]
    public async Task AClosedPanelItsParentStillHoldsIsReportedHeld()
    {
        var (parent, panel) = await Sta.RunAsync(() =>
        {
            var held = new IdentificationsPanel();
            held.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
            held.RaiseEvent(new RoutedEventArgs(FrameworkElement.UnloadedEvent));
            return Task.FromResult((new System.Windows.Controls.Border { Child = held }, new WeakReference(held)));
        });

        Assert.False(await Garbage.CollectedAsync(panel), "A panel its parent holds was reported collected.");
        GC.KeepAlive(parent);
    }
}
