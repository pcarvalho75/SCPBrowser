using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;

namespace SCPBrowser.Tests.Infrastructure;

/// <summary>
/// The text a person can read on a window or control and everything inside it: a window's title, text blocks, text
/// boxes, button and label captions, menu and column headers, and tooltips. Walks both the logical and the visual
/// tree, so lay the element out first when its template parts matter. Call on the STA thread (<see cref="Sta"/>).
/// </summary>
public static class ScreenText
{
    public static List<string> Of(DependencyObject root)
    {
        var texts = new List<string>();
        var seen = new HashSet<DependencyObject>();
        void Add(string? text)
        {
            if (!string.IsNullOrWhiteSpace(text))
                texts.Add(text);
        }

        void Walk(object node)
        {
            if (node is not DependencyObject element || !seen.Add(element))
                return;
            switch (element)
            {
                case Window window:
                    Add(window.Title);
                    break;
                case TextBlock block:
                    Add(new TextRange(block.ContentStart, block.ContentEnd).Text);
                    break;
                case TextBox box:
                    Add(box.Text);
                    break;
                case HeaderedItemsControl { Header: string header }:
                    Add(header);
                    break;
                case HeaderedContentControl { Header: string header }:
                    Add(header);
                    break;
                case DataGrid grid:
                    foreach (var column in grid.Columns)
                        Add(column.Header as string);
                    break;
            }
            if (element is ContentControl { Content: string content } and not Window)
                Add(content);
            if (element is FrameworkElement framework)
                Add(framework.ToolTip as string ?? (framework.ToolTip as ToolTip)?.Content as string);

            foreach (object child in LogicalTreeHelper.GetChildren(element))
                Walk(child);
            if (element is Visual)
                for (int i = 0; i < VisualTreeHelper.GetChildrenCount(element); i++)
                    Walk(VisualTreeHelper.GetChild(element, i));
        }

        Walk(root);
        return texts;
    }
}
