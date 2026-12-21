using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using SCPBrowser.Services;

namespace SCPBrowser.Controls;

public sealed class ProteinFilterHistogram : Canvas
{
    private static readonly Brush KeptBrush = FrozenBrush(0x25, 0x63, 0xeb);
    private static readonly Brush RemovedBrush = FrozenBrush(0x9a, 0x9a, 0x9a);
    private static readonly Brush GridBrush = FrozenBrush(0xec, 0xec, 0xec);
    private static readonly Brush TextBrush = FrozenBrush(0x3f, 0x3f, 0x3f);
    private static readonly Brush MarkerBrush = FrozenBrush(0x8c, 0x4a, 0x08);

    private sealed record ChartBin(int? Value, string Label, string Details, int Kept, int Removed)
    {
        public int Total => Kept + Removed;
    }

    private IReadOnlyList<ChartBin> _bins = Array.Empty<ChartBin>();
    private string _title = "";
    private double _labelPadding;
    private int _minimum = 1;

    public ProteinFilterHistogram()
    {
        Background = Brushes.White;
        ClipToBounds = true;
        UseLayoutRounding = true;
        SizeChanged += (_, _) => Redraw();
    }

    public bool HasData { get; private set; }

    /// <summary>Displays the peptide histogram bins from the import's filter summary.</summary>
    public void ShowPeptideCounts(IReadOnlyList<PeptideBin> bins, int minimum)
    {
        var bars = bins.Select(bin =>
        {
            string label = CountLabel(bin.Peptides, "unavailable");
            string description = bin.Peptides switch
            {
                null => "Peptide count unavailable",
                1 => "1 distinct peptide",
                _ => $"{label} distinct peptides",
            };
            return new ChartBin(bin.Peptides, label, $"{description}: {bin.Kept:N0} kept, {bin.Removed:N0} removed",
                bin.Kept, bin.Removed);
        }).ToArray();
        ShowBins(bars, minimum, "Protein groups by distinct peptide count", labelPadding: 25);
    }

    /// <summary>Displays the Orion identification bins and their Parallax split from the import's filter summary.</summary>
    public void ShowFragmentCounts(IReadOnlyList<FragmentBin> bins, int minimum)
    {
        var bars = bins.Select(bin =>
        {
            string count = CountLabel(bin.Fragments, "");
            string label = bin.Fragments == 0 ? "Not\nmeasured" : count;
            string description = bin.Fragments switch
            {
                0 => "Not measured",
                1 => "1 co-eluting fragment",
                _ => $"{count} co-eluting fragments",
            };
            string details = $"{description}: {bin.Kept:N0} kept, {bin.Removed:N0} removed\n"
                + $"Parallax added: {bin.ParallaxKept + bin.ParallaxRemoved:N0} ({bin.ParallaxKept:N0} kept, {bin.ParallaxRemoved:N0} removed)";
            return new ChartBin(bin.Fragments, label, details, bin.Kept, bin.Removed);
        }).ToArray();
        ShowBins(bars, minimum, "Orion identifications by co-eluting fragment count", labelPadding: 34);
    }

    private static string CountLabel(int? count, string unavailable) => count switch
    {
        null => unavailable,
        ProteinGroupFilter.OverflowBin => "16+",
        int value => value.ToString(CultureInfo.CurrentCulture),
    };

    private void ShowBins(IReadOnlyList<ChartBin> bins, int minimum, string title, double labelPadding)
    {
        _bins = bins;
        _minimum = minimum;
        _title = title;
        _labelPadding = labelPadding;
        HasData = bins.Any(bin => bin.Total > 0);
        Redraw();
    }

