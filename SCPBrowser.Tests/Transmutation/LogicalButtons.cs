using System.Windows;
using System.Windows.Controls;

namespace SCPBrowser.Tests.Transmutation;

/// <summary>Presses a button of a control that is never shown, found by its text.</summary>
internal static class LogicalButtons
{
    public static void Press(DependencyObject root, string text) =>
        Under(root).OfType<Button>().Single(b => Equals(b.Content, text)).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static IEnumerable<object> Under(object node)
    {
        yield return node;
        if (node is DependencyObject parent)
            foreach (object child in LogicalTreeHelper.GetChildren(parent))
                foreach (object nested in Under(child))
                    yield return nested;
    }
}
