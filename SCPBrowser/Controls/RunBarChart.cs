// RunBarChart.cs
// Identifications per run as stacked bars: the part kept after negative-control background removal at the bottom and
// the part removed on top, runs grouped by plate or condition. Hosted by IdentificationsPanel next to the box plot.
// Location: SCPBrowser/Controls/RunBarChart.cs

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace SCPBrowser
{
    /// <summary>One run as a bar: its identifications as loaded, the part kept after removal, and how to draw it.</summary>
    public sealed class RunBar
    {
        public string RunName { get; init; } = string.Empty;
        /// <summary>Identifications as loaded (the full bar).</summary>
        public int Total { get; init; }
        /// <summary>Identifications kept after background removal (the solid part); Total when nothing is removed.</summary>
        public int Kept { get; init; }
        public Color Color { get; init; }
        /// <summary>Excluded by hand: drawn in grey.</summary>
        public bool IsExcluded { get; init; }
        /// <summary>A blank run of a negative-control condition.</summary>
        public bool IsBlank { get; init; }
        /// <summary>A blank left out of the background estimate: drawn hollow, as in the box plot.</summary>
        public bool IsLeftOutBlank { get; init; }
        /// <summary>Counted in the group's n: the runs the box plot of the same group uses for its statistics.</summary>
        public bool InStatistics { get; init; } = true;
        /// <summary>Context for the hover label, such as the run's plate or condition.</summary>
        public string Detail { get; init; } = string.Empty;
    }

    /// <summary>The bars of one plate or condition, drawn side by side under one label.</summary>
    public sealed class RunBarGroup
    {
        public string Key { get; init; } = string.Empty;
        public string Label { get; init; } = string.Empty;
        public IReadOnlyList<RunBar> Bars { get; init; } = Array.Empty<RunBar>();

        /// <summary>The group's n: its bars counted in the statistics, the same runs the box plot uses.</summary>
        public int StatisticsCount => Bars.Count(b => b.InStatistics);
    }

    /// <summary>Raised with the run and the part clicked: true for the removed part on top, false for the kept part.</summary>
    public sealed class RunBarClickedEventArgs : EventArgs
    {
        public string RunName { get; init; } = string.Empty;
        public bool RemovedPart { get; init; }
    }

    public class RunBarChart : FrameworkElement
    {
        private static readonly Color WhiteColor = Color.FromRgb(0xFF, 0xFF, 0xFF);
        private static readonly Color WarmColor = Color.FromRgb(0xF7, 0xF6, 0xF3);
        private static readonly Color GridColor = Color.FromRgb(0xEC, 0xEC, 0xEC);
        private static readonly Color AxisColor = Color.FromRgb(0xB8, 0xB8, 0xB8);
        private static readonly Color TickTextColor = Color.FromRgb(0x6E, 0x6E, 0x6E);
        private static readonly Color TitleTextColor = Color.FromRgb(0x33, 0x33, 0x33);
        private static readonly Color HeaderTextColor = Color.FromRgb(0x5C, 0x5C, 0x5C);
        private static readonly Color ExcludedColor = Color.FromRgb(0x9A, 0x9A, 0x9A);
        private static readonly Typeface UiFace = new(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
        private static readonly Typeface UiFaceSemiBold = new(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);

        private const double PadLeft = 62, PadRight = 16, PadTop = 34, PadBottom = 42;

        private IReadOnlyList<RunBarGroup> _groups = Array.Empty<RunBarGroup>();
        private BoxPlotStyle _style = new();
        private string _valueUnit = "protein groups";
        private string _yAxisTitle = "Protein groups per run";
        private string _groupTitle = string.Empty;
        private string _emptyMessage = string.Empty;
        private string? _highlightedKey;

        // Hit areas of the last screen render, for hover and click.
        private readonly List<(Rect Bar, double SplitY, RunBar Run)> _barHits = new();
        private RunBar? _hoverRun;
        private Point _hoverPoint;

        public event EventHandler<RunBarClickedEventArgs>? BarClicked;

        public RunBarChart()
        {
            ClipToBounds = true;
            Cursor = Cursors.Arrow;
            AddVisualChild(_hoverLayer);
        }

        // The hover outline and label are drawn in this child visual over the chart, so moving the mouse redraws only
        // them; the bars are drawn again only when their data, style or size change.
        private readonly DrawingVisual _hoverLayer = new();
        private Size _screenSize;
        private double _screenPpd = 1.0;

        protected override int VisualChildrenCount => 1;

        protected override Visual GetVisualChild(int index) =>
            index == 0 ? _hoverLayer : throw new ArgumentOutOfRangeException(nameof(index));

        /// <summary>Draws the hover layer for the bar under the mouse (nothing when there is none).</summary>
        private void RedrawHover()
        {
            using var dc = _hoverLayer.RenderOpen();
            if (_hoverRun != null && _screenSize.Width > 0)
                DrawHover(dc, _screenSize, _screenPpd);
        }

        public IReadOnlyList<RunBarGroup> Groups
        {
            get => _groups;
            set { _groups = value ?? Array.Empty<RunBarGroup>(); _hoverRun = null; InvalidateVisual(); }
        }

        public new BoxPlotStyle Style { get => _style; set { _style = value ?? new BoxPlotStyle(); InvalidateVisual(); } }
        public string ValueUnit { get => _valueUnit; set { _valueUnit = value ?? string.Empty; InvalidateVisual(); } }
        public string YAxisTitle { get => _yAxisTitle; set { _yAxisTitle = value ?? string.Empty; InvalidateVisual(); } }
        public string GroupTitle { get => _groupTitle; set { _groupTitle = value ?? string.Empty; InvalidateVisual(); } }
        public string EmptyMessage { get => _emptyMessage; set { _emptyMessage = value ?? string.Empty; InvalidateVisual(); } }

        /// <summary>Plate id or condition name whose bars are drawn at full strength; the others are muted. Null: all alike.</summary>
        public string? HighlightedKey { get => _highlightedKey; set { _highlightedKey = value; InvalidateVisual(); } }

        private int BarCount => _groups.Sum(g => g.Bars.Count);

        private bool AnyRemoved => _groups.SelectMany(g => g.Bars).Any(b => b.Kept < b.Total);

        private const string KeptLegend = "Kept", RemovedLegend = "Removed as background";

        // Two marks with their texts and the space between them, or the one mark when nothing was removed.
        private static double LegendWidth(bool anyRemoved, double ppd)
        {
            double kept = Text(KeptLegend, 11, HeaderTextColor, ppd).Width;
            return anyRemoved ? kept + Text(RemovedLegend, 11, HeaderTextColor, ppd).Width + 46 : kept + 16;
        }

        /// <summary>The saved figure's size: wider with more runs, within the box plot's limits.</summary>
        public Size ExportSize
        {
            get
            {
                double width = Math.Clamp(PadLeft + PadRight + BarCount * 16 + Math.Max(0, _groups.Count - 1) * 24, 420, 1400);
                // The title and the legend share a row: a saved figure is at least wide enough for both.
                double header = _groupTitle.Length == 0 ? 0 : Text(_groupTitle, 12, HeaderTextColor, 1.0, semiBold: true).Width + FigureLayout.TitleGap;
                return new Size(Math.Max(width, Math.Min(1400, PadLeft + PadRight + header + LegendWidth(AnyRemoved, 1.0))), 460);
            }
        }

        protected override void OnRender(DrawingContext dc)
        {
            var dpi = VisualTreeHelper.GetDpi(this);
            Draw(dc, new Size(ActualWidth, ActualHeight), dpi.PixelsPerDip, forExport: false);
            RedrawHover();
        }

        public BitmapSource RenderToBitmap(double dpi)
        {
            var size = ExportSize;
            var visual = new DrawingVisual();
            using (var dc = visual.RenderOpen())
                Draw(dc, size, dpi / 96.0, forExport: true);
            var bitmap = new RenderTargetBitmap((int)Math.Ceiling(size.Width * dpi / 96.0), (int)Math.Ceiling(size.Height * dpi / 96.0),
                dpi, dpi, PixelFormats.Pbgra32);
            bitmap.Render(visual);
            bitmap.Freeze();
            return bitmap;
        }

        public string RenderToSvg() => DrawingSvgWriter.Write(RenderToDrawing(), ExportSize);

        /// <summary>The figure as saved, at ExportSize, as a drawing (1 unit = 1/96 inch).</summary>
        public DrawingGroup RenderToDrawing()
        {
            var drawing = new DrawingGroup();
            using (var dc = drawing.Open())
                Draw(dc, ExportSize, 1.0, forExport: true);
            return drawing;
        }

        private void Draw(DrawingContext dc, Size size, double ppd, bool forExport)
        {
            if (!forExport)
                _barHits.Clear();
            if (size.Width < 10 || size.Height < 10)
                return;

            if (!(forExport && _style.Background == PlotBackground.Transparent))
                dc.DrawRectangle(Brush(_style.Background == PlotBackground.Warm ? WarmColor : WhiteColor), null, new Rect(size));

            if (BarCount == 0)
            {
                var message = Text(_emptyMessage, 12, TickTextColor, ppd, Math.Max(40, size.Width - 40));
                message.TextAlignment = TextAlignment.Center;
                dc.DrawText(message, new Point(20, (size.Height - message.Height) / 2));
                return;
            }

            var plot = new Rect(PadLeft, PadTop, Math.Max(10, size.Width - PadLeft - PadRight), Math.Max(10, size.Height - PadTop - PadBottom));
            int max = Math.Max(1, _groups.SelectMany(g => g.Bars).Max(b => b.Total));
            var (top, step) = NiceScale(max);
            double Y(double v) => plot.Bottom - v / top * plot.Height;

            // Gridlines and the y axis.
            var gridPen = Frozen(new Pen(Brush(GridColor), 1));
            var axisPen = Frozen(new Pen(Brush(AxisColor), 1));
            for (double v = 0; v <= top + 1e-9; v += step)
            {
                double y = Math.Round(Y(v)) + 0.5;
                if (_style.ShowGridlines && v > 0)
                    dc.DrawLine(gridPen, new Point(plot.Left, y), new Point(plot.Right, y));
                var label = Text(v.ToString("N0", IdentificationBoxPlot.NumberCulture(forExport)), 10.5, TickTextColor, ppd);
                dc.DrawText(label, new Point(plot.Left - 6 - label.Width, y - label.Height / 2));
            }
            dc.DrawLine(axisPen, new Point(plot.Left + 0.5, plot.Top), new Point(plot.Left + 0.5, plot.Bottom));
            dc.DrawLine(axisPen, new Point(plot.Left, plot.Bottom + 0.5), new Point(plot.Right, plot.Bottom + 0.5));

            var yTitle = Text(_yAxisTitle, 11, TitleTextColor, ppd);
            dc.PushTransform(new RotateTransform(-90, 14, plot.Top + plot.Height / 2));
            dc.DrawText(yTitle, new Point(14 - yTitle.Width / 2, plot.Top + plot.Height / 2 - yTitle.Height / 2));
            dc.Pop();

            // Bar slots: groups separated by a gap of 1.5 slots.
            int bars = BarCount;
            double gapSlots = 1.5;
            double slots = bars + gapSlots * Math.Max(0, _groups.Count - 1) + 1;
            double slot = plot.Width / slots;
            double barWidth = Math.Clamp(slot * 0.78, 1, 34);
            bool muting = !forExport && _highlightedKey != null && _groups.Any(g => g.Key == _highlightedKey);
            bool anyRemoved = AnyRemoved;

            double x = plot.Left + slot * 0.5;
            foreach (var group in _groups)
            {
                double groupStart = x;
                bool muted = muting && group.Key != _highlightedKey;
                if (muted) dc.PushOpacity(0.32);
                foreach (var bar in group.Bars)
                {
                    double cx = x + slot / 2;
                    var color = bar.IsExcluded ? ExcludedColor : bar.Color;
                    double yTotal = Y(bar.Total), yKept = Y(bar.Kept);
                    var keptRect = new Rect(cx - barWidth / 2, yKept, barWidth, Math.Max(0, plot.Bottom - yKept));
                    var removedRect = new Rect(cx - barWidth / 2, yTotal, barWidth, Math.Max(0, yKept - yTotal));
                    if (bar.IsLeftOutBlank && barWidth >= 4)
                        dc.DrawRectangle(Brush(Color.FromArgb(0x14, color.R, color.G, color.B)), Frozen(new Pen(Brush(color), 1.4)), keptRect);
                    else
                        dc.DrawRectangle(Brush(Color.FromArgb(0xD9, color.R, color.G, color.B)), null, keptRect);
                    if (removedRect.Height > 0)
                    {
                        var outline = Frozen(new Pen(Brush(color), Math.Min(1.2, barWidth / 4)));
                        dc.DrawRectangle(Brush(Color.FromArgb(0x40, color.R, color.G, color.B)), barWidth >= 4 ? outline : null, removedRect);
                    }
                    if (bar.IsBlank && barWidth >= 4)
                    {
                        // Blanks carry a small mark above the bar, so they read apart from the cells.
                        var mark = Text("B", 9, TickTextColor, ppd);
                        dc.DrawText(mark, new Point(cx - mark.Width / 2, yTotal - mark.Height - 1));
                    }
                    if (!forExport)
                        _barHits.Add((new Rect(cx - Math.Max(barWidth, 6) / 2, Math.Min(yTotal, plot.Bottom - 3), Math.Max(barWidth, 6),
                            Math.Max(3, plot.Bottom - yTotal)), yKept, bar));
                    x += slot;
                }

                // The group label under its bars, with a bracket line.
                double groupEnd = x;
                var bracketPen = Frozen(new Pen(Brush(AxisColor), 1));
                dc.DrawLine(bracketPen, new Point(groupStart + 2, plot.Bottom + 6.5), new Point(groupEnd - 2, plot.Bottom + 6.5));
                var label = Text(group.Label, 11, TitleTextColor, ppd, Math.Max(30, groupEnd - groupStart + slot * gapSlots - 4),
                    semiBold: _highlightedKey == group.Key && !forExport);
                label.TextAlignment = TextAlignment.Center;
                dc.DrawText(label, new Point((groupStart + groupEnd) / 2 - label.MaxTextWidth / 2, plot.Bottom + 10));
                var n = Text("n=" + group.StatisticsCount.ToString(IdentificationBoxPlot.NumberCulture(forExport)), 9.5, TickTextColor, ppd);
                dc.DrawText(n, new Point((groupStart + groupEnd) / 2 - n.Width / 2, plot.Bottom + 10 + label.Height));
                if (muted) dc.Pop();
                x += slot * gapSlots;
            }

            // Header: legend and title in one row; a title with no room left beside the legend ends in an ellipsis.
            var keptLegend = Text(KeptLegend, 11, HeaderTextColor, ppd);
            var removedLegend = Text(RemovedLegend, 11, HeaderTextColor, ppd);
            var legendColor = Color.FromRgb(0x5F, 0x66, 0x72);
            double lx = plot.Right - LegendWidth(anyRemoved, ppd);
            if (_groupTitle.Length > 0)
            {
                var title = Text(_groupTitle, 12, HeaderTextColor, ppd, semiBold: true);
                double room = Math.Max(20, lx - FigureLayout.TitleGap - plot.Left);
                if (title.Width > room)
                    title = Text(_groupTitle, 12, HeaderTextColor, ppd, room, semiBold: true);
                dc.DrawText(title, new Point(FigureLayout.TitleCentre(plot.Left, plot.Width, title.Width, lx) - title.Width / 2, 8));
            }
            dc.DrawRectangle(Brush(Color.FromArgb(0xD9, legendColor.R, legendColor.G, legendColor.B)), null, new Rect(lx, 11, 10, 10));
            dc.DrawText(keptLegend, new Point(lx + 14, 16 - keptLegend.Height / 2));
            if (anyRemoved)
            {
                lx += keptLegend.Width + 30;
                dc.DrawRectangle(Brush(Color.FromArgb(0x40, legendColor.R, legendColor.G, legendColor.B)),
                    Frozen(new Pen(Brush(legendColor), 1)), new Rect(lx, 11, 10, 10));
                dc.DrawText(removedLegend, new Point(lx + 14, 16 - removedLegend.Height / 2));
            }

            if (!forExport)
                (_screenSize, _screenPpd) = (size, ppd);
        }

        private void DrawHover(DrawingContext dc, Size size, double ppd)
        {
            var hit = _barHits.FirstOrDefault(h => ReferenceEquals(h.Run, _hoverRun));
            if (hit.Run == null)
                return;
            dc.DrawRectangle(null, Frozen(new Pen(Brush(Color.FromRgb(0x1F, 0x29, 0x37)), 1.4)), hit.Bar);

            var run = hit.Run;
            int removed = run.Total - run.Kept;
            string counts = removed > 0
                ? $"{run.Kept.ToString("N0", CultureInfo.CurrentCulture)} kept + {removed.ToString("N0", CultureInfo.CurrentCulture)} removed = {run.Total.ToString("N0", CultureInfo.CurrentCulture)} {_valueUnit}"
                : $"{run.Total.ToString("N0", CultureInfo.CurrentCulture)} {_valueUnit}";
            var lines = new List<FormattedText>
            {
                Text(run.RunName.Length > 64 ? run.RunName[..61] + "..." : run.RunName, 11, Color.FromRgb(0x0F, 0x17, 0x2A), ppd, semiBold: true),
                Text(counts, 11, HeaderTextColor, ppd)
            };
            var context = new List<string>();
            if (run.Detail.Length > 0) context.Add(run.Detail);
            if (run.IsBlank) context.Add(run.IsLeftOutBlank ? "blank, left out of the estimate" : "blank");
            if (run.IsExcluded) context.Add("excluded");
            context.Add("click to list its proteins");
            lines.Add(Text(string.Join("  ·  ", context), 10.5, TickTextColor, ppd));

            double width = lines.Max(l => l.Width) + 20, height = lines.Sum(l => l.Height) + 14;
            double left = Math.Min(Math.Max(4, _hoverPoint.X + 14), size.Width - width - 4);
            double topY = Math.Min(Math.Max(4, _hoverPoint.Y - height - 8), size.Height - height - 4);
            var box = new Rect(left, topY, width, height);
            dc.DrawRoundedRectangle(Brush(Color.FromArgb(0xF7, 0xFF, 0xFF, 0xFF)), Frozen(new Pen(Brush(Color.FromRgb(0xD6, 0xDA, 0xE0)), 1)), box, 5, 5);
            double y = topY + 7;
            foreach (var line in lines)
            {
                dc.DrawText(line, new Point(left + 10, y));
                y += line.Height;
            }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            HoverAt(e.GetPosition(this));
        }

        /// <summary>Takes the bar under <paramref name="p"/> as hovered and redraws the hover layer.</summary>
        private void HoverAt(Point p)
        {
            _hoverPoint = p;
            var hit = _barHits.FirstOrDefault(h => h.Bar.Contains(_hoverPoint));
            var run = hit.Run;
            Cursor = run != null ? Cursors.Hand : Cursors.Arrow;
            if (!ReferenceEquals(run, _hoverRun) || run != null)
            {
                _hoverRun = run;
                RedrawHover();
            }
        }

        protected override void OnMouseLeave(MouseEventArgs e)
        {
            base.OnMouseLeave(e);
            if (_hoverRun != null)
            {
                _hoverRun = null;
                RedrawHover();
            }
        }

        protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
        {
            base.OnMouseLeftButtonUp(e);
            var point = e.GetPosition(this);
            var hit = _barHits.FirstOrDefault(h => h.Bar.Contains(point));
            if (hit.Run == null)
                return;
            // Above the split is the removed part; a bar with nothing removed has only the kept part.
            bool removedPart = hit.Run.Kept < hit.Run.Total && point.Y < hit.SplitY;
            BarClicked?.Invoke(this, new RunBarClickedEventArgs { RunName = hit.Run.RunName, RemovedPart = removedPart });
        }

        // An axis top and a whole tick step (FigureLayout.WholeSteps), about five ticks.
        private static (double Top, double Step) NiceScale(double max)
        {
            double raw = max / 5;
            double step = FigureLayout.WholeSteps(raw).First(s => s >= raw || s >= 10 * raw);
            return (Math.Ceiling(max * 1.04 / step) * step, step);
        }

        private readonly Dictionary<Color, SolidColorBrush> _brushes = new();
        private SolidColorBrush Brush(Color color)
        {
            if (!_brushes.TryGetValue(color, out var brush))
                _brushes[color] = brush = Frozen(new SolidColorBrush(color));
            return brush;
        }

        private static T Frozen<T>(T freezable) where T : Freezable
        {
            freezable.Freeze();
            return freezable;
        }

        private static FormattedText Text(string text, double size, Color color, double ppd, double maxWidth = 0, bool semiBold = false)
        {
            var formatted = new FormattedText(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
                semiBold ? UiFaceSemiBold : UiFace, size, Frozen(new SolidColorBrush(color)), ppd);
            if (maxWidth > 0)
            {
                formatted.MaxTextWidth = maxWidth;
                formatted.MaxLineCount = 1;
                formatted.Trimming = TextTrimming.CharacterEllipsis;
            }
            return formatted;
        }
    }
}
