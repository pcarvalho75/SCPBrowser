using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;

namespace SCPBrowser
{
    /// <summary>
    /// Writes an export figure of the Explorer as SVG from the very elements it is made of: the header and legend texts
    /// and swatches where the figure laid them out, and, where the plot image sits, the plot canvas drawn element by
    /// element (axes, grid, labels, the points of the point layer, the overlay) in the order the screen draws them. The
    /// result is a vector copy of the PNG export, at the figure's size in pixels.
    /// </summary>
    public static class PlotSvg
    {
        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        /// <summary>The SVG of <paramref name="figure"/>, with <paramref name="plotCanvas"/> drawn as vectors in place of <paramref name="plotImage"/>.</summary>
        public static string Write(FrameworkElement figure, FrameworkElement plotImage, Canvas plotCanvas)
        {
            var svg = new StringBuilder();
            svg.Append("<svg xmlns=\"http://www.w3.org/2000/svg\" version=\"1.1\"")
               .Append(" width=\"").Append(N(figure.ActualWidth)).Append("\" height=\"").Append(N(figure.ActualHeight)).Append('"')
               .Append(" viewBox=\"0 0 ").Append(N(figure.ActualWidth)).Append(' ').Append(N(figure.ActualHeight)).Append("\">\n");
            svg.Append("<rect width=\"100%\" height=\"100%\" fill=\"#FFFFFF\"/>\n");
            WriteFigure(svg, figure, figure, plotImage, plotCanvas);
            svg.Append("</svg>\n");
            return svg.ToString();
        }

        private static void WriteFigure(StringBuilder svg, DependencyObject node, FrameworkElement figure, FrameworkElement plotImage, Canvas plotCanvas)
        {
            if (node is UIElement { Visibility: not Visibility.Visible })
                return;
            if (ReferenceEquals(node, plotImage))
            {
                var at = plotImage.TransformToAncestor(figure).Transform(new Point(0, 0));
                svg.Append("<g transform=\"translate(").Append(N(at.X)).Append(' ').Append(N(at.Y)).Append(")\">\n");
                WriteCanvas(svg, plotCanvas, clip: true);
                svg.Append("</g>\n");
                return;
            }
            switch (node)
            {
                case TextBlock text:
                    WriteText(svg, text, text.TransformToAncestor(figure).Transform(new Point(0, 0)), rotate: 0);
                    return;
                case Rectangle rectangle:
                    var origin = rectangle.TransformToAncestor(figure).Transform(new Point(0, 0));
                    WriteRectangle(svg, rectangle, origin.X, origin.Y);
                    return;
            }
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
                WriteFigure(svg, VisualTreeHelper.GetChild(node, i), figure, plotImage, plotCanvas);
        }

