using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;

namespace SCPBrowser.Controls
{
    /// <summary>
    /// Names shown as they are where WPF reads "_" as an access key: menu items, check boxes, buttons and column headers
    /// take a string's first underscore as the key and drop it, so "Cell_01" would read "Cell01". A run, file, plate,
    /// protein or gene name put into such a place goes through <see cref="Escape"/>, or is shown through a TextBlock
    /// (<see cref="PlainHeader"/> for a column header).
    /// </summary>
    public static class LiteralText
    {
        /// <summary><paramref name="text"/> with every underscore doubled, which an access-key reader shows as one.</summary>
        public static string Escape(string? text) => (text ?? string.Empty).Replace("_", "__");

        /// <summary>A header template that shows a column's header text through a TextBlock, every underscore kept.</summary>
        public static DataTemplate PlainHeader { get; } = CreatePlainHeader();

        private static DataTemplate CreatePlainHeader()
        {
            var text = new FrameworkElementFactory(typeof(TextBlock));
            text.SetBinding(TextBlock.TextProperty, new Binding());
            var template = new DataTemplate { VisualTree = text };
            template.Seal();
            return template;
        }
    }
}