    private void Redraw()
    {
        Children.Clear();
        if (!HasData || ActualWidth < 360 || ActualHeight < 150)
            return;

        const double top = 52;
        double right = ActualWidth - 24;
        double bottom = ActualHeight - _labelPadding;
        int largest = _bins.Max(bin => bin.Total);
        double step = TickStep(largest);
        double limit = Math.Ceiling(largest / step) * step;
        double scale = (bottom - top) / limit;
        var lastTick = MakeLabel(limit.ToString("N0", CultureInfo.CurrentCulture));
        double left = Math.Max(36, lastTick.DesiredSize.Width + 20);
        double slot = (right - left) / _bins.Count;

        Place(MakeLabel(_title, 13, bold: true), left, 4);
        DrawLegend(right);

        for (double tick = 0; tick <= limit; tick += step)
        {
            double y = bottom - tick * scale;
            Children.Add(new Line { X1 = left, X2 = right, Y1 = y, Y2 = y, Stroke = GridBrush });
            var label = MakeLabel(tick.ToString("N0", CultureInfo.CurrentCulture));
            Place(label, left - label.DesiredSize.Width - 8, y - label.DesiredSize.Height / 2);
        }

        double marker = left;
        int markerBin = Math.Min(_minimum, ProteinGroupFilter.OverflowBin);
        for (int index = 0; index < _bins.Count; index++)
        {
            double start = left + index * slot;
            var bin = _bins[index];
            DrawBin(bin, start, slot, top, bottom, scale);
            if (bin.Value == markerBin)
                marker = start;
        }
        if (_minimum > 0)
            DrawMarker(marker, right, top, bottom);
    }

    private static double TickStep(int largest)
    {
        double rough = Math.Max(1, largest / 4.0);
        double power = Math.Pow(10, Math.Floor(Math.Log10(rough)));
        double normalized = rough / power;
        return power * (normalized <= 1 ? 1 : normalized <= 2 ? 2 : normalized <= 5 ? 5 : 10);
    }

    private void DrawLegend(double right)
    {
        var removed = MakeLabel("Removed");
        var kept = MakeLabel("Kept");
        double removedLeft = right - removed.DesiredSize.Width;
        double keptLeft = removedLeft - kept.DesiredSize.Width - 30;
        DrawRectangle(keptLeft - 16, 7, 10, 10, KeptBrush);
        Place(kept, keptLeft, 5);
        DrawRectangle(removedLeft - 16, 7, 10, 10, RemovedBrush);
        Place(removed, removedLeft, 5);
    }

    private void DrawBin(ChartBin bin, double start, double slot, double top, double bottom, double scale)
    {
        double width = Math.Min(28, slot * 0.67);
        double x = start + (slot - width) / 2;
        double keptHeight = bin.Kept * scale;
        double removedHeight = bin.Removed * scale;
        if (bin.Kept > 0)
            DrawRectangle(x, bottom - keptHeight, width, keptHeight, KeptBrush);
        if (bin.Removed > 0)
            DrawRectangle(x, bottom - keptHeight - removedHeight, width, removedHeight, RemovedBrush);

        var label = MakeLabel(bin.Label, 10, alignment: TextAlignment.Center);
        Place(label, start + (slot - label.DesiredSize.Width) / 2, bottom + 4);

        var hit = new Rectangle { Width = slot, Height = bottom - top + 22, Fill = Brushes.Transparent, ToolTip = bin.Details };
        AutomationProperties.SetName(hit, bin.Details);
        Place(hit, start, top);
    }

    private void DrawMarker(double x, double right, double top, double bottom)
    {
        Children.Add(new Line
        {
            X1 = x, X2 = x, Y1 = top - 4, Y2 = bottom,
            Stroke = MarkerBrush, StrokeThickness = 1.5, StrokeDashArray = new DoubleCollection { 3, 2 },
            IsHitTestVisible = false,
        });
        var label = MakeLabel($"Minimum {_minimum}", 11, bold: true);
        label.Foreground = MarkerBrush;
        Place(label, Math.Min(x + 5, right - label.DesiredSize.Width), top - 21);
    }

    private void DrawRectangle(double x, double y, double width, double height, Brush brush) =>
        Place(new Rectangle { Width = width, Height = height, Fill = brush, IsHitTestVisible = false }, x, y);

    private static TextBlock MakeLabel(string text, double size = 11, bool bold = false, TextAlignment alignment = TextAlignment.Left)
    {
        var label = new TextBlock { Text = text, FontFamily = new FontFamily("Segoe UI"), FontSize = size,
            FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal, Foreground = TextBrush,
            TextAlignment = alignment, IsHitTestVisible = false };
        label.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        return label;
    }

    private void Place(UIElement element, double x, double y)
    {
        SetLeft(element, x);
        SetTop(element, y);
        Children.Add(element);
    }

    private static Brush FrozenBrush(byte red, byte green, byte blue)
    {
        var brush = new SolidColorBrush(Color.FromRgb(red, green, blue));
        brush.Freeze();
        return brush;
    }
}