        /// <summary>The children of a canvas in the order they are drawn (by ZIndex, then by position), clipped to it when asked.</summary>
        private static void WriteCanvas(StringBuilder svg, Canvas canvas, bool clip)
        {
            if (clip)
            {
                string id = "plot" + Guid.NewGuid().ToString("N").Substring(0, 8);
                svg.Append("<clipPath id=\"").Append(id).Append("\"><rect width=\"").Append(N(canvas.ActualWidth))
                   .Append("\" height=\"").Append(N(canvas.ActualHeight)).Append("\"/></clipPath>\n");
                svg.Append("<g clip-path=\"url(#").Append(id).Append(")\">\n");
            }
            var children = canvas.Children.Cast<UIElement>().Select((child, index) => (child, index))
                .OrderBy(c => Panel.GetZIndex(c.child)).ThenBy(c => c.index).Select(c => c.child);
            foreach (var child in children)
            {
                if (child.Visibility != Visibility.Visible)
                    continue;
                double left = Coordinate(Canvas.GetLeft(child)), top = Coordinate(Canvas.GetTop(child));
                switch (child)
                {
                    case Canvas inner:
                        svg.Append("<g transform=\"translate(").Append(N(left)).Append(' ').Append(N(top)).Append(")\">\n");
                        WriteCanvas(svg, inner, clip: false);
                        svg.Append("</g>\n");
                        break;
                    case PointLayer layer:
                        WritePoints(svg, layer, left, top);
                        break;
                    case Line line:
                        svg.Append("<line x1=\"").Append(N(left + line.X1)).Append("\" y1=\"").Append(N(top + line.Y1))
                           .Append("\" x2=\"").Append(N(left + line.X2)).Append("\" y2=\"").Append(N(top + line.Y2)).Append('"')
                           .Append(Stroke(line.Stroke, line.StrokeThickness)).Append(Dashes(line)).Append(Opacity(line.Opacity)).Append("/>\n");
                        break;
                    case TextBlock text:
                        double angle = text.RenderTransform is RotateTransform r ? r.Angle : 0;
                        WriteText(svg, text, new Point(left, top), angle);
                        break;
                    case Rectangle rectangle:
                        WriteRectangle(svg, rectangle, left, top);
                        break;
                    case Ellipse ellipse:
                        double t = OutlineWidth(ellipse);
                        svg.Append("<ellipse cx=\"").Append(N(left + ellipse.ActualWidth / 2)).Append("\" cy=\"").Append(N(top + ellipse.ActualHeight / 2))
                           .Append("\" rx=\"").Append(N(Math.Max(0, (ellipse.ActualWidth - t) / 2))).Append("\" ry=\"").Append(N(Math.Max(0, (ellipse.ActualHeight - t) / 2))).Append('"')
                           .Append(Fill(ellipse.Fill)).Append(Stroke(ellipse.Stroke, t)).Append(Opacity(ellipse.Opacity)).Append("/>\n");
                        break;
                    case Polyline polyline when polyline.Points.Count > 1:
                        svg.Append("<polyline points=\"").Append(Points(polyline.Points, left, top)).Append('"')
                           .Append(Fill(polyline.Fill)).Append(Stroke(polyline.Stroke, polyline.StrokeThickness)).Append(Opacity(polyline.Opacity)).Append("/>\n");
                        break;
                    case Polygon polygon when polygon.Points.Count > 2:
                        svg.Append("<polygon points=\"").Append(Points(polygon.Points, left, top)).Append('"')
                           .Append(Fill(polygon.Fill)).Append(Stroke(polygon.Stroke, polygon.StrokeThickness)).Append(Opacity(polygon.Opacity)).Append("/>\n");
                        break;
                }
            }
            if (clip)
                svg.Append("</g>\n");
        }

        /// <summary>Each point the layer draws, as the layer draws it: a disc with a one-pixel outline, faded as a whole.</summary>
        private static void WritePoints(StringBuilder svg, PointLayer layer, double left, double top)
        {
            foreach (var point in layer.DrawnPoints)
            {
                svg.Append("<circle cx=\"").Append(N(left + point.XScreen)).Append("\" cy=\"").Append(N(top + point.YScreen))
                   .Append("\" r=\"").Append(N((point.Diameter - 1) / 2)).Append('"')
                   .Append(Fill(point.FillColor, 1)).Append(Stroke(point.StrokeColor, 1, 1)).Append(Opacity(point.Opacity)).Append("/>\n");
            }
        }

        /// <summary>The width a shape's outline takes: none without a stroke, whatever thickness is set (1 by default).</summary>
        private static double OutlineWidth(Shape shape) => shape.Stroke == null ? 0 : shape.StrokeThickness;

        private static void WriteRectangle(StringBuilder svg, Rectangle rectangle, double left, double top)
        {
            double t = OutlineWidth(rectangle);
            svg.Append("<rect x=\"").Append(N(left + t / 2)).Append("\" y=\"").Append(N(top + t / 2))
               .Append("\" width=\"").Append(N(Math.Max(0, rectangle.ActualWidth - t))).Append("\" height=\"").Append(N(Math.Max(0, rectangle.ActualHeight - t))).Append('"')
               .Append(Fill(rectangle.Fill)).Append(Stroke(rectangle.Stroke, t)).Append(Opacity(rectangle.Opacity)).Append("/>\n");
        }

