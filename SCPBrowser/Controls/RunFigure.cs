// RunFigure.cs
// What the two figures of identifications per run share: the user's saved style, the colours and fonts, the background,
// the axis title, the hover layer and the saved figure. IdentificationBoxPlot and RunBarChart draw their data on it.
// Location: SCPBrowser/Controls/RunFigure.cs

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace SCPBrowser
{
    /// <summary>A figure of one value per run, drawn on screen and, at a size of its own, into a file. Hosted by IdentificationsPanel.</summary>
    public abstract class RunFigure : FrameworkElement
    {
        private protected static readonly Color WhiteColor = Color.FromRgb(0xFF, 0xFF, 0xFF);
        private protected static readonly Color WarmColor = Color.FromRgb(0xF7, 0xF6, 0xF3);
        private static readonly Color GridOnWhite = Color.FromRgb(0xEC, 0xEC, 0xEC);
        private static readonly Color GridOnWarm = Color.FromRgb(0xE6, 0xE3, 0xDC);
        private protected static readonly Color TickTextColor = Color.FromRgb(0x6E, 0x6E, 0x6E);
        private protected static readonly Color TitleTextColor = Color.FromRgb(0x33, 0x33, 0x33);
        private protected static readonly Color HeaderTextColor = Color.FromRgb(0x5C, 0x5C, 0x5C);
        private protected static readonly Color ExcludedColor = Color.FromRgb(0x9A, 0x9A, 0x9A);
        private protected static readonly Color HoverColor = Color.FromRgb(0x1F, 0x29, 0x37);
        private static readonly Typeface UiFace = new(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
        private static readonly Typeface UiFaceSemiBold = new(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);

        private protected RunFigure()
        {
            ClipToBounds = true;
            AddVisualChild(_hoverLayer);
        }

        // ------------------------------------------------------------------------------------------------------------
        // What the panel sets
        // ------------------------------------------------------------------------------------------------------------

        private BoxPlotStyle _style = new();
        /// <summary>How the figure looks (background, gridlines, counts, points, fills); the panel passes the user's saved style.</summary>
        public new BoxPlotStyle Style { get => _style; set { _style = value ?? new BoxPlotStyle(); InvalidateVisual(); } }

        private string _groupTitle = string.Empty;
        /// <summary>Small grey header above the plot, naming what the categories are.</summary>
        public string GroupTitle { get => _groupTitle; set { _groupTitle = value ?? string.Empty; InvalidateVisual(); } }

        private string _yAxisTitle = string.Empty;
        public string YAxisTitle { get => _yAxisTitle; set { _yAxisTitle = value ?? string.Empty; InvalidateVisual(); } }

        private string _valueUnit = string.Empty;
        /// <summary>Unit after a value in the hover label, such as "protein groups".</summary>
        public string ValueUnit { get => _valueUnit; set { _valueUnit = value ?? string.Empty; InvalidateVisual(); } }

        private string _emptyMessage = "No runs to plot.";
        public string EmptyMessage { get => _emptyMessage; set { _emptyMessage = value ?? string.Empty; InvalidateVisual(); } }

        private string? _highlightedKey;
        /// <summary>The category that stands out on screen, the others being muted. Null: all alike.</summary>
        public string? HighlightedKey { get => _highlightedKey; set { _highlightedKey = value; InvalidateVisual(); } }

        // ------------------------------------------------------------------------------------------------------------
        // The figure on screen and as saved
        // ------------------------------------------------------------------------------------------------------------

        /// <summary>The size of a saved figure, from its content alone: the same data saves alike whatever the window.</summary>
        public abstract Size ExportSize { get; }

        /// <summary>Draws the figure. <paramref name="forExport"/>: as saved, without hover, muting or hit areas.</summary>
        private protected abstract void Draw(DrawingContext dc, Size size, double pixelsPerDip, bool forExport);

        /// <summary>Draws what the mouse is over, if anything, over the figure on screen.</summary>
        private protected abstract void DrawHover(DrawingContext dc);

        // The hover mark and label are drawn in this child visual over the figure, so moving the mouse redraws only them;
        // the figure itself is drawn again only when its data, style or size change.
        private readonly DrawingVisual _hoverLayer = new();

        protected override int VisualChildrenCount => 1;

        protected override Visual GetVisualChild(int index) =>
            index == 0 ? _hoverLayer : throw new ArgumentOutOfRangeException(nameof(index));

        private protected void RedrawHover()
        {
            using var dc = _hoverLayer.RenderOpen();
            DrawHover(dc);
        }

        protected override void OnRender(DrawingContext dc)
        {
            Draw(dc, new Size(ActualWidth, ActualHeight), VisualTreeHelper.GetDpi(this).PixelsPerDip, forExport: false);
            RedrawHover();
        }

        /// <summary>
        /// Renders the figure at ExportSize into a bitmap of the given DPI, in the current style (a transparent
        /// background stays transparent). No hover label and no muting of the categories that are not selected.
        /// </summary>
        public BitmapSource RenderToBitmap(double dpi)
        {
            var size = ExportSize;
            var visual = new DrawingVisual();
            using (var dc = visual.RenderOpen())
                Draw(dc, size, dpi / 96.0, forExport: true);

            var bitmap = new RenderTargetBitmap(
                (int)Math.Ceiling(size.Width * dpi / 96.0), (int)Math.Ceiling(size.Height * dpi / 96.0),
                dpi, dpi, PixelFormats.Pbgra32);
            bitmap.Render(visual);
            bitmap.Freeze();
            return bitmap;
        }

        /// <summary>The same figure as RenderToBitmap, as SVG (vector, text as outlines; 1 unit = 1/96 inch).</summary>
        public string RenderToSvg() => DrawingSvgWriter.Write(RenderToDrawing(), ExportSize);

        /// <summary>The figure as saved, at ExportSize, as a drawing (1 unit = 1/96 inch).</summary>
        public DrawingGroup RenderToDrawing()
        {
            var drawing = new DrawingGroup();
            using (var dc = drawing.Open())
                Draw(dc, ExportSize, 1.0, forExport: true);
            return drawing;
        }

        /// <summary>
        /// The culture of the numbers drawn: the user's on screen; invariant in a saved or copied figure, which is read
        /// by others, so 10000 reads "10,000" and never "10.000" (ten, to an English reader).
        /// </summary>
        internal static CultureInfo NumberCulture(bool forExport) =>
            forExport ? CultureInfo.InvariantCulture : CultureInfo.CurrentCulture;

        // ------------------------------------------------------------------------------------------------------------
        // Parts both figures draw
        // ------------------------------------------------------------------------------------------------------------

        private protected void DrawBackground(DrawingContext dc, Size size, bool forExport)
        {
            var rect = new Rect(size);
            switch (_style.Background)
            {
                case PlotBackground.Warm:
                    if (forExport) dc.DrawRectangle(Brush(WarmColor), null, rect);
                    else dc.DrawRoundedRectangle(Brush(WarmColor), null, rect, 6, 6);
                    break;
                case PlotBackground.Transparent when forExport:
                    break; // nothing: the saved image keeps an alpha channel
                default:
                    // White, and Transparent on screen: the pane behind the plot is white. Drawing it also keeps the
                    // whole area hit-testable for hover and clicks.
                    dc.DrawRectangle(Brushes.White, null, rect);
                    break;
            }
        }

        private protected void DrawEmptyMessage(DrawingContext dc, Size size, double pixelsPerDip)
        {
            var message = MakeText(_emptyMessage, 12, TickTextColor, pixelsPerDip, maxWidth: Math.Max(40, size.Width - 40));
            message.TextAlignment = TextAlignment.Center;
            dc.DrawText(message, new Point(20, (size.Height - message.Height) / 2));
        }

        /// <summary>The pen of the horizontal gridlines: a warmer grey on the warm background.</summary>
        private protected Pen GridPen => Frozen(new Pen(Brush(_style.Background == PlotBackground.Warm ? GridOnWarm : GridOnWhite), 1));

        /// <summary>
        /// The y-axis title, never abbreviated: at 12.5 px if it fits along the plot (it may run past the plot area into
        /// the header and label rows, nothing else sits in that band), else in a smaller font down to 10 px, else
        /// wrapped onto as many lines as it needs at 10 px. Null when there is none.
        /// </summary>
        private protected FormattedText? FitYAxisTitle(double plotHeight, double height, double pixelsPerDip)
        {
            if (_yAxisTitle.Length == 0)
                return null;
            double room = Math.Max(40, Math.Max(plotHeight + 30, height - 16));
            foreach (double fontSize in new[] { 12.5, 12.0, 11.5, 11.0, 10.5, 10.0 })
            {
                var text = MakeText(_yAxisTitle, fontSize, TitleTextColor, pixelsPerDip);
                if (text.Width <= room)
                    return text;
            }
            var wrapped = MakeText(_yAxisTitle, 10.0, TitleTextColor, pixelsPerDip);
            wrapped.MaxTextWidth = room; // no MaxLineCount and no trimming: every word stays
            wrapped.TextAlignment = TextAlignment.Center;
            return wrapped;
        }

        /// <summary>Draws the fitted title upright, centred on <paramref name="cx"/> and along the plot, inside the figure's height.</summary>
        private protected static void DrawYAxisTitle(DrawingContext dc, FormattedText? title, double cx, Rect plot, double height)
        {
            if (title == null)
                return;
            // A wrapped title is centred inside its MaxTextWidth, which starts at the origin.
            double length = title.MaxTextWidth > 0 ? title.MaxTextWidth : title.Width;
            double cy = Math.Clamp(plot.Top + plot.Height / 2, 4 + length / 2, Math.Max(4 + length / 2, height - 4 - length / 2));
            dc.PushTransform(new RotateTransform(-90, cx, cy));
            dc.DrawText(title, new Point(cx - length / 2, cy - title.Height / 2));
            dc.Pop();
        }

        private readonly Dictionary<Color, SolidColorBrush> _brushes = new();

        private protected SolidColorBrush Brush(Color color)
        {
            if (!_brushes.TryGetValue(color, out var brush))
                _brushes[color] = brush = Frozen(new SolidColorBrush(color));
            return brush;
        }

        private protected static T Frozen<T>(T freezable) where T : Freezable
        {
            freezable.Freeze();
            return freezable;
        }

        private protected static FormattedText MakeText(string text, double size, Color color, double pixelsPerDip,
            double maxWidth = 0, int maxLines = 1, bool semiBold = false)
        {
            var formatted = new FormattedText(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
                semiBold ? UiFaceSemiBold : UiFace, size, Frozen(new SolidColorBrush(color)), pixelsPerDip);
            if (maxWidth > 0)
            {
                formatted.MaxTextWidth = maxWidth;
                formatted.MaxLineCount = maxLines;
                formatted.Trimming = TextTrimming.CharacterEllipsis;
            }
            return formatted;
        }
    }
}
