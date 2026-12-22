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

    public class RunBarChart : RunFigure
    {
        private static readonly Color AxisColor = Color.FromRgb(0xB8, 0xB8, 0xB8);

        private const double PadLeft = 62, PadRight = 16, PadTop = 34, PadBottom = 42;
        private const double TitleBand = 26;   // left of the axis numbers

        private IReadOnlyList<RunBarGroup> _groups = Array.Empty<RunBarGroup>();

        // Hit areas of the last screen render, for hover and click.
        private readonly List<(Rect Bar, double SplitY, RunBar Run)> _barHits = new();
        private RunBar? _hoverRun;
        private Point _hoverPoint;

        public event EventHandler<RunBarClickedEventArgs>? BarClicked;

        public RunBarChart()
        {
            Cursor = Cursors.Arrow;
            ValueUnit = "protein groups";
            YAxisTitle = "Protein groups per run";
        }

        private Size _screenSize;
        private double _screenPpd = 1.0;

        public IReadOnlyList<RunBarGroup> Groups
        {
            get => _groups;
            set { _groups = value ?? Array.Empty<RunBarGroup>(); _hoverRun = null; InvalidateVisual(); }
        }

        private int BarCount => _groups.Sum(g => g.Bars.Count);

        private bool AnyRemoved => _groups.SelectMany(g => g.Bars).Any(b => b.Kept < b.Total);

        /// <summary>
        /// The marks the bars drawn need a key for, in the order of the legend: the two parts of a bar once something was
        /// removed, and the letter above the blanks. None: every bar is whole, and there is nothing to tell apart.
        /// </summary>
        private IReadOnlyList<string> LegendEntries(bool blanksMarked = true)
        {
            var entries = new List<string>();
            if (AnyRemoved)
                entries.AddRange([KeptLegend, RemovedLegend]);
            if (blanksMarked && _groups.SelectMany(g => g.Bars).Any(b => b.IsBlank))
                entries.Add(BlankLegend);
            return entries;
        }

        private const string KeptLegend = "Kept", RemovedLegend = "Removed as background", BlankLegend = "Blank";
        private const string BlankMark = "B";

        // Each entry is a mark of 14 and its text, 16 from the next one.
        private static double LegendWidth(IReadOnlyList<string> entries, double ppd) =>
            entries.Sum(entry => 14 + MakeText(entry, 11, HeaderTextColor, ppd).Width) + 16 * Math.Max(0, entries.Count - 1);

        /// <summary>The saved figure's size: wider with more runs, within the box plot's limits.</summary>
        public override Size ExportSize
        {
            get
            {
                double width = Math.Clamp(PadLeft + PadRight + BarCount * 16 + Math.Max(0, _groups.Count - 1) * 24, 420, 1400);
                // The title and the legend share a row: a saved figure is at least wide enough for both.
                double header = GroupTitle.Length == 0 ? 0 : MakeText(GroupTitle, 12, HeaderTextColor, 1.0, semiBold: true).Width + FigureLayout.TitleGap;
                return new Size(Math.Max(width, Math.Min(1400, PadLeft + PadRight + header + LegendWidth(LegendEntries(), 1.0))), 460);
            }
        }

        private protected override void Draw(DrawingContext dc, Size size, double ppd, bool forExport)
        {
            if (!forExport)
            {
                _barHits.Clear();
                (_screenSize, _screenPpd) = (size, ppd);
            }
            if (size.Width < 10 || size.Height < 10)
                return;

            DrawBackground(dc, size, forExport);

            if (BarCount == 0)
            {
                DrawEmptyMessage(dc, size, ppd);
                return;
            }

            int max = Math.Max(1, _groups.SelectMany(g => g.Bars).Max(b => b.Total));
            var (top, step) = NiceScale(max);
            // The widest number of the axis stays clear of the axis title beside it.
            double left = Math.Max(PadLeft, TitleBand + 6 + MakeText(top.ToString("N0", NumberCulture(forExport)), 10.5, TickTextColor, ppd).Width);
            var plot = new Rect(left, PadTop, Math.Max(10, size.Width - left - PadRight), Math.Max(10, size.Height - PadTop - PadBottom));
            double Y(double v) => plot.Bottom - v / top * plot.Height;

            // Gridlines and the y axis.
            var gridPen = GridPen;
            var axisPen = Frozen(new Pen(Brush(AxisColor), 1));
            for (double v = 0; v <= top + 1e-9; v += step)
            {
                double y = Math.Round(Y(v)) + 0.5;
                if (Style.ShowGridlines && v > 0)
                    dc.DrawLine(gridPen, new Point(plot.Left, y), new Point(plot.Right, y));
                var label = MakeText(v.ToString("N0", NumberCulture(forExport)), 10.5, TickTextColor, ppd);
                dc.DrawText(label, new Point(plot.Left - 6 - label.Width, y - label.Height / 2));
            }
            dc.DrawLine(axisPen, new Point(plot.Left + 0.5, plot.Top), new Point(plot.Left + 0.5, plot.Bottom));
            dc.DrawLine(axisPen, new Point(plot.Left, plot.Bottom + 0.5), new Point(plot.Right, plot.Bottom + 0.5));

            DrawYAxisTitle(dc, FitYAxisTitle(plot.Height, size.Height, ppd), 14, plot, size.Height);

            // Bar slots: groups separated by a gap of 1.5 slots.
            int bars = BarCount;
            double gapSlots = 1.5;
            double slots = bars + gapSlots * Math.Max(0, _groups.Count - 1) + 1;
            double slot = plot.Width / slots;
            double barWidth = Math.Clamp(slot * 0.78, 1, 34);
            bool muting = !forExport && HighlightedKey != null && _groups.Any(g => g.Key == HighlightedKey);

            double x = plot.Left + slot * 0.5;
            foreach (var group in _groups)
            {
                double groupStart = x;
                bool muted = muting && group.Key != HighlightedKey;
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
                        var mark = MakeText(BlankMark, 9, TickTextColor, ppd);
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
                var label = MakeText(group.Label, 11, TitleTextColor, ppd, Math.Max(30, groupEnd - groupStart + slot * gapSlots - 4),
                    semiBold: HighlightedKey == group.Key && !forExport);
                label.TextAlignment = TextAlignment.Center;
                dc.DrawText(label, new Point((groupStart + groupEnd) / 2 - label.MaxTextWidth / 2, plot.Bottom + 10));
                if (Style.ShowCounts)
                {
                    var n = MakeText("n=" + group.StatisticsCount.ToString(NumberCulture(forExport)), 9.5, TickTextColor, ppd);
                    dc.DrawText(n, new Point((groupStart + groupEnd) / 2 - n.Width / 2, plot.Bottom + 10 + label.Height));
                }
                if (muted) dc.Pop();
                x += slot * gapSlots;
            }

            DrawTitleAndLegend(dc, plot, LegendEntries(blanksMarked: barWidth >= 4), ppd);
        }

        /// <summary>The legend and the title in one row; a title with no room left beside the legend ends in an ellipsis.</summary>
        private void DrawTitleAndLegend(DrawingContext dc, Rect plot, IReadOnlyList<string> entries, double ppd)
        {
            double x = plot.Right - LegendWidth(entries, ppd);
            if (GroupTitle.Length > 0)
            {
                double? legendLeft = entries.Count > 0 ? x : null;
                double room = Math.Max(20, (legendLeft - FigureLayout.TitleGap ?? plot.Right) - plot.Left);
                var title = MakeText(GroupTitle, 12, HeaderTextColor, ppd, semiBold: true);
                if (title.Width > room)
                    title = MakeText(GroupTitle, 12, HeaderTextColor, ppd, room, semiBold: true);
                dc.DrawText(title, new Point(FigureLayout.TitleCentre(plot.Left, plot.Width, title.Width, legendLeft) - title.Width / 2, 8));
            }

            var grey = Color.FromRgb(0x5F, 0x66, 0x72);
            foreach (string entry in entries)
            {
                var text = MakeText(entry, 11, HeaderTextColor, ppd);
                if (entry == BlankLegend)
                {
                    var mark = MakeText(BlankMark, 9, TickTextColor, ppd);
                    dc.DrawText(mark, new Point(x + 5 - mark.Width / 2, 16 - mark.Height / 2));
                }
                else
                {
                    bool kept = entry == KeptLegend;
                    dc.DrawRectangle(Brush(Color.FromArgb(kept ? (byte)0xD9 : (byte)0x40, grey.R, grey.G, grey.B)),
                        kept ? null : Frozen(new Pen(Brush(grey), 1)), new Rect(x, 11, 10, 10));
                }
                dc.DrawText(text, new Point(x + 14, 16 - text.Height / 2));
                x += 14 + text.Width + 16;
            }
        }

        private protected override void DrawHover(DrawingContext dc)
        {
            if (_hoverRun == null || _screenSize.Width <= 0)
                return;
            var (size, ppd) = (_screenSize, _screenPpd);
            var hit = _barHits.FirstOrDefault(h => ReferenceEquals(h.Run, _hoverRun));
            if (hit.Run == null)
                return;
            dc.DrawRectangle(null, Frozen(new Pen(Brush(HoverColor), 1.4)), hit.Bar);

            var run = hit.Run;
            int removed = run.Total - run.Kept;
            string counts = removed > 0
                ? $"{run.Kept.ToString("N0", CultureInfo.CurrentCulture)} kept + {removed.ToString("N0", CultureInfo.CurrentCulture)} removed = {run.Total.ToString("N0", CultureInfo.CurrentCulture)} {ValueUnit}"
                : $"{run.Total.ToString("N0", CultureInfo.CurrentCulture)} {ValueUnit}";
            var lines = new List<FormattedText>
            {
                MakeText(run.RunName.Length > 64 ? run.RunName[..61] + "..." : run.RunName, 11, Color.FromRgb(0x0F, 0x17, 0x2A), ppd, semiBold: true),
                MakeText(counts, 11, HeaderTextColor, ppd)
            };
            var context = new List<string>();
            if (run.Detail.Length > 0) context.Add(run.Detail);
            if (run.IsBlank) context.Add(run.IsLeftOutBlank ? "blank, left out of the estimate" : "blank");
            if (run.IsExcluded) context.Add("excluded");
            context.Add("click to list its proteins");
            lines.Add(MakeText(string.Join("  ·  ", context), 10.5, TickTextColor, ppd));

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
    }
}