        /// <summary>
        /// A text block as laid out: its lines (wrapped at its width, as the block wraps at word boundaries), each placed
        /// on its baseline, aligned as the block aligns, turned about its corner when the block is, its spaces kept.
        /// </summary>
        private static void WriteText(StringBuilder svg, TextBlock text, Point at, double rotate)
        {
            if (string.IsNullOrEmpty(text.Text))
                return;
            var typeface = new Typeface(text.FontFamily, text.FontStyle, text.FontWeight, text.FontStretch);
            double width = text.ActualWidth > 0 ? text.ActualWidth : double.PositiveInfinity;
            var lines = text.TextWrapping == TextWrapping.NoWrap
                ? text.Text.Replace("\r\n", "\n").Split('\n').ToList()
                : Wrap(text.Text, typeface, text.FontSize, width);
            string anchor = text.TextAlignment switch { TextAlignment.Center => "middle", TextAlignment.Right => "end", _ => "start" };
            double x = text.TextAlignment switch { TextAlignment.Center => width / 2, TextAlignment.Right => width, _ => 0 };
            if (double.IsInfinity(x))
                x = 0;

            svg.Append("<g transform=\"translate(").Append(N(at.X)).Append(' ').Append(N(at.Y)).Append(')');
            if (rotate != 0)
                svg.Append(" rotate(").Append(N(rotate)).Append(')');
            svg.Append("\">\n");
            double lineTop = 0;
            foreach (var line in lines)
            {
                var formatted = Formatted(line, typeface, text.FontSize);
                svg.Append("<text xml:space=\"preserve\" x=\"").Append(N(x)).Append("\" y=\"").Append(N(lineTop + formatted.Baseline)).Append('"')
                   .Append(" font-family=\"").Append(Services.TextEscape.Markup(text.FontFamily.Source)).Append('"')
                   .Append(" font-size=\"").Append(N(text.FontSize)).Append('"')
                   .Append(" font-weight=\"").Append(text.FontWeight.ToOpenTypeWeight().ToString(Inv)).Append('"');
                if (text.FontStyle == FontStyles.Italic)
                    svg.Append(" font-style=\"italic\"");
                if (anchor != "start")
                    svg.Append(" text-anchor=\"").Append(anchor).Append('"');
                svg.Append(Fill(text.Foreground)).Append(Opacity(text.Opacity)).Append('>').Append(Services.TextEscape.Markup(line)).Append("</text>\n");
                lineTop += formatted.Height;
            }
            svg.Append("</g>\n");
        }

        private static FormattedText Formatted(string text, Typeface typeface, double size) =>
            new(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, typeface, size, Brushes.Black, 1.0);

        /// <summary>Breaks <paramref name="text"/> into the lines a block of <paramref name="width"/> shows: greedy, at spaces.</summary>
        private static List<string> Wrap(string text, Typeface typeface, double size, double width)
        {
            var lines = new List<string>();
            foreach (var paragraph in text.Replace("\r\n", "\n").Split('\n'))
            {
                string current = "";
                foreach (var word in paragraph.Split(' '))
                {
                    string candidate = current.Length == 0 ? word : current + " " + word;
                    if (current.Length > 0 && Formatted(candidate, typeface, size).WidthIncludingTrailingWhitespace > width + 0.5)
                    {
                        lines.Add(current);
                        current = word;
                    }
                    else
                    {
                        current = candidate;
                    }
                }
                lines.Add(current);
            }
            return lines;
        }

        private static string Points(PointCollection points, double left, double top) =>
            string.Join(" ", points.Select(p => N(left + p.X) + "," + N(top + p.Y)));

        private static string Dashes(Line line) =>
            line.StrokeDashArray is { Count: > 0 } dashes
                ? " stroke-dasharray=\"" + string.Join(",", dashes.Select(d => N(d * line.StrokeThickness))) + "\""
                : "";

        private static string Fill(Brush brush) =>
            brush is SolidColorBrush solid ? Fill(solid.Color, solid.Opacity) : " fill=\"none\"";

        private static string Fill(Color colour, double opacity)
        {
            double alpha = colour.A / 255.0 * opacity;
            return " fill=\"" + Hex(colour) + "\"" + (alpha < 1 ? " fill-opacity=\"" + N(alpha) + "\"" : "");
        }

        private static string Stroke(Brush brush, double thickness) =>
            brush is SolidColorBrush solid && thickness > 0 ? Stroke(solid.Color, solid.Opacity, thickness) : "";

        private static string Stroke(Color colour, double opacity, double thickness)
        {
            double alpha = colour.A / 255.0 * opacity;
            return " stroke=\"" + Hex(colour) + "\" stroke-width=\"" + N(thickness) + "\"" + (alpha < 1 ? " stroke-opacity=\"" + N(alpha) + "\"" : "");
        }

        private static string Opacity(double opacity) => opacity < 1 ? " opacity=\"" + N(opacity) + "\"" : "";

        private static string Hex(Color c) => "#" + c.R.ToString("X2", Inv) + c.G.ToString("X2", Inv) + c.B.ToString("X2", Inv);

        private static double Coordinate(double value) => double.IsNaN(value) ? 0 : value;

        private static string N(double value) => Math.Round(value, 3).ToString("0.###", Inv);
    }
}
