using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace SCPBrowser.Controls
{
    /// <summary>The menu a colour is picked from, the same for a plate, a condition and a cell type.</summary>
    internal static class ColourSwatches
    {
        private const int PerRow = 10;

        /// <summary>The colours the Explorer gives by itself, in order, to conditions without one.</summary>
        internal static readonly Color[] Automatic =
        {
            Color.FromRgb(231, 76, 60), Color.FromRgb(230, 126, 34), Color.FromRgb(241, 196, 15), Color.FromRgb(46, 204, 113), Color.FromRgb(26, 188, 156),
            Color.FromRgb(52, 152, 219), Color.FromRgb(41, 128, 185), Color.FromRgb(155, 89, 182), Color.FromRgb(142, 68, 173), Color.FromRgb(233, 30, 99),
            Color.FromRgb(0, 150, 136), Color.FromRgb(76, 175, 80), Color.FromRgb(255, 152, 0), Color.FromRgb(121, 85, 72), Color.FromRgb(96, 125, 139),
            Color.FromRgb(244, 67, 54), Color.FromRgb(0, 188, 212), Color.FromRgb(63, 81, 181), Color.FromRgb(205, 220, 57), Color.FromRgb(180, 180, 180),
        };

        /// <summary>The colours offered: the automatic ones, so that one can be put back, then reds to neutrals, each with a light one.</summary>
        internal static readonly Color[] Palette =
        [
            .. Automatic,
            Color.FromRgb(239, 68, 68), Color.FromRgb(252, 165, 165), Color.FromRgb(236, 72, 153), Color.FromRgb(249, 168, 212), Color.FromRgb(192, 38, 211),
            Color.FromRgb(232, 170, 247), Color.FromRgb(139, 92, 246), Color.FromRgb(196, 181, 253), Color.FromRgb(59, 130, 246), Color.FromRgb(147, 197, 253),
            Color.FromRgb(6, 182, 212), Color.FromRgb(153, 246, 228), Color.FromRgb(34, 197, 94), Color.FromRgb(134, 239, 172), Color.FromRgb(16, 185, 129),
            Color.FromRgb(167, 243, 208), Color.FromRgb(132, 204, 22), Color.FromRgb(190, 242, 100), Color.FromRgb(234, 179, 8), Color.FromRgb(253, 224, 71),
            Color.FromRgb(249, 115, 22), Color.FromRgb(253, 186, 116), Color.FromRgb(245, 158, 11), Color.FromRgb(252, 211, 77), Color.FromRgb(107, 114, 128),
            Color.FromRgb(209, 213, 219), Color.FromRgb(120, 113, 108), Color.FromRgb(214, 211, 209), Color.FromRgb(82, 82, 91), Color.FromRgb(30, 41, 59),
        ];

        /// <summary>
        /// The menu for <paramref name="name"/>, with <paramref name="current"/> marked; <paramref name="pick"/> gets the
        /// colour clicked. The caller opens it.
        /// </summary>
        internal static ContextMenu Menu(string name, Color? current, Action<Color> pick)
        {
            var menu = new ContextMenu
            {
                Background = Brushes.White,
                BorderBrush = new SolidColorBrush(Color.FromRgb(203, 213, 225)),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(6),
                HasDropShadow = true
            };
            menu.Items.Add(new MenuItem
            {
                Header = $"Color for: {LiteralText.Escape(name)}",
                IsEnabled = false,
                FontWeight = FontWeights.SemiBold,
                FontSize = 12
            });
            menu.Items.Add(new Separator());

            var swatches = new WrapPanel { Width = PerRow * 28 };
            foreach (var color in Palette)
            {
                bool isCurrent = color == current;
                var swatch = new Border
                {
                    Width = 24,
                    Height = 24,
                    Margin = new Thickness(2),
                    CornerRadius = new CornerRadius(4),
                    Background = new SolidColorBrush(color),
                    BorderBrush = isCurrent ? Brushes.Black : new SolidColorBrush(Color.FromRgb(180, 180, 180)),
                    BorderThickness = new Thickness(isCurrent ? 2 : 1),
                    Cursor = Cursors.Hand,
                    ToolTip = $"#{color.R:X2}{color.G:X2}{color.B:X2}"
                };
                swatch.MouseLeftButtonUp += (_, _) =>
                {
                    menu.IsOpen = false;
                    pick(color);
                };
                swatch.MouseEnter += (_, _) => swatch.Opacity = 0.7;
                swatch.MouseLeave += (_, _) => swatch.Opacity = 1.0;
                swatches.Children.Add(swatch);
            }
            menu.Items.Add(new MenuItem { StaysOpenOnClick = true, Header = swatches });
            return menu;
        }
    }
}
